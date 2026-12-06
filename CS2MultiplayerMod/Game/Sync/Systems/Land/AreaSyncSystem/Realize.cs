using System.Collections.Generic;
using Game.Areas;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Game.Diagnostics;
using CS2MultiplayerMod.Game.Sync.Commands;
using CS2MultiplayerMod.Game.Sync.Infrastructure;

namespace CS2MultiplayerMod.Game.Sync.Systems
{
    public partial class AreaSyncSystem
    {
        private void RepairIncompleteDistricts(long now)
        {
            if (now - _lastDistrictRepairMs < EditScanIntervalMs) return;
            _lastDistrictRepairMs = now;

            // Before area geometry/search updates, so repaired borders become selectable.
            NativeArray<Entity> entities = _districtAreas.ToEntityArray(Allocator.Temp);
            try
            {
                for (int i = 0; i < entities.Length; i++)
                {
                    if (!AreaPolygon.RepairDistrict(EntityManager, entities[i])) continue;
                    MarkAreaAndSubAreasUpdated(entities[i]);
                    SyncLog.Detail(LogTopic.Land, "AreaSync: restored district editability.");
                }
            }
            finally
            {
                entities.Dispose();
            }
        }

        private void RetryOwnedAreaSnapshots(long now)
        {
            for (int i = 0; i < _ownedAreaRetry.Count;)
            {
                var pending = _ownedAreaRetry[i];
                if (TryRealizeOwnedAreaSnapshot(pending.command, pending.origin, now))
                {
                    _ownedAreaRetry.RemoveAt(i);
                    continue;
                }
                if (now < pending.deadline)
                {
                    i++;
                    continue;
                }

                _ownedAreaRetry.RemoveAt(i);
                // Not worth a world reload: the object graph already carried the lot, and the sender keeps
                // offering snapshots.
                SyncLog.Warn(LogTopic.Land, "AreaSync: owner '" + pending.command.OwnerPrefabName +
                    "' did not appear in time for its owned area " +
                    DescribeOwnedAreaOwnerSearch(pending.command) +
                    "; dropping this snapshot - a later redraw will carry the polygon.");
            }
        }

        private void QueueOwnedAreaRetry(OwnedAreaSnapshotCommand command,
            int originPlayerId, long deadline)
        {
            if (_ownedAreaRetry.Count >= MaxPendingOwnedAreas)
            {
                _ownedAreaRetry.Clear();
                SyncLog.Trace(LogTopic.Land, "owned area retry queue overflow; recovery requested");
                SyncInbox.RequestResync(CS2MultiplayerMod.Game.Diagnostics.ResyncReport
                    .Create("owned area retry queue overflow", "area",
                        CS2MultiplayerMod.Game.Diagnostics.ResyncEvidence.StreamLoss)
                    .About("owned area retry queue")
                    .Tried("nothing - the queue was full and was cleared"));
            }
            _ownedAreaRetry.Add((command, originPlayerId, deadline));
        }

        /// <summary>
        /// Applies a complete extractor/storage polygon to its owner, creating the owned area if only the
        /// building exists.
        /// </summary>
        private bool TryRealizeOwnedAreaSnapshot(OwnedAreaSnapshotCommand command,
            int originPlayerId, long now)
        {
            if (!_prefabIndex.TryResolve(command.AreaPrefabName, out Entity areaPrefab) ||
                !_prefabIndex.TryResolve(command.OwnerPrefabName, out Entity ownerPrefab) ||
                !IsSpecializedAreaPrefab(areaPrefab) ||
                !PrefabDeclaresOwnedArea(ownerPrefab, areaPrefab))
            {
                SyncLog.Warn(LogTopic.Land, "AreaSync: rejected incompatible owned area '" +
                    command.AreaPrefabName + "' on '" + command.OwnerPrefabName + "'.");
                return true;
            }

            Entity owner = FindOwnedAreaOwner(ownerPrefab,
                new float3(command.OwnerX, command.OwnerY, command.OwnerZ),
                new float4(command.OwnerRotX, command.OwnerRotY,
                    command.OwnerRotZ, command.OwnerRotW));
            if (owner == Entity.Null) return false;

            int nodeCount = CanonicalOwnedAreaNodeCount(command);
            if (nodeCount < 3) return true;
            Entity area = FindOwnedSpecializedArea(areaPrefab, owner);
            string guardKey = OwnedAreaUpdateKey(command.AreaPrefabName,
                command.OwnerPrefabName,
                new float3(command.OwnerX, command.OwnerY, command.OwnerZ));
            _guard.Mark(guardKey, now);

            if (area == Entity.Null)
            {
                CreateMissingOwnedArea(command, areaPrefab, owner, nodeCount);
                SyncLog.Detail(LogTopic.Land, "AreaSync: restored owned area '" +
                    command.AreaPrefabName + "' on '" + command.OwnerPrefabName + "' from player " +
                    originPlayerId + ".");
                return true;
            }

            DynamicBuffer<Node> nodes = EntityManager.GetBuffer<Node>(area);
            nodes.Clear();
            var ring = new float3[nodeCount];
            for (int i = 0; i < nodeCount; i++)
            {
                float3 position = new float3(command.NodeX[i],
                    command.NodeY[i], command.NodeZ[i]);
                ring[i] = position;
                nodes.Add(new Node(position, command.NodeElevation[i]));
            }

            Area current = EntityManager.GetComponentData<Area>(area);
            current.m_Flags |= AreaFlags.Complete;
            EntityManager.SetComponentData(area, current);
            MarkAreaAndSubAreasUpdated(area);
            EnsureOwnerSubAreaReference(owner, area);
            _knownAreas[area] = new AreaBaseline
            {
                Ring = ring,
                SurfaceLayer = AreaPolygon.ReadSurfaceLayer(EntityManager, area),
            };
            SyncLog.Detail(LogTopic.Land, "AreaSync: redrew owned area '" + command.AreaPrefabName +
                "' on '" + command.OwnerPrefabName + "' (" + nodeCount + " nodes) from player " +
                originPlayerId + ".");
            return true;
        }

        /// <summary>Vertical slack for the owner match: absorbs local ground, rejects another level.</summary>
        private const float MaxOwnedAreaOwnerHeightGap = 40f;

        /// <summary>What the owner search saw: no such building, or one outside the accepted distance.</summary>
        private string DescribeOwnedAreaOwnerSearch(OwnedAreaSnapshotCommand command)
        {
            if (!_prefabIndex.TryResolve(command.OwnerPrefabName, out Entity ownerPrefab))
                return "(owner prefab unavailable)";

            var wanted = new float3(command.OwnerX, command.OwnerY, command.OwnerZ);
            int candidates = 0;
            float nearestSq = float.MaxValue;
            NativeArray<Entity> owners = _ownedAreaOwners.ToEntityArray(Allocator.Temp);
            try
            {
                for (int i = 0; i < owners.Length; i++)
                {
                    if (EntityManager.GetComponentData<PrefabRef>(owners[i]).m_Prefab !=
                        ownerPrefab) continue;
                    candidates++;
                    float distanceSq = math.distancesq(
                        EntityManager.GetComponentData<global::Game.Objects.Transform>(owners[i])
                            .m_Position.xz, wanted.xz);
                    if (distanceSq < nearestSq) nearestSq = distanceSq;
                }
            }
            finally
            {
                owners.Dispose();
            }
            return candidates == 0
                ? "(no local building of that prefab)"
                : "(candidates=" + candidates + " nearestM=" +
                  math.sqrt(nearestSq).ToString("0.##") + ")";
        }

        private Entity FindOwnedAreaOwner(Entity ownerPrefab, float3 position,
            float4 rotation)
        {
            float lengthSq = math.lengthsq(rotation);
            if (lengthSq < 0.25f) return Entity.Null;
            rotation *= math.rsqrt(lengthSq);

            NativeArray<Entity> owners = _ownedAreaOwners.ToEntityArray(Allocator.Temp);
            try
            {
                Entity best = Entity.Null;
                float bestDistance = 4f;
                for (int i = 0; i < owners.Length; i++)
                {
                    Entity candidate = owners[i];
                    if (EntityManager.GetComponentData<PrefabRef>(candidate).m_Prefab !=
                        ownerPrefab) continue;
                    global::Game.Objects.Transform transform =
                        EntityManager.GetComponentData<global::Game.Objects.Transform>(
                            candidate);
                    // Horizontal only: the building sits on this machine's ground, so Y can differ a lot on slopes.
                    float distance = math.distancesq(transform.m_Position.xz, position.xz);
                    if (distance >= bestDistance ||
                        math.abs(transform.m_Position.y - position.y) > MaxOwnedAreaOwnerHeightGap ||
                        math.abs(math.dot(transform.m_Rotation.value, rotation)) < 0.98f)
                        continue;
                    best = candidate;
                    bestDistance = distance;
                }
                return best;
            }
            finally
            {
                owners.Dispose();
            }
        }

        private Entity FindOwnedSpecializedArea(Entity areaPrefab, Entity owner)
        {
            NativeArray<Entity> areas =
                _ownedSpecializedAreas.ToEntityArray(Allocator.Temp);
            try
            {
                for (int i = 0; i < areas.Length; i++)
                {
                    Entity candidate = areas[i];
                    if (EntityManager.GetComponentData<PrefabRef>(candidate).m_Prefab !=
                        areaPrefab) continue;
                    if (TryFindDeclaringAreaOwner(candidate, areaPrefab, out Entity declaring) &&
                        declaring == owner) return candidate;
                }
            }
            finally
            {
                areas.Dispose();
            }
            return Entity.Null;
        }

        private void CreateMissingOwnedArea(OwnedAreaSnapshotCommand command,
            Entity areaPrefab, Entity owner, int nodeCount)
        {
            Entity definition = EntityManager.CreateEntity();
            EntityManager.AddComponentData(definition, new CreationDefinition
            {
                m_Prefab = areaPrefab,
                m_Owner = owner,
                m_Flags = CreationFlags.Permanent,
            });
            DynamicBuffer<Node> nodes = EntityManager.AddBuffer<Node>(definition);
            for (int i = 0; i < nodeCount; i++)
                nodes.Add(new Node(new float3(command.NodeX[i],
                    command.NodeY[i], command.NodeZ[i]),
                    command.NodeElevation[i]));

            // Closing sentinel; generation strips it and marks the area Complete.
            nodes.Add(nodes[0]);
            EntityManager.AddComponent<Updated>(definition);
            EntityManager.AddComponent<Deleted>(definition);
        }

        private void EnsureOwnerSubAreaReference(Entity owner, Entity area)
        {
            if (!EntityManager.HasBuffer<global::Game.Areas.SubArea>(owner)) return;
            DynamicBuffer<global::Game.Areas.SubArea> subAreas =
                EntityManager.GetBuffer<global::Game.Areas.SubArea>(owner);
            for (int i = 0; i < subAreas.Length; i++)
                if (subAreas[i].m_Area == area) return;
            subAreas.Add(new global::Game.Areas.SubArea(area));
            EntityManager.AddComponent<Updated>(owner);
        }

        private void MarkAreaAndSubAreasUpdated(Entity area)
        {
            Entity[] childAreas = null;
            if (area != Entity.Null && EntityManager.Exists(area) &&
                EntityManager.HasBuffer<global::Game.Areas.SubArea>(area))
            {
                DynamicBuffer<global::Game.Areas.SubArea> subAreas =
                    EntityManager.GetBuffer<global::Game.Areas.SubArea>(
                        area, isReadOnly: true);
                childAreas = new Entity[subAreas.Length];
                for (int i = 0; i < subAreas.Length; i++)
                    childAreas[i] = subAreas[i].m_Area;
            }

            // Prefab-owned slave surfaces rebuild from the parent only when it is Updated.
            MarkAreaUpdated(area);
            if (childAreas == null) return;
            for (int i = 0; i < childAreas.Length; i++)
                MarkAreaUpdated(childAreas[i]);
        }

        private void MarkAreaUpdated(Entity area)
        {
            if (area == Entity.Null || !EntityManager.Exists(area) ||
                !EntityManager.HasComponent<Area>(area) ||
                EntityManager.HasComponent<Deleted>(area) ||
                EntityManager.HasComponent<Updated>(area)) return;
            EntityManager.AddComponent<Updated>(area);
        }

        private static int CanonicalOwnedAreaNodeCount(
            OwnedAreaSnapshotCommand command)
        {
            int count = command.NodeX != null ? command.NodeX.Length : 0;
            if (count >= 4 &&
                command.NodeX[0] == command.NodeX[count - 1] &&
                command.NodeY[0] == command.NodeY[count - 1] &&
                command.NodeZ[0] == command.NodeZ[count - 1])
                count--;
            return count;
        }

        private void RealizeUpdate(AreaUpdateCommand command, int originPlayerId, long now)
        {
            if (!_prefabIndex.TryResolve(command.PrefabName, out Entity prefab))
            {
                SyncLog.Warn(LogTopic.Land, "AreaSync update: unknown prefab '" + command.PrefabName +
                    "'; skipping.");
                return;
            }
            if (command.NodeX == null || command.NodeX.Length < 3) return;

            // The pre-edit centroid, which our unedited copy still has.
            var anchor = new float3(command.AnchorX, 0f, command.AnchorZ);
            Entity best = Entity.Null;
            float bestSq = 250000f;
            NativeArray<Entity> entities = _liveAreas.ToEntityArray(Allocator.Temp);
            try
            {
                for (int i = 0; i < entities.Length; i++)
                {
                    if (EntityManager.GetComponentData<PrefabRef>(entities[i]).m_Prefab != prefab) continue;
                    float3[] ring = ReadRing(entities[i]);
                    if (ring.Length == 0) continue;
                    float d = math.distancesq(CentroidOf(ring), anchor);
                    if (d > bestSq) continue;
                    bestSq = d;
                    best = entities[i];
                }
            }
            finally
            {
                entities.Dispose();
            }

            if (best == Entity.Null)
            {
                SyncLog.Warn(LogTopic.Land, "AreaSync update: no local '" + command.PrefabName +
                    "' near the old centroid; skipping redraw.");
                return;
            }

            try
            {
                // In place, so the area keeps its identity (policies, assignments).
                DynamicBuffer<Node> nodes = EntityManager.GetBuffer<Node>(best);
                nodes.Clear();
                var newRing = new float3[command.NodeX.Length];
                for (int n = 0; n < command.NodeX.Length; n++)
                {
                    var position = new float3(command.NodeX[n], command.NodeY[n], command.NodeZ[n]);
                    newRing[n] = position;
                    nodes.Add(new Node { m_Position = position, m_Elevation = command.NodeElevation[n] });
                }
                // Update CS2 1.7.0f1 surface paint layer (0..2) when a peer changes layer ordering.
                if (EntityManager.HasComponent<SurfaceLayerData>(best))
                {
                    SurfaceLayer currentLayer = EntityManager.GetComponentData<SurfaceLayerData>(best).m_Layer;
                    var wantedLayer = (SurfaceLayer)command.SurfaceLayer;
                    if (currentLayer != wantedLayer)
                        EntityManager.SetComponentData(best, new SurfaceLayerData(wantedLayer));
                }
                AreaPolygon.Complete(EntityManager, best);
                MarkAreaAndSubAreasUpdated(best);

                // Suppress the echo both ways: spatial guard + the scan cache itself.
                byte realizedLayer = AreaPolygon.ReadSurfaceLayer(EntityManager, best);
                _guard.Mark(AreaUpdateKey(command.PrefabName, CentroidOf(newRing), realizedLayer), now);
                _knownAreas[best] = new AreaBaseline
                {
                    Ring = newRing,
                    SurfaceLayer = realizedLayer,
                };
                SyncLog.Detail(LogTopic.Land, "AreaSync update: redrew '" + command.PrefabName +
                    "' (" + command.NodeX.Length + " nodes) from player " + originPlayerId + ".");
            }
            catch (System.Exception ex)
            {
                SyncLog.Error(LogTopic.Land, "AreaSync update FAILED for '" + command.PrefabName +
                    "': " + ex);
            }
        }

        private void RealizeCreate(AreaCreateCommand command, int originPlayerId, long now)
        {
            if (!_prefabIndex.TryResolve(command.PrefabName, out Entity prefab))
            {
                SyncLog.Warn(LogTopic.Land, "AreaSync realize: unknown prefab '" +
                    command.PrefabName + "'; skipping.");
                return;
            }
            if (command.NodeX == null || command.NodeX.Length < 3) return;

            var first = new float3(command.NodeX[0], command.NodeY[0], command.NodeZ[0]);
            _guard.Mark(AreaKey(command.PrefabName, first, command.SurfaceLayer), now);
            try
            {
                Entity definition = EntityManager.CreateEntity();
                EntityManager.AddComponentData(definition, new CreationDefinition
                {
                    m_Prefab = prefab,
                    m_RandomSeed = 0,
                    m_Flags = CreationFlags.Permanent,
                });
                // Propagate non-default 1.7.0f1 surface paint layer onto newly created surface definitions.
                AreaPolygon.AttachSurfaceLayer(EntityManager, definition, command.SurfaceLayer);
                DynamicBuffer<Node> nodes = EntityManager.AddBuffer<Node>(definition);
                for (int n = 0; n < command.NodeX.Length; n++)
                    nodes.Add(new Node
                    {
                        m_Position = new float3(command.NodeX[n], command.NodeY[n], command.NodeZ[n]),
                        m_Elevation = command.NodeElevation[n],
                    });
                AreaPolygon.CloseDefinitionRing(nodes);
                EntityManager.AddComponent<Updated>(definition);
                EntityManager.AddComponent<Deleted>(definition);
                SyncLog.Detail(LogTopic.Land, "AreaSync realize: drew '" + command.PrefabName +
                    "' (" + command.NodeX.Length + " nodes) from player " + originPlayerId + ".");
            }
            catch (System.Exception ex)
            {
                SyncLog.Error(LogTopic.Land, "AreaSync realize FAILED for '" + command.PrefabName +
                    "': " + ex);
            }
        }

        private void RealizeDeletes(List<AreaDeleteCommand> commands, long now)
        {
            var targets = new List<(Entity prefab, float3 first, int count, byte surfaceLayer, string name)>();
            for (int i = 0; i < commands.Count; i++)
            {
                if (_prefabIndex.TryResolve(commands[i].PrefabName, out Entity prefab))
                    targets.Add((prefab,
                        new float3(commands[i].NodeX, commands[i].NodeY, commands[i].NodeZ),
                        commands[i].NodeCount, commands[i].SurfaceLayer, commands[i].PrefabName));
            }
            if (targets.Count == 0) return;

            int deleted = 0;
            NativeArray<Entity> entities = _liveAreas.ToEntityArray(Allocator.Temp);
            try
            {
                for (int i = 0; i < entities.Length && targets.Count > 0; i++)
                {
                    Entity candidatePrefab = EntityManager.GetComponentData<PrefabRef>(entities[i]).m_Prefab;
                    DynamicBuffer<Node> nodes = EntityManager.GetBuffer<Node>(entities[i], true);
                    if (nodes.Length == 0) continue;
                    byte candidateLayer = AreaPolygon.ReadSurfaceLayer(EntityManager, entities[i]);

                    for (int t = targets.Count - 1; t >= 0; t--)
                    {
                        if (targets[t].prefab != candidatePrefab) continue;
                        if (targets[t].surfaceLayer != 0 && candidateLayer != targets[t].surfaceLayer) continue;
                        if (nodes.Length != targets[t].count) continue;
                        if (math.distancesq(targets[t].first, nodes[0].m_Position) > 4f) continue;

                        _guard.Mark(AreaDeleteKey(targets[t].name, nodes[0].m_Position, candidateLayer), now);
                        EntityManager.AddComponent<Deleted>(entities[i]);
                        targets.RemoveAt(t);
                        deleted++;
                        break;
                    }
                }
            }
            finally
            {
                entities.Dispose();
            }

            if (deleted > 0 || targets.Count > 0)
                SyncLog.Detail(LogTopic.Land, "AreaSync: removed " + deleted + " area(s); " +
                    targets.Count + " already gone (no local match).");
        }
    }
}
