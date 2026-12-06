using System.Collections.Generic;
using Game.Areas;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Protocol.Messages;
using CS2MultiplayerMod.Core.Session;
using CS2MultiplayerMod.Game.Diagnostics;
using CS2MultiplayerMod.Game.Sync.Infrastructure;
using CS2MultiplayerMod.Game.Sync.Commands;
namespace CS2MultiplayerMod.Game.Sync.Systems
{
    /// <summary>
    /// Replicates player-drawn areas and redraws. Extractor/storage lots use owner-qualified snapshots;
    /// map tiles and other building-owned lots are excluded.
    /// </summary>
    public partial class AreaSyncSystem : CommandSyncSystem, IRealizeStage
    {
        private const long EditScanIntervalMs = 1000;
        private const long OwnedAreaRetryWindowMs = 10000;
        private const int MaxPendingOwnedAreas = 256;

        private readonly ReplicationGuard _guard = new ReplicationGuard();
        private readonly List<(OwnedAreaSnapshotCommand command, int origin, long deadline)>
            _ownedAreaRetry =
                new List<(OwnedAreaSnapshotCommand, int, long)>();
        private Dictionary<Entity, AreaBaseline> _knownAreas = new Dictionary<Entity, AreaBaseline>();
        private Dictionary<Entity, AreaBaseline> _nextAreas = new Dictionary<Entity, AreaBaseline>();
        private long _lastEditScanMs;
        private long _lastDistrictRepairMs;

        // Tracks both vertex ring and 1.7.0f1 surface paint layer so layer swaps trigger redraw capture.
        private struct AreaBaseline
        {
            public float3[] Ring;
            public byte SurfaceLayer;
        }

        private PrefabSystem _prefabSystem;
        private BuildSyncSystem _buildSync;
        private PrefabIndex _prefabIndex;
        private EntityQuery _createdAreas;
        private EntityQuery _deletedAreas;
        private EntityQuery _liveAreas;
        private EntityQuery _districtAreas;
        private EntityQuery _ownedSpecializedAreas;
        private EntityQuery _ownedAreaOwners;

        protected override void OnCreate()
        {
            base.OnCreate();

            // A specialized lot must not publish ahead of its building (see the redraw scan).
            _buildSync = World.GetOrCreateSystemManaged<BuildSyncSystem>();
            _prefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            _prefabIndex = new PrefabIndex(_prefabSystem, GetEntityQuery(ComponentType.ReadOnly<PrefabData>()));

            _createdAreas = GetEntityQuery(AreaQuery(ComponentType.ReadOnly<Created>()));
            _deletedAreas = GetEntityQuery(AreaQuery(ComponentType.ReadOnly<Deleted>()));
            _liveAreas = GetEntityQuery(new EntityQueryDesc
            {
                All = SyncQuery.ReadOnly<Area, Node, PrefabRef>(),
                None = SyncQuery.ReadOnly<Temp, Owner, Deleted, MapTile>(),
            });
            _districtAreas = GetEntityQuery(new EntityQueryDesc
            {
                All = SyncQuery.ReadOnly<Area, Node>(),
                // Include Park Adventures OverlayDistrict zones alongside classic District areas.
                Any = SyncQuery.ReadOnly<District, OverlayDistrict>(),
                None = SyncQuery.ReadOnly<Temp, Owner, Deleted, Created, Hidden, MapTile>(),
            });
            _ownedSpecializedAreas = GetEntityQuery(new EntityQueryDesc
            {
                All = SyncQuery.ReadOnly<Area, Node, PrefabRef, Owner>(),
                Any = SyncQuery.ReadOnly<Extractor, Storage>(),
                None = SyncQuery.ReadOnly<Temp, Deleted, MapTile>(),
            });
            // Owned objects too: a service upgrade can declare the lot.
            _ownedAreaOwners = GetEntityQuery(new EntityQueryDesc
            {
                All = SyncQuery.ReadOnly<global::Game.Objects.Object,
                    global::Game.Objects.Transform, PrefabRef, global::Game.Areas.SubArea>(),
                None = SyncQuery.ReadOnly<Temp, Deleted>(),
            });

            ListenFor(new[] { AreaCreateCommand.Id, AreaUpdateCommand.Id, AreaDeleteCommand.Id,
                OwnedAreaSnapshotCommand.Id }, drainOnReload: false);
        }

        private static EntityQueryDesc AreaQuery(ComponentType lifecycleTag) => new EntityQueryDesc
        {
            All = new[]
            {
                lifecycleTag,
                ComponentType.ReadOnly<Area>(),
                ComponentType.ReadOnly<Node>(),
                ComponentType.ReadOnly<PrefabRef>(),
            },
            None = new[]
            {
                ComponentType.ReadOnly<Temp>(),
                // Owned areas (building lots) live and die with their owner on both sides.
                ComponentType.ReadOnly<Owner>(),
                ComponentType.ReadOnly<MapTile>(),
            },
        };

        protected override void OnUpdate()
        {
            using (Diagnostics.SyncProfiler.Measure("AreaSync"))
            {
                MultiplayerService service = Mod.Service;
                if (service == null) return;

                MultiplayerSession session = service.Session;
                if (!service.GameplaySyncReady)
                {
                    if (_knownAreas.Count > 0) _knownAreas.Clear();
                    if (_nextAreas.Count > 0) _nextAreas.Clear();
                    _ownedAreaRetry.Clear();
                    SyncInbox.Clear(_incoming);
                    return;
                }

                long now = service.NowMs;
                _guard.Prune(now);
                CaptureCreated(session, now);
                CaptureDeleted(session, now);
                ScanForEdits(session, now);
            }
        }

        /// <summary>Called by <see cref="SyncRealizeSystem"/> during ToolUpdate (see there for why).</summary>
        public void RealizePending()
        {
            MultiplayerService service = Mod.Service;
            if (service == null) return;

            MultiplayerSession session = service.Session;
            if (!service.GameplaySyncReady)
            {
                _ownedAreaRetry.Clear();
                SyncInbox.Clear(_incoming);
                return;
            }

            List<AreaDeleteCommand> deletes = null;
            List<(ushort commandId, object command, int origin)> deferred = null;
            long now = service.NowMs;
            RepairIncompleteDistricts(now);
            RetryOwnedAreaSnapshots(now);
            while (_incoming.TryDequeue(out SimulationCommandMessage message))
            {
                if (message.OriginPlayerId == session.LocalPlayerId) continue;
                try
                {
                    if (message.CommandId == AreaDeleteCommand.Id)
                    {
                        (deletes ?? (deletes = new List<AreaDeleteCommand>())).Add(
                            AreaDeleteCommand.Decode(message.Body));
                        continue;
                    }

                    object decoded = TryDecodeDeferred(message);
                    if (decoded == null) continue;
                    (deferred ?? (deferred = new List<(ushort, object, int)>())).Add(
                        (message.CommandId, decoded, message.OriginPlayerId));
                }
                catch (System.Exception ex) { SyncLog.Warn(LogTopic.Land, "AreaSync: dropping malformed command: " + ex.Message); }
            }

            // Execute deletes before creates so replacing a surface layer with the same prefab never
            // mis-deletes the new surface or collides in the guard.
            if (deletes != null) RealizeDeletes(deletes, now);
            if (deferred == null) return;

            for (int i = 0; i < deferred.Count; i++)
            {
                (ushort commandId, object command, int origin) entry = deferred[i];
                if (entry.commandId == AreaCreateCommand.Id)
                {
                    RealizeCreate((AreaCreateCommand)entry.command, entry.origin, now);
                    continue;
                }
                if (entry.commandId == AreaUpdateCommand.Id)
                {
                    RealizeUpdate((AreaUpdateCommand)entry.command, entry.origin, now);
                    continue;
                }
                if (entry.commandId != OwnedAreaSnapshotCommand.Id) continue;

                var snapshot = (OwnedAreaSnapshotCommand)entry.command;
                if (!TryRealizeOwnedAreaSnapshot(snapshot, entry.origin, now))
                    QueueOwnedAreaRetry(snapshot, entry.origin,
                        now + OwnedAreaRetryWindowMs);
            }
        }

        private static object TryDecodeDeferred(SimulationCommandMessage message)
        {
            if (message.CommandId == AreaCreateCommand.Id)
                return AreaCreateCommand.Decode(message.Body);
            if (message.CommandId == AreaUpdateCommand.Id)
                return AreaUpdateCommand.Decode(message.Body);
            if (message.CommandId == OwnedAreaSnapshotCommand.Id)
                return OwnedAreaSnapshotCommand.Decode(message.Body);
            return null;
        }

        // ---- Polygon edits (redraws) -------------------------------------------

        private static string AreaKey(string prefabName, float3 firstNode, byte surfaceLayer) =>
            "area|" + surfaceLayer + "|" + ReplicationGuard.Key(prefabName, firstNode);

        private static string AreaDeleteKey(string prefabName, float3 firstNode, byte surfaceLayer) =>
            "areadel|" + surfaceLayer + "|" + ReplicationGuard.Key(prefabName, firstNode);

        private static string AreaUpdateKey(string prefabName, float3 centroid, byte surfaceLayer) =>
            "areaupd|" + surfaceLayer + "|" + ReplicationGuard.Key(prefabName, centroid);

        private static string OwnedAreaUpdateKey(string areaPrefabName,
            string ownerPrefabName, float3 ownerPosition) =>
            "ownedareaupd|" + ReplicationGuard.Key(
                areaPrefabName + "|" + ownerPrefabName, ownerPosition);

        private bool TryGetOwnedAreaIdentity(Entity area, out Entity areaPrefab,
            out Entity ownerPrefab,
            out global::Game.Objects.Transform ownerTransform)
        {
            areaPrefab = Entity.Null;
            ownerPrefab = Entity.Null;
            ownerTransform = default(global::Game.Objects.Transform);
            if (area == Entity.Null || !EntityManager.Exists(area) ||
                !EntityManager.HasComponent<Owner>(area) ||
                !EntityManager.HasComponent<PrefabRef>(area)) return false;

            areaPrefab = EntityManager.GetComponentData<PrefabRef>(area).m_Prefab;
            if (!IsSpecializedAreaPrefab(areaPrefab) ||
                !TryFindDeclaringAreaOwner(area, areaPrefab, out Entity owner)) return false;

            ownerPrefab = EntityManager.GetComponentData<PrefabRef>(owner).m_Prefab;
            ownerTransform =
                EntityManager.GetComponentData<global::Game.Objects.Transform>(owner);
            return true;
        }

        /// <summary>The owner whose prefab declares this lot: the building, or a service upgrade on it.</summary>
        private bool TryFindDeclaringAreaOwner(Entity area, Entity areaPrefab, out Entity owner)
        {
            owner = Entity.Null;
            Entity cursor = area;
            for (int depth = 0; depth < 64 && EntityManager.HasComponent<Owner>(cursor);
                 depth++)
            {
                Entity next = EntityManager.GetComponentData<Owner>(cursor).m_Owner;
                if (next == Entity.Null || next == cursor || !EntityManager.Exists(next))
                    return false;
                if (EntityManager.HasComponent<PrefabRef>(next) &&
                    EntityManager.HasComponent<global::Game.Objects.Transform>(next) &&
                    PrefabDeclaresOwnedArea(
                        EntityManager.GetComponentData<PrefabRef>(next).m_Prefab, areaPrefab))
                {
                    owner = next;
                    return true;
                }
                cursor = next;
            }
            return false;
        }

        private bool IsSpecializedAreaPrefab(Entity prefab)
        {
            return prefab != Entity.Null && EntityManager.Exists(prefab) &&
                   (EntityManager.HasComponent<ExtractorAreaData>(prefab) ||
                    EntityManager.HasComponent<StorageAreaData>(prefab));
        }

        private bool PrefabDeclaresOwnedArea(Entity ownerPrefab, Entity areaPrefab)
        {
            if (ownerPrefab == Entity.Null || areaPrefab == Entity.Null ||
                !EntityManager.Exists(ownerPrefab) ||
                !EntityManager.HasBuffer<global::Game.Prefabs.SubArea>(ownerPrefab))
                return false;

            DynamicBuffer<global::Game.Prefabs.SubArea> declared =
                EntityManager.GetBuffer<global::Game.Prefabs.SubArea>(
                    ownerPrefab, isReadOnly: true);
            for (int i = 0; i < declared.Length; i++)
            {
                Entity candidate = declared[i].m_Prefab;
                if (candidate == areaPrefab) return true;
                if (candidate == Entity.Null || !EntityManager.Exists(candidate) ||
                    !EntityManager.HasBuffer<PlaceholderObjectElement>(candidate)) continue;
                DynamicBuffer<PlaceholderObjectElement> placeholders =
                    EntityManager.GetBuffer<PlaceholderObjectElement>(
                        candidate, isReadOnly: true);
                for (int j = 0; j < placeholders.Length; j++)
                    if (placeholders[j].m_Object == areaPrefab) return true;
            }
            return false;
        }
    }
}
