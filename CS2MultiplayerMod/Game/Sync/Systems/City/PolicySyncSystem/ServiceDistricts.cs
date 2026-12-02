using System.Collections.Generic;
using Game.Buildings;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Protocol.Messages;
using CS2MultiplayerMod.Core.Session;
using CS2MultiplayerMod.Core.Sync;
using CS2MultiplayerMod.Game.Diagnostics;
using CS2MultiplayerMod.Game.Sync.Commands;
using CS2MultiplayerMod.Game.Sync.Infrastructure;

namespace CS2MultiplayerMod.Game.Sync.Systems
{
    /// <summary>
    /// Which districts a service building serves. Assigning goes through the selection tool and removing
    /// edits the buffer directly, so both are caught by the same scan as policies and sent as the full set.
    /// </summary>
    public partial class PolicySyncSystem
    {
        private EntityQuery _serviceBuildings;
        private Dictionary<Entity, List<Entity>> _knownServiceDistricts = new Dictionary<Entity, List<Entity>>();
        private Dictionary<Entity, List<Entity>> _nextServiceDistricts = new Dictionary<Entity, List<Entity>>();
        private readonly LatestTargetRetryQueue<string, (ServiceDistrictCommand cmd, int origin)>
            _serviceDistrictRetry = new LatestTargetRetryQueue<string, (ServiceDistrictCommand, int)>(
                MaxPendingTargets, TargetRetryWindowMs);

        private void InitializeServiceDistricts()
        {
            _serviceBuildings = GetEntityQuery(new EntityQueryDesc
            {
                All = SyncQuery.ReadOnly<Building, PrefabRef, global::Game.Objects.Transform>(),
                Any = Game17Types.ServiceDistrictBuffers(),
                None = SyncQuery.ReadOnly<Temp, Deleted, Owner>(),
            });
        }

        private void ClearServiceDistricts()
        {
            _knownServiceDistricts.Clear();
            _nextServiceDistricts.Clear();
            _serviceDistrictRetry.Clear();
        }

        private void ScanServiceDistricts(MultiplayerSession session)
        {
            _nextServiceDistricts.Clear();
            if (!_serviceBuildings.IsEmptyIgnoreFilter)
            {
                NativeArray<Entity> buildings = _serviceBuildings.ToEntityArray(Allocator.Temp);
                try
                {
                    for (int i = 0; i < buildings.Length; i++)
                    {
                        var current = new List<Entity>();
                        Game17Types.ReadServiceDistricts(EntityManager, buildings[i], current);
                        _nextServiceDistricts[buildings[i]] = current;
                        if (_primed && _knownServiceDistricts.TryGetValue(buildings[i], out List<Entity> old) &&
                            !SameDistricts(old, current))
                            SendServiceDistricts(session, buildings[i], current);
                    }
                }
                finally
                {
                    buildings.Dispose();
                }
            }

            var swap = _knownServiceDistricts;
            _knownServiceDistricts = _nextServiceDistricts;
            _nextServiceDistricts = swap;
        }

        private static bool SameDistricts(List<Entity> a, List<Entity> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (!b.Contains(a[i])) return false;
            return true;
        }

        private void SendServiceDistricts(MultiplayerSession session, Entity building, List<Entity> districts)
        {
            string buildingName = _prefabSystem.GetPrefabName(
                EntityManager.GetComponentData<PrefabRef>(building).m_Prefab);
            if (string.IsNullOrEmpty(buildingName)) return;

            var names = new List<string>();
            var xs = new List<float>();
            var zs = new List<float>();
            for (int i = 0; i < districts.Count && names.Count < ServiceDistrictCommand.MaxDistricts; i++)
            {
                Entity district = districts[i];
                if (!EntityManager.Exists(district) || !EntityManager.HasComponent<PrefabRef>(district) ||
                    !TryAnchor(EntityPolicyCommand.KindDistrict, district, out float3 anchor)) continue;
                string name = _prefabSystem.GetPrefabName(EntityManager.GetComponentData<PrefabRef>(district).m_Prefab);
                if (string.IsNullOrEmpty(name)) continue;
                names.Add(name);
                xs.Add(anchor.x);
                zs.Add(anchor.z);
            }

            float3 position = EntityManager.GetComponentData<global::Game.Objects.Transform>(building).m_Position;
            var command = new ServiceDistrictCommand
            {
                BuildingPrefabName = buildingName,
                AnchorX = position.x, AnchorY = position.y, AnchorZ = position.z,
                DistrictPrefabNames = names.ToArray(),
                DistrictX = xs.ToArray(),
                DistrictZ = zs.ToArray(),
            };
            session.SendCommand(0, ServiceDistrictCommand.Id, command.Encode());
            SyncLog.Detail(LogTopic.City, "PolicySync captured " + names.Count +
                " service district(s) on '" + buildingName + "'.");
        }

        private void ApplyServiceDistrictMessage(SimulationCommandMessage message)
        {
            if (!CommandDecode.TryDecode(message, ServiceDistrictCommand.Decode, LogTopic.City,
                    "PolicySync", out ServiceDistrictCommand command))
                return;
            string key = ServiceDistrictKey(command);
            if (TryApplyServiceDistricts(command, message.OriginPlayerId)) _serviceDistrictRetry.Remove(key);
            else if (!_serviceDistrictRetry.SetLatest(key, (command, message.OriginPlayerId)))
                SyncLog.Warn(LogTopic.City, "PolicySync: service district retry queue is full; " +
                    "the oldest pending assignment was shed.");
        }

        private void PumpServiceDistrictRetries(long now)
        {
            _serviceDistrictRetry.Observe(now, RealizeGate.WorldBuildingHeld);
            _serviceDistrictRetry.Pump(pending => TryApplyServiceDistricts(pending.cmd, pending.origin),
                pending => SyncLog.Warn(LogTopic.City, "PolicySync: service districts for '" +
                    pending.cmd.BuildingPrefabName + "' never found their building or districts; dropped."));
        }

        private static string ServiceDistrictKey(ServiceDistrictCommand command) =>
            "sd|" + ReplicationGuard.Key(command.BuildingPrefabName,
                new float3(command.AnchorX, command.AnchorY, command.AnchorZ));

        /// <summary>False while the building or one of its districts can still appear.</summary>
        private bool TryApplyServiceDistricts(ServiceDistrictCommand command, int origin)
        {
            if (!_prefabIndex.TryResolve(command.BuildingPrefabName, out Entity buildingPrefab)) return true;
            Entity building = Entity.Null;
            float bestSq = 16f;
            SearchTargets(_serviceBuildings, buildingPrefab, EntityPolicyCommand.KindBuilding,
                new float3(command.AnchorX, command.AnchorY, command.AnchorZ), ref building, ref bestSq);
            if (building == Entity.Null) return false;

            var districts = new List<Entity>(command.DistrictPrefabNames.Length);
            for (int i = 0; i < command.DistrictPrefabNames.Length; i++)
            {
                Entity district = FindTarget(EntityPolicyCommand.KindDistrict, command.DistrictPrefabNames[i],
                    new float3(command.DistrictX[i], 0f, command.DistrictZ[i]));
                if (district == Entity.Null) return false;
                districts.Add(district);
            }

            Game17Types.WriteServiceDistricts(EntityManager, building, districts);
            // As the selection tool does after an assignment, so coverage and dispatch re-read it.
            EntityManager.AddComponent<Updated>(building);
            // Our own write is not a local edit to send back.
            var applied = new List<Entity>();
            Game17Types.ReadServiceDistricts(EntityManager, building, applied);
            _knownServiceDistricts[building] = applied;
            SyncLog.Detail(LogTopic.City, "PolicySync realize: " + districts.Count +
                " service district(s) on '" + command.BuildingPrefabName + "' from player " + origin + ".");
            return true;
        }
    }
}
