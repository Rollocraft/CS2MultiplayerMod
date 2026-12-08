using Game.Buildings;
using Game.Common;
using Game.Notifications;
using Game.Objects;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using CS2MultiplayerMod.Game.Sync.Commands;

namespace CS2MultiplayerMod.Game.Sync.Systems
{
    public partial class GrowableSyncSystem
    {
        /// <summary>Host condition and abandonment; condition is the level-up progress.</summary>
        private bool ApplyConditionAndState(Entity building, GrowableLifecycleCommand command)
        {
            _buildSync?.UpdateRemoteBuildingRoadExpectation(building, command.RoadConnected);
            if (EntityManager.HasComponent<BuildingCondition>(building))
            {
                BuildingCondition condition = EntityManager.GetComponentData<BuildingCondition>(building);
                if (condition.m_Condition != command.Condition)
                {
                    condition.m_Condition = command.Condition;
                    EntityManager.SetComponentData(building, condition);
                }
            }

            bool needsUpdate = SetAbandoned(building,
                (command.StateFlags & GrowableLifecycleCommand.StateAbandoned) != 0);
            needsUpdate |= SetCondemned(building,
                (command.StateFlags & GrowableLifecycleCommand.StateCondemned) != 0);

            bool hostConstructing =
                (command.Flags & GrowableLifecycleCommand.FlagUnderConstruction) != 0;
            bool localConstructing = EntityManager.HasComponent<UnderConstruction>(building);
            if (hostConstructing)
            {
                UnderConstruction construction = localConstructing
                    ? EntityManager.GetComponentData<UnderConstruction>(building)
                    : default(UnderConstruction);
                if (!localConstructing || construction.m_Progress != command.ConstructionProgress ||
                    construction.m_Speed != command.ConstructionSpeed)
                {
                    construction.m_Progress = command.ConstructionProgress;
                    construction.m_Speed = command.ConstructionSpeed;
                    if (localConstructing) EntityManager.SetComponentData(building, construction);
                    else
                    {
                        EntityManager.AddComponentData(building, construction);
                        needsUpdate = true;
                    }
                }
            }
            else if (localConstructing)
            {
                // BuildingConstructionSystem performs the completion side effects.
                UnderConstruction construction =
                    EntityManager.GetComponentData<UnderConstruction>(building);
                if (construction.m_Progress != byte.MaxValue)
                {
                    construction.m_Progress = byte.MaxValue;
                    EntityManager.SetComponentData(building, construction);
                    needsUpdate = true;
                }
            }
            return needsUpdate;
        }

        /// <summary>
        /// Completion also states the prefab; a missed level is repaired through BuildingConstructionSystem
        /// rather than by replacing PrefabRef.
        /// </summary>
        private bool RepairCompletedPrefab(Entity building, Entity hostPrefab,
            GrowableLifecycleCommand command)
        {
            if ((command.Flags & GrowableLifecycleCommand.FlagUnderConstruction) != 0 ||
                !IsGrowablePrefab(hostPrefab) ||
                !EntityManager.HasComponent<PrefabRef>(building)) return false;

            Entity currentPrefab = EntityManager.GetComponentData<PrefabRef>(building).m_Prefab;
            bool localConstructing = EntityManager.HasComponent<UnderConstruction>(building);
            if (currentPrefab == hostPrefab && !localConstructing) return false;

            UnderConstruction completion = localConstructing
                ? EntityManager.GetComponentData<UnderConstruction>(building)
                : default(UnderConstruction);
            if (completion.m_NewPrefab == hostPrefab && completion.m_Progress >= 100) return false;

            completion.m_NewPrefab = hostPrefab;
            completion.m_Progress = byte.MaxValue;
            if (completion.m_Speed == 0) completion.m_Speed = 1;
            if (localConstructing) EntityManager.SetComponentData(building, completion);
            else EntityManager.AddComponentData(building, completion);
            _repairedPrefabs++;
            return true;
        }

        /// <summary>
        /// Everything the game does when it abandons a building except moving the tenants out, which the
        /// occupancy and company rosters do.
        /// </summary>
        private bool SetAbandoned(Entity building, bool wanted)
        {
            if (EntityManager.HasComponent<Abandoned>(building) == wanted ||
                _buildingSettings.IsEmptyIgnoreFilter) return false;
            BuildingConfigurationData settings = _buildingSettings.GetSingleton<BuildingConfigurationData>();
            IconCommandBuffer icons = _icons.CreateCommandBuffer();
            if (!wanted)
            {
                EntityManager.RemoveComponent<Abandoned>(building);
                icons.Remove(building, settings.m_AbandonedNotification);
                return true;
            }

            // The local clock: after the session this machine lets it decay for the usual time.
            EntityManager.AddComponentData(building, new Abandoned { m_AbandonmentTime = _simulation.frameIndex });

            Building data = EntityManager.GetComponentData<Building>(building);
            bool usedElectricity = EntityManager.RemoveComponent<ElectricityConsumer>(building);
            bool usedWater = EntityManager.RemoveComponent<WaterConsumer>(building);
            if (data.m_RoadEdge != Entity.Null)
            {
                if (usedElectricity) EnqueueRoad(_electricityRoads.GetEdgeUpdateQueue(out JobHandle wires), wires);
                if (usedWater) EnqueueRoad(_waterRoads.GetEdgeUpdateQueue(out JobHandle pipes), pipes);
            }
            EntityManager.RemoveComponent<GarbageProducer>(building);
            EntityManager.RemoveComponent<MailProducer>(building);
            if (EntityManager.HasComponent<CrimeProducer>(building))
            {
                CrimeProducer crime = EntityManager.GetComponentData<CrimeProducer>(building);
                crime.m_Crime *= 2f;
                EntityManager.SetComponentData(building, crime);
            }

            data.m_Flags &= ~global::Game.Buildings.BuildingFlags.HighRentWarning;
            EntityManager.SetComponentData(building, data);
            icons.Remove(building, settings.m_HighRentNotification);
            icons.Remove(building, IconPriority.Problem);
            icons.Remove(building, IconPriority.FatalProblem);
            icons.Add(building, settings.m_AbandonedNotification, IconPriority.FatalProblem);
            return true;

            void EnqueueRoad(NativeQueue<Entity> roads, JobHandle writers)
            {
                writers.Complete();
                roads.Enqueue(data.m_RoadEdge);
            }
        }

        private bool SetCondemned(Entity building, bool wanted)
        {
            if (EntityManager.HasComponent<Condemned>(building) == wanted ||
                _buildingSettings.IsEmptyIgnoreFilter) return false;
            Entity notification = _buildingSettings.GetSingleton<BuildingConfigurationData>().m_CondemnedNotification;
            if (wanted)
            {
                EntityManager.AddComponent<Condemned>(building);
                // A ruin or an abandoned building keeps its own sign.
                if (!EntityManager.HasComponent<Destroyed>(building) &&
                    !EntityManager.HasComponent<Abandoned>(building))
                    _icons.CreateCommandBuffer().Add(building, notification, IconPriority.FatalProblem);
            }
            else
            {
                EntityManager.RemoveComponent<Condemned>(building);
                _icons.CreateCommandBuffer().Remove(building, notification);
            }
            return true;
        }
    }
}
