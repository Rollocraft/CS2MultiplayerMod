using System;
using System.Collections.Generic;
using System.Text;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Protocol.Messages;
using CS2MultiplayerMod.Core.Session;
using CS2MultiplayerMod.Core.Sync;
using CS2MultiplayerMod.Game.Diagnostics;
using CS2MultiplayerMod.Game.Sync.Commands;
using CS2MultiplayerMod.Game.Sync.Infrastructure;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace CS2MultiplayerMod.Game.Sync.Systems
{
    /// <summary>
    /// Replicates building <see cref="ServiceDistrict"/> and <see cref="ServiceOverlayDistrict"/>
    /// assignments by a 1 Hz scan, handling add, remove, and clear-all uniformly.
    /// </summary>
    public sealed partial class ServiceDistrictSyncSystem : CommandSyncSystem
    {
        // Poll at 1 Hz; works even while paused because this system runs in UIUpdate.
        private const long ScanIntervalMs = 1000;
        // Wait up to 15 s for a newly built building or park zone to finish spawning on the receiver.
        private const long TargetRetryWindowMs = 15000;
        private const int MaxPendingTargets = 256;
        // Cross-machine spatial match radii squared: 4 m for buildings, 500 m for district/park centroids.
        private const float MaxBuildingMatchSq = 16f;
        private const float MaxDistrictMatchSq = 250000f;

        private readonly ReplicationGuard _guard = new ReplicationGuard();
        private readonly LatestTargetRetryQueue<string, (ServiceDistrictAssignmentCommand cmd, int origin)> _targetRetry =
            new LatestTargetRetryQueue<string, (ServiceDistrictAssignmentCommand, int)>(
                MaxPendingTargets, TargetRetryWindowMs);

        private PrefabSystem _prefabSystem;
        private PrefabIndex _prefabIndex;
        private EntityQuery _serviceBuildings;
        private EntityQuery _overlayBuildings;
        private EntityQuery _districts;
        private EntityQuery _overlayDistricts;

        private Dictionary<Entity, List<ServiceDistrictTarget>> _knownService =
            new Dictionary<Entity, List<ServiceDistrictTarget>>();
        private Dictionary<Entity, List<ServiceDistrictTarget>> _nextService =
            new Dictionary<Entity, List<ServiceDistrictTarget>>();
        private Dictionary<Entity, List<ServiceDistrictTarget>> _knownOverlay =
            new Dictionary<Entity, List<ServiceDistrictTarget>>();
        private Dictionary<Entity, List<ServiceDistrictTarget>> _nextOverlay =
            new Dictionary<Entity, List<ServiceDistrictTarget>>();
        private bool _primed;
        private long _lastScanMs;

        protected override void OnCreate()
        {
            base.OnCreate();

            _prefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            _prefabIndex = new PrefabIndex(_prefabSystem, GetEntityQuery(ComponentType.ReadOnly<PrefabData>()));

            // Classic city service operating districts (police, garbage, health, etc.).
            _serviceBuildings = GetEntityQuery(new EntityQueryDesc
            {
                All = SyncQuery.ReadOnly<Building, PrefabRef, global::Game.Objects.Transform, ServiceDistrict>(),
                None = SyncQuery.ReadOnly<Temp, Deleted, Owner>(),
            });

            // Park Adventures overlay operating districts (park maintenance / leisure buildings).
            _overlayBuildings = GetEntityQuery(new EntityQueryDesc
            {
                All = SyncQuery.ReadOnly<Building, PrefabRef, global::Game.Objects.Transform, ServiceOverlayDistrict>(),
                None = SyncQuery.ReadOnly<Temp, Deleted, Owner>(),
            });

            _districts = GetEntityQuery(new EntityQueryDesc
            {
                All = SyncQuery.ReadOnly<District, Node, PrefabRef>(),
                None = SyncQuery.ReadOnly<Temp, Deleted>(),
            });

            _overlayDistricts = GetEntityQuery(new EntityQueryDesc
            {
                All = SyncQuery.ReadOnly<OverlayDistrict, Node, PrefabRef>(),
                None = SyncQuery.ReadOnly<Temp, Deleted>(),
            });

            ListenFor(new[] { ServiceDistrictAssignmentCommand.Id },
                ServiceDistrictAssignmentCommand.MaxEncodedBytes);
        }

        protected override void DrainQueue()
        {
            _knownService.Clear();
            _nextService.Clear();
            _knownOverlay.Clear();
            _nextOverlay.Clear();
            _primed = false;
            _targetRetry.Clear();
            _guard.Clear();
            SyncInbox.Clear(_incoming);
        }

        protected override void OnUpdate()
        {
            using (Diagnostics.SyncProfiler.Measure("ServiceDistrictSync"))
            {
                MultiplayerService service = Mod.Service;
                if (service == null) return;

                MultiplayerSession session = service.Session;
                if (!service.GameplaySyncReady)
                {
                    DrainQueue();
                    return;
                }

                long now = service.NowMs;
                _guard.Prune(now);
                ApplyIncoming(session, now);

                if (now - _lastScanMs < ScanIntervalMs) return;
                _lastScanMs = now;
                Scan(session, now);
            }
        }

        // ---- Capture -----------------------------------------------------------

        /// <summary>Scans both ServiceDistrict and ServiceOverlayDistrict assignments at 1 Hz and swaps baselines.</summary>
        private void Scan(MultiplayerSession session, long now)
        {
            _nextService.Clear();
            _nextOverlay.Clear();

            ScanBuildings(session, now, _serviceBuildings, false, _knownService, _nextService);
            ScanBuildings(session, now, _overlayBuildings, true, _knownOverlay, _nextOverlay);

            Dictionary<Entity, List<ServiceDistrictTarget>> swapService = _knownService;
            _knownService = _nextService;
            _nextService = swapService;

            Dictionary<Entity, List<ServiceDistrictTarget>> swapOverlay = _knownOverlay;
            _knownOverlay = _nextOverlay;
            _nextOverlay = swapOverlay;

            _primed = true;
        }

        private void ScanBuildings(
            MultiplayerSession session,
            long now,
            EntityQuery query,
            bool isOverlay,
            Dictionary<Entity, List<ServiceDistrictTarget>> known,
            Dictionary<Entity, List<ServiceDistrictTarget>> next)
        {
            if (query.IsEmptyIgnoreFilter) return;

            NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp);
            try
            {
                for (int i = 0; i < entities.Length; i++)
                {
                    Entity building = entities[i];
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(building).m_Prefab;
                    string buildingPrefabName = _prefabIndex.NameOf(prefab);
                    if (string.IsNullOrEmpty(buildingPrefabName)) continue;

                    float3 buildingPos = EntityManager.GetComponentData<global::Game.Objects.Transform>(building).m_Position;
                    List<ServiceDistrictTarget> current = ReadTargets(building, isOverlay);
                    bool had = known.TryGetValue(building, out List<ServiceDistrictTarget> old);
                    next[building] = current;

                    // First scan only primes baselines so already-loaded assignments are not re-sent on join.
                    if (!_primed) continue;
                    bool changed = had ? !TargetListsEqual(old, current) : current.Count > 0;
                    if (!changed) continue;

                    // Skip echoing back an assignment that we just applied from a remote peer.
                    string guardKey = GuardKey(isOverlay, buildingPrefabName, buildingPos, current);
                    if (_guard.Consume(guardKey, now)) continue;

                    int sendCount = current.Count;
                    if (sendCount > ServiceDistrictAssignmentCommand.MaxDistricts)
                    {
                        SyncLog.Warn(LogTopic.City, "ServiceDistrictSync: '" + buildingPrefabName +
                            "' has " + sendCount + " districts; clamping to " +
                            ServiceDistrictAssignmentCommand.MaxDistricts + ".");
                        sendCount = ServiceDistrictAssignmentCommand.MaxDistricts;
                    }

                    var districts = new ServiceDistrictTarget[sendCount];
                    for (int d = 0; d < sendCount; d++) districts[d] = current[d];

                    var command = new ServiceDistrictAssignmentCommand
                    {
                        IsOverlay = isOverlay,
                        BuildingPrefabName = buildingPrefabName,
                        BuildingX = buildingPos.x,
                        BuildingY = buildingPos.y,
                        BuildingZ = buildingPos.z,
                        Districts = districts,
                    };
                    session.SendCommand(0, ServiceDistrictAssignmentCommand.Id, command.Encode());
                    SyncLog.Detail(LogTopic.City, "ServiceDistrictSync captured " + sendCount +
                        (isOverlay ? " overlay" : " service") + " district(s) on '" +
                        buildingPrefabName + "'.");
                }
            }
            finally
            {
                entities.Dispose();
            }
        }

        /// <summary>Reads and sorts the building's current service or overlay district targets canonically.</summary>
        private List<ServiceDistrictTarget> ReadTargets(Entity building, bool isOverlay)
        {
            var targets = new List<ServiceDistrictTarget>();
            if (isOverlay)
            {
                DynamicBuffer<ServiceOverlayDistrict> buffer =
                    EntityManager.GetBuffer<ServiceOverlayDistrict>(building, true);
                for (int i = 0; i < buffer.Length; i++)
                {
                    if (TryReadDistrictTarget(buffer[i].m_District, out ServiceDistrictTarget target))
                        targets.Add(target);
                }
            }
            else
            {
                DynamicBuffer<ServiceDistrict> buffer =
                    EntityManager.GetBuffer<ServiceDistrict>(building, true);
                for (int i = 0; i < buffer.Length; i++)
                {
                    if (TryReadDistrictTarget(buffer[i].m_District, out ServiceDistrictTarget target))
                        targets.Add(target);
                }
            }

            targets.Sort(CompareTargets);
            return targets;
        }

        /// <summary>Resolves a district entity into a portable prefab name + polygon XZ centroid anchor.</summary>
        private bool TryReadDistrictTarget(Entity district, out ServiceDistrictTarget target)
        {
            target = default(ServiceDistrictTarget);
            if (district == Entity.Null || !EntityManager.Exists(district)) return false;
            if (!EntityManager.HasComponent<PrefabRef>(district) ||
                !EntityManager.HasBuffer<Node>(district))
                return false;

            Entity prefab = EntityManager.GetComponentData<PrefabRef>(district).m_Prefab;
            string prefabName = _prefabIndex.NameOf(prefab);
            if (string.IsNullOrEmpty(prefabName)) return false;
            if (!AreaPolygon.TryCentroidXZ(EntityManager, district, out float3 anchor)) return false;

            target = new ServiceDistrictTarget
            {
                PrefabName = prefabName,
                AnchorX = anchor.x,
                AnchorY = anchor.y,
                AnchorZ = anchor.z,
            };
            return true;
        }

        // ---- Realize -----------------------------------------------------------

        /// <summary>Pumps delayed retries (holding during world-building locks) and drains new incoming assignments.</summary>
        private void ApplyIncoming(MultiplayerSession session, long now)
        {
            _targetRetry.Observe(now, RealizeGate.WorldBuildingHeld);
            _targetRetry.Pump(
                pending => TryApply(pending.cmd, pending.origin, now),
                pending =>
                {
                    if (RecentRemovals.Near(new float3(pending.cmd.BuildingX, pending.cmd.BuildingY,
                            pending.cmd.BuildingZ), 16f, now))
                    {
                        SyncLog.Warn(LogTopic.City, "ServiceDistrictSync: '" +
                            pending.cmd.BuildingPrefabName +
                            "' was bulldozed while its service districts changed; dropped.");
                        return;
                    }

                    SyncInbox.RequestResync(ResyncReport
                        .Create("service district assignment target did not resolve",
                            "service-district", ResyncEvidence.MissingTarget)
                        .About((pending.cmd.IsOverlay ? "overlay" : "service") +
                               " districts on '" + pending.cmd.BuildingPrefabName + "'")
                        .Tried("retried for 15 s of eligible time, excluding dependency holds"));
                });

            while (_incoming.TryDequeue(out SimulationCommandMessage message))
            {
                if (message.OriginPlayerId == session.LocalPlayerId) continue;

                if (!CommandDecode.TryDecode(message, ServiceDistrictAssignmentCommand.Decode,
                        LogTopic.City, "ServiceDistrictSync", out ServiceDistrictAssignmentCommand command))
                    continue;

                if (!TryApply(command, message.OriginPlayerId, now))
                    QueueRetry(command, message.OriginPlayerId);
                else
                    _targetRetry.Remove(PendingKey(command));
            }
        }

        /// <summary>Resolves the local building + all target districts; returns false to retry if any target is missing yet.</summary>
        private bool TryApply(ServiceDistrictAssignmentCommand command, int origin, long now)
        {
            if (!_prefabIndex.TryResolve(command.BuildingPrefabName, out Entity buildingPrefab))
            {
                SyncLog.Warn(LogTopic.City, "ServiceDistrictSync: unknown building prefab '" +
                    command.BuildingPrefabName + "'; skipping.");
                return true;
            }

            var buildingAnchor = new float3(command.BuildingX, command.BuildingY, command.BuildingZ);
            EntityQuery buildingQuery = command.IsOverlay ? _overlayBuildings : _serviceBuildings;
            Entity building = FindBuilding(buildingQuery, buildingPrefab, buildingAnchor, out float3 localBuildingPos);
            if (building == Entity.Null) return false;

            ServiceDistrictTarget[] wantedTargets = command.Districts;
            var resolvedDistricts = new List<Entity>(wantedTargets != null ? wantedTargets.Length : 0);
            if (!TryResolveDistricts(command.IsOverlay, wantedTargets, resolvedDistricts)) return false;

            bool changed = ApplyDistrictBuffer(building, command.IsOverlay, resolvedDistricts);
            if (changed && !EntityManager.HasComponent<Updated>(building))
                EntityManager.AddComponent<Updated>(building);

            List<ServiceDistrictTarget> realizedTargets = ReadTargets(building, command.IsOverlay);
            if (command.IsOverlay) _knownOverlay[building] = realizedTargets;
            else _knownService[building] = realizedTargets;

            _guard.Mark(GuardKey(command.IsOverlay, command.BuildingPrefabName, localBuildingPos,
                realizedTargets), now);

            SyncLog.Detail(LogTopic.City, "ServiceDistrictSync realize: " + resolvedDistricts.Count +
                (command.IsOverlay ? " overlay" : " service") + " district(s) on '" +
                command.BuildingPrefabName + "' from player " + origin +
                (changed ? " (updated)." : " (unchanged)."));
            return true;
        }

        private bool TryResolveDistricts(bool isOverlay, ServiceDistrictTarget[] wantedTargets,
            List<Entity> resolved)
        {
            if (wantedTargets == null || wantedTargets.Length == 0) return true;

            EntityQuery districtQuery = isOverlay ? _overlayDistricts : _districts;
            for (int i = 0; i < wantedTargets.Length; i++)
            {
                ServiceDistrictTarget target = wantedTargets[i];
                if (!_prefabIndex.TryResolve(target.PrefabName, out Entity districtPrefab))
                {
                    SyncLog.Warn(LogTopic.City, "ServiceDistrictSync: unknown district prefab '" +
                        target.PrefabName + "'; skipping entry.");
                    continue;
                }

                Entity district = FindDistrict(districtQuery, districtPrefab,
                    new float3(target.AnchorX, target.AnchorY, target.AnchorZ));
                if (district == Entity.Null) return false;
                if (!resolved.Contains(district)) resolved.Add(district);
            }
            return true;
        }

        /// <summary>Replaces the building's entire ServiceDistrict or ServiceOverlayDistrict buffer when changed.</summary>
        private bool ApplyDistrictBuffer(Entity building, bool isOverlay, List<Entity> resolvedDistricts)
        {
            if (isOverlay)
            {
                DynamicBuffer<ServiceOverlayDistrict> buffer =
                    EntityManager.GetBuffer<ServiceOverlayDistrict>(building);
                if (OverlayBufferMatches(buffer, resolvedDistricts)) return false;

                buffer.Clear();
                for (int i = 0; i < resolvedDistricts.Count; i++)
                    buffer.Add(new ServiceOverlayDistrict(resolvedDistricts[i]));
                return true;
            }

            DynamicBuffer<ServiceDistrict> serviceBuffer = EntityManager.GetBuffer<ServiceDistrict>(building);
            if (ServiceBufferMatches(serviceBuffer, resolvedDistricts)) return false;

            serviceBuffer.Clear();
            for (int i = 0; i < resolvedDistricts.Count; i++)
                serviceBuffer.Add(new ServiceDistrict(resolvedDistricts[i]));
            return true;
        }

        private Entity FindBuilding(EntityQuery query, Entity prefab, float3 anchor, out float3 matchedPos)
        {
            matchedPos = default(float3);
            if (query.IsEmptyIgnoreFilter) return Entity.Null;

            Entity best = Entity.Null;
            float bestSq = MaxBuildingMatchSq;
            NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp);
            try
            {
                for (int i = 0; i < entities.Length; i++)
                {
                    Entity candidate = entities[i];
                    if (EntityManager.GetComponentData<PrefabRef>(candidate).m_Prefab != prefab) continue;
                    float3 pos = EntityManager.GetComponentData<global::Game.Objects.Transform>(candidate).m_Position;
                    float d = math.distancesq(pos, anchor);
                    if (d > bestSq) continue;
                    bestSq = d;
                    best = candidate;
                    matchedPos = pos;
                }
            }
            finally
            {
                entities.Dispose();
            }

            return best;
        }

        private Entity FindDistrict(EntityQuery query, Entity prefab, float3 anchor)
        {
            if (query.IsEmptyIgnoreFilter) return Entity.Null;

            Entity best = Entity.Null;
            float bestSq = MaxDistrictMatchSq;
            NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp);
            try
            {
                for (int i = 0; i < entities.Length; i++)
                {
                    Entity candidate = entities[i];
                    if (EntityManager.GetComponentData<PrefabRef>(candidate).m_Prefab != prefab) continue;
                    if (!AreaPolygon.TryCentroidXZ(EntityManager, candidate, out float3 centroid)) continue;
                    float dx = centroid.x - anchor.x;
                    float dz = centroid.z - anchor.z;
                    float d = dx * dx + dz * dz;
                    if (d > bestSq) continue;
                    bestSq = d;
                    best = candidate;
                }
            }
            finally
            {
                entities.Dispose();
            }

            return best;
        }

        private void QueueRetry(ServiceDistrictAssignmentCommand command, int origin)
        {
            if (!_targetRetry.SetLatest(PendingKey(command), (command, origin)))
            {
                SyncLog.Warn(LogTopic.City,
                    "ServiceDistrictSync: pending-target queue reached its bounded limit; " +
                    "requesting world recovery.");
                SyncInbox.RequestResync(ResyncReport
                    .Create("service district retry queue overflow", "service-district",
                        ResyncEvidence.StreamLoss)
                    .About("service district retry queue")
                    .Tried("nothing - the oldest queued assignment was shed to stay within the bound"));
            }

            SyncLog.Trace(LogTopic.City, "service district target retrying overlay=" +
                (command.IsOverlay ? "1" : "0") + " prefab=" + command.BuildingPrefabName);
        }

        // ---- Helpers -----------------------------------------------------------

        private static string PendingKey(ServiceDistrictAssignmentCommand command) =>
            (command.IsOverlay ? "1|" : "0|") + ReplicationGuard.Key(
                command.BuildingPrefabName,
                new float3(command.BuildingX, command.BuildingY, command.BuildingZ));

        private static string GuardKey(bool isOverlay, string buildingPrefabName, float3 buildingPos,
            List<ServiceDistrictTarget> sortedTargets)
        {
            var sb = new StringBuilder(96);
            sb.Append("sd|");
            sb.Append(isOverlay ? '1' : '0');
            sb.Append('|');
            sb.Append(ReplicationGuard.Key(buildingPrefabName, buildingPos));
            for (int i = 0; i < sortedTargets.Count; i++)
            {
                ServiceDistrictTarget t = sortedTargets[i];
                sb.Append('|');
                sb.Append(ReplicationGuard.Key(t.PrefabName, new float3(t.AnchorX, t.AnchorY, t.AnchorZ)));
            }
            return sb.ToString();
        }

        private static int CompareTargets(ServiceDistrictTarget left, ServiceDistrictTarget right)
        {
            int c = string.CompareOrdinal(left.PrefabName, right.PrefabName);
            if (c != 0) return c;

            long lx = QuantizeCoord(left.AnchorX);
            long rx = QuantizeCoord(right.AnchorX);
            if (lx != rx) return lx < rx ? -1 : 1;

            long lz = QuantizeCoord(left.AnchorZ);
            long rz = QuantizeCoord(right.AnchorZ);
            if (lz != rz) return lz < rz ? -1 : 1;

            long ly = QuantizeCoord(left.AnchorY);
            long ry = QuantizeCoord(right.AnchorY);
            if (ly != ry) return ly < ry ? -1 : 1;

            return 0;
        }

        private static bool TargetListsEqual(List<ServiceDistrictTarget> left, List<ServiceDistrictTarget> right)
        {
            if (left.Count != right.Count) return false;
            for (int i = 0; i < left.Count; i++)
            {
                if (!string.Equals(left[i].PrefabName, right[i].PrefabName, StringComparison.Ordinal))
                    return false;
                if (QuantizeCoord(left[i].AnchorX) != QuantizeCoord(right[i].AnchorX) ||
                    QuantizeCoord(left[i].AnchorY) != QuantizeCoord(right[i].AnchorY) ||
                    QuantizeCoord(left[i].AnchorZ) != QuantizeCoord(right[i].AnchorZ))
                    return false;
            }
            return true;
        }

        private static long QuantizeCoord(float value) => (long)math.round(value * 2f);

        private static bool ServiceBufferMatches(DynamicBuffer<ServiceDistrict> buffer, List<Entity> wanted)
        {
            if (buffer.Length != wanted.Count) return false;
            for (int i = 0; i < buffer.Length; i++)
                if (buffer[i].m_District != wanted[i]) return false;
            return true;
        }

        private static bool OverlayBufferMatches(DynamicBuffer<ServiceOverlayDistrict> buffer,
            List<Entity> wanted)
        {
            if (buffer.Length != wanted.Count) return false;
            for (int i = 0; i < buffer.Length; i++)
                if (buffer[i].m_District != wanted[i]) return false;
            return true;
        }
    }
}
