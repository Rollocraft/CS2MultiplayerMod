using System.Collections.Generic;
using Game.Areas;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Session;
using CS2MultiplayerMod.Game.Diagnostics;
using CS2MultiplayerMod.Game.Sync.Commands;
using CS2MultiplayerMod.Game.Sync.Infrastructure;

namespace CS2MultiplayerMod.Game.Sync.Systems
{
    /// <summary>
    /// Lot surfaces swapped with the area tool's Replace mode (1.7.0). The tool deletes the old surface and
    /// commits a new one with the same ring under the same owner; generated lot content comes with a
    /// created, updated or deleted owner instead, so an untouched owner marks a player's swap.
    /// </summary>
    public partial class AreaSyncSystem
    {
        private const float SurfaceCentroidTolerance = 1f;

        private EntityQuery _createdOwnedSurfaces;
        private EntityQuery _deletedOwnedSurfaces;
        private readonly List<(OwnedSurfaceReplaceCommand command, int origin, long deadline)> _surfaceRetry =
            new List<(OwnedSurfaceReplaceCommand, int, long)>();

        private void InitializeOwnedSurfaces()
        {
            _createdOwnedSurfaces = GetEntityQuery(new EntityQueryDesc
            {
                All = SyncQuery.ReadOnly<Created, Area, Surface, Node, PrefabRef, Owner>(),
                None = SyncQuery.ReadOnly<Temp>(),
            });
            _deletedOwnedSurfaces = GetEntityQuery(new EntityQueryDesc
            {
                All = SyncQuery.ReadOnly<Deleted, Area, Surface, Node, PrefabRef, Owner>(),
                None = SyncQuery.ReadOnly<Temp>(),
            });
        }

        private static string OwnedSurfaceKey(string surfaceName, string ownerName, float3 ownerPosition) =>
            "lotsurface|" + ReplicationGuard.Key(surfaceName + "|" + ownerName, ownerPosition);

        private void CaptureOwnedSurfaceReplacements(MultiplayerSession session, long now)
        {
            if (_createdOwnedSurfaces.IsEmptyIgnoreFilter || _deletedOwnedSurfaces.IsEmptyIgnoreFilter) return;
            NativeArray<Entity> created = _createdOwnedSurfaces.ToEntityArray(Allocator.Temp);
            NativeArray<Entity> deleted = _deletedOwnedSurfaces.ToEntityArray(Allocator.Temp);
            try
            {
                for (int i = 0; i < created.Length; i++)
                {
                    Entity surface = created[i];
                    Entity owner = EntityManager.GetComponentData<Owner>(surface).m_Owner;
                    if (!EntityManager.Exists(owner) || EntityManager.HasComponent<Created>(owner) ||
                        EntityManager.HasComponent<Updated>(owner) || EntityManager.HasComponent<Deleted>(owner) ||
                        !EntityManager.HasComponent<global::Game.Objects.Transform>(owner)) continue;

                    float3[] ring = ReadRing(surface);
                    Entity replaced = Entity.Null;
                    for (int d = 0; d < deleted.Length && replaced == Entity.Null; d++)
                        if (EntityManager.GetComponentData<Owner>(deleted[d]).m_Owner == owner &&
                            RingsEqual(ReadRing(deleted[d]), ring))
                            replaced = deleted[d];
                    if (replaced == Entity.Null) continue;

                    string newName = _prefabIndex.NameOf(EntityManager.GetComponentData<PrefabRef>(surface).m_Prefab);
                    string oldName = _prefabIndex.NameOf(EntityManager.GetComponentData<PrefabRef>(replaced).m_Prefab);
                    string ownerName = _prefabIndex.NameOf(EntityManager.GetComponentData<PrefabRef>(owner).m_Prefab);
                    if (string.IsNullOrEmpty(newName) || string.IsNullOrEmpty(oldName) ||
                        string.IsNullOrEmpty(ownerName)) continue;

                    var transform = EntityManager.GetComponentData<global::Game.Objects.Transform>(owner);
                    if (_guard.Consume(OwnedSurfaceKey(newName, ownerName, transform.m_Position), now)) continue;

                    float3 centroid = CentroidOf(ring);
                    var command = new OwnedSurfaceReplaceCommand
                    {
                        OwnerPrefabName = ownerName,
                        OwnerX = transform.m_Position.x, OwnerY = transform.m_Position.y,
                        OwnerZ = transform.m_Position.z,
                        OwnerRotX = transform.m_Rotation.value.x, OwnerRotY = transform.m_Rotation.value.y,
                        OwnerRotZ = transform.m_Rotation.value.z, OwnerRotW = transform.m_Rotation.value.w,
                        OldPrefabName = oldName,
                        NewPrefabName = newName,
                        CentroidX = centroid.x, CentroidZ = centroid.z,
                        NodeCount = (short)ring.Length,
                        SurfaceLayer = Game17Types.ReadSurfaceLayer(EntityManager, surface),
                    };
                    session.SendCommand(0, OwnedSurfaceReplaceCommand.Id, command.Encode());
                    SyncLog.Detail(LogTopic.Land, "AreaSync captured lot surface '" + oldName + "' -> '" +
                        newName + "' on '" + ownerName + "'.");
                }
            }
            finally
            {
                deleted.Dispose();
                created.Dispose();
            }
        }

        private void RealizeOwnedSurfaceReplace(OwnedSurfaceReplaceCommand command, int origin, long now)
        {
            if (!TryRealizeOwnedSurfaceReplace(command, origin, now))
                _surfaceRetry.Add((command, origin, now + OwnedAreaRetryWindowMs));
        }

        private void RetryOwnedSurfaceReplacements(long now)
        {
            for (int i = _surfaceRetry.Count - 1; i >= 0; i--)
            {
                var pending = _surfaceRetry[i];
                if (TryRealizeOwnedSurfaceReplace(pending.command, pending.origin, now))
                    _surfaceRetry.RemoveAt(i);
                else if (now >= pending.deadline)
                {
                    _surfaceRetry.RemoveAt(i);
                    SyncLog.Warn(LogTopic.Land, "AreaSync: lot surface '" + pending.command.OldPrefabName +
                        "' on '" + pending.command.OwnerPrefabName + "' never appeared; dropped its replacement.");
                }
            }
        }

        /// <summary>False while the owner or its old surface can still appear.</summary>
        private bool TryRealizeOwnedSurfaceReplace(OwnedSurfaceReplaceCommand command, int origin, long now)
        {
            if (!_prefabIndex.TryResolve(command.NewPrefabName, out Entity newPrefab) ||
                !_prefabIndex.TryResolve(command.OldPrefabName, out Entity oldPrefab) ||
                !_prefabIndex.TryResolve(command.OwnerPrefabName, out Entity ownerPrefab) ||
                !EntityManager.HasComponent<SurfaceData>(newPrefab))
            {
                SyncLog.Warn(LogTopic.Land, "AreaSync: rejected lot surface '" + command.NewPrefabName +
                    "' on '" + command.OwnerPrefabName + "'.");
                return true;
            }

            Entity owner = FindOwnedAreaOwner(ownerPrefab,
                new float3(command.OwnerX, command.OwnerY, command.OwnerZ),
                new float4(command.OwnerRotX, command.OwnerRotY, command.OwnerRotZ, command.OwnerRotW));
            if (owner == Entity.Null) return false;

            Entity old = FindLotSurface(owner, oldPrefab, command);
            if (old == Entity.Null) return FindLotSurface(owner, newPrefab, command) != Entity.Null;

            _guard.Mark(OwnedSurfaceKey(command.NewPrefabName, command.OwnerPrefabName,
                new float3(command.OwnerX, command.OwnerY, command.OwnerZ)), now);

            // The game's own replacement: the same ring under the same owner, the old surface deleted. The
            // owner's SubArea list follows both through SubAreaReferencesSystem.
            Entity definition = EntityManager.CreateEntity();
            EntityManager.AddComponentData(definition, new CreationDefinition
            {
                m_Prefab = newPrefab,
                m_Owner = owner,
                m_Flags = CreationFlags.Permanent,
            });
            Game17Types.WriteSurfaceLayer(EntityManager, definition, command.SurfaceLayer);
            var ring = new List<Node>();
            DynamicBuffer<Node> oldNodes = EntityManager.GetBuffer<Node>(old, true);
            for (int i = 0; i < oldNodes.Length; i++) ring.Add(oldNodes[i]);
            DynamicBuffer<Node> nodes = EntityManager.AddBuffer<Node>(definition);
            for (int i = 0; i < ring.Count; i++) nodes.Add(ring[i]);
            AreaPolygon.CloseDefinitionRing(nodes);
            EntityManager.AddComponent<Updated>(definition);
            EntityManager.AddComponent<Deleted>(definition);
            EntityManager.AddComponent<Deleted>(old);
            SyncLog.Detail(LogTopic.Land, "AreaSync realize: lot surface '" + command.OldPrefabName + "' -> '" +
                command.NewPrefabName + "' on '" + command.OwnerPrefabName + "' from player " + origin + ".");
            return true;
        }

        private Entity FindLotSurface(Entity owner, Entity prefab, OwnedSurfaceReplaceCommand command)
        {
            if (!EntityManager.HasBuffer<global::Game.Areas.SubArea>(owner)) return Entity.Null;
            var wanted = new float2(command.CentroidX, command.CentroidZ);
            DynamicBuffer<global::Game.Areas.SubArea> subAreas =
                EntityManager.GetBuffer<global::Game.Areas.SubArea>(owner, true);
            for (int i = 0; i < subAreas.Length; i++)
            {
                Entity area = subAreas[i].m_Area;
                if (!EntityManager.Exists(area) || EntityManager.HasComponent<Deleted>(area) ||
                    !EntityManager.HasComponent<Surface>(area) ||
                    EntityManager.GetComponentData<PrefabRef>(area).m_Prefab != prefab) continue;
                float3[] ring = ReadRing(area);
                if (ring.Length == command.NodeCount &&
                    math.distance(CentroidOf(ring).xz, wanted) <= SurfaceCentroidTolerance)
                    return area;
            }
            return Entity.Null;
        }
    }
}
