using System;
using System.Collections.Generic;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Protocol;
using CS2MultiplayerMod.Game.Diagnostics;
using CS2MultiplayerMod.Game.Sync.Commands;
using CS2MultiplayerMod.Game.Sync.Infrastructure;
using Game;
using Game.Agents;
using Game.City;
using Game.Prefabs;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;

namespace CS2MultiplayerMod.Game.Sync.Channels
{
    /// <summary>
    /// Host-authoritative park &amp; leisure progression (City <see cref="LeisureTypeLevel"/> buffer),
    /// unlock cascade, and native level-up toast notifications. Holds
    /// <see cref="LeisureTypeLevelSystem"/> off on clients so the host alone awards park levels.
    /// </summary>
    public sealed class LeisureProgressionStateChannel : IStateChannel, IPumpedStateChannel
    {
        public const byte Id = 25;
        public byte ChannelId => Id;

        // Disables LeisureTypeLevelSystem on clients so park level-ups only originate from the host.
        private readonly LocalAuthorityHold _authority = new LocalAuthorityHold(
            "LeisureProgression",
            "park & leisure progression",
            "park leisure levels and unlocks",
            "leisure-progression authority",
            typeof(LeisureTypeLevelSystem));

        private readonly int[] _lastAuthoritativeLevel = new int[LeisureProgressionSnapshot.LeisureTypeCount];
        // False on first Apply so joining a mid-game city does not replay historical level-up toasts.
        private bool _hasBaseline;
        private EntityQuery _cityQuery;
        private EntityQuery _unlockQuery;
        private DeferredPrefabUnlocker _unlocks;
        private EndFrameBarrier _barrier;
        private EntityArchetype _levelUpEventArchetype;
        private World _world;
        private bool _ready;

        /// <summary>Caches singleton/unlock queries and the ECS event archetype for level-up toasts.</summary>
        private void Ensure(EntityManager em)
        {
            _world = em.World;
            if (_ready) return;

            _cityQuery = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerMoney>());
            _unlockQuery = em.CreateEntityQuery(ComponentType.ReadOnly<LeisureTypeUnlockData>());
            _unlocks = new DeferredPrefabUnlocker(em);
            _barrier = em.World.GetOrCreateSystemManaged<EndFrameBarrier>();
            _levelUpEventArchetype = em.CreateArchetype(
                ComponentType.ReadWrite<global::Game.Common.Event>(),
                ComponentType.ReadWrite<LeisureTypeLevelUpEvent>());
            _ready = true;
        }

        /// <summary>Host-only: serializes deduplicated, clamped, sorted City LeisureTypeLevel entries.</summary>
        public bool Capture(EntityManager em, NetworkWriter writer)
        {
            Ensure(em);
            if (_cityQuery.CalculateEntityCount() == 0) return false;

            Entity city = _cityQuery.GetSingletonEntity();
            if (!em.HasBuffer<LeisureTypeLevel>(city)) return false;

            DynamicBuffer<LeisureTypeLevel> buffer = em.GetBuffer<LeisureTypeLevel>(city, true);
            var snapshot = new LeisureProgressionSnapshot();
            var seen = new HashSet<byte>();
            for (int i = 0; i < buffer.Length; i++)
            {
                LeisureTypeLevel entry = buffer[i];
                int typeValue = (int)entry.m_LeisureType;
                if (typeValue < 0 || typeValue >= LeisureProgressionSnapshot.LeisureTypeCount) continue;
                byte leisureType = (byte)typeValue;
                if (!seen.Add(leisureType)) continue;

                int achieved = entry.m_AchievedLevel;
                if (achieved < 0) achieved = 0;
                else if (achieved > LeisureProgressionSnapshot.MaxAchievedLevel)
                    achieved = LeisureProgressionSnapshot.MaxAchievedLevel;

                snapshot.Entries.Add(new LeisureProgressionEntry
                {
                    LeisureType = leisureType,
                    AchievedLevel = achieved,
                    TotalExperience = entry.m_TotalExperience,
                });
            }

            // Deterministic ordering keeps unchanged snapshots byte-identical across host ticks.
            snapshot.Entries.Sort((left, right) => left.LeisureType.CompareTo(right.LeisureType));
            snapshot.Write(writer);
            return true;
        }

        /// <summary>Client-only: overwrites City leisure levels, unlocks missing prefabs, and emits new level-up toasts.</summary>
        public void Apply(EntityManager em, NetworkReader reader)
        {
            Ensure(em);
            LeisureProgressionSnapshot snapshot = LeisureProgressionSnapshot.Read(reader);

            MultiplayerService service = Mod.Service;
            if (service != null && service.GameplaySyncReady)
                _authority.Apply(em.World, service.Session);

            if (_cityQuery.CalculateEntityCount() == 0) return;
            Entity city = _cityQuery.GetSingletonEntity();
            if (!em.HasBuffer<LeisureTypeLevel>(city)) return;

            var achievedByType = new int[LeisureProgressionSnapshot.LeisureTypeCount];
            for (int i = 0; i < snapshot.Entries.Count; i++)
            {
                LeisureProgressionEntry entry = snapshot.Entries[i];
                achievedByType[entry.LeisureType] = entry.AchievedLevel;
            }

            NativeArray<Entity> unlockEntities = _unlockQuery.ToEntityArray(Allocator.Temp);
            NativeArray<LeisureTypeUnlockData> unlockData =
                _unlockQuery.ToComponentDataArray<LeisureTypeUnlockData>(Allocator.Temp);
            try
            {
                if (_hasBaseline)
                    QueueLevelUpNotifications(achievedByType, unlockEntities, unlockData);

                WriteCityLevels(em, city, snapshot);

                for (int i = 0; i < LeisureProgressionSnapshot.LeisureTypeCount; i++)
                    _lastAuthoritativeLevel[i] = achievedByType[i];
                _hasBaseline = true;

                int queued = ReconcileUnlocks(em, achievedByType, unlockEntities, unlockData);
                if (queued > 0)
                {
                    SyncLog.Detail(LogTopic.City, "LeisureProgression: queued " + queued +
                        " missing leisure type unlock(s).");
                }
            }
            finally
            {
                unlockData.Dispose();
                unlockEntities.Dispose();
            }
        }

        /// <summary>Applies deferred prefab unlocks and maintains the client authority hold every tick.</summary>
        public void Pump(EntityManager em)
        {
            _world = em.World;
            if (_unlocks != null) _unlocks.PruneCompleted();

            MultiplayerService service = Mod.Service;
            if (service != null && service.GameplaySyncReady)
                _authority.Apply(em.World, service.Session);
        }

        /// <summary>Clears baseline state and restores LeisureTypeLevelSystem on session exit or world switch.</summary>
        public void ResetPending()
        {
            if (_unlocks != null) _unlocks.Reset();
            _hasBaseline = false;
            Array.Clear(_lastAuthoritativeLevel, 0, _lastAuthoritativeLevel.Length);
            if (_world != null && _world.IsCreated) _authority.Restore(_world);
        }

        /// <summary>Replaces City LeisureTypeLevel buffer only when host level/XP values differ.</summary>
        private void WriteCityLevels(EntityManager em, Entity city, LeisureProgressionSnapshot snapshot)
        {
            DynamicBuffer<LeisureTypeLevel> buffer = em.GetBuffer<LeisureTypeLevel>(city);
            if (LevelsMatch(buffer, snapshot.Entries)) return;

            buffer.ResizeUninitialized(snapshot.Entries.Count);
            for (int i = 0; i < snapshot.Entries.Count; i++)
            {
                LeisureProgressionEntry target = snapshot.Entries[i];
                buffer[i] = new LeisureTypeLevel
                {
                    m_LeisureType = (LeisureType)target.LeisureType,
                    m_AchievedLevel = target.AchievedLevel,
                    m_TotalExperience = target.TotalExperience,
                };
            }
        }

        private static bool LevelsMatch(DynamicBuffer<LeisureTypeLevel> buffer,
            List<LeisureProgressionEntry> wanted)
        {
            if (buffer.Length != wanted.Count) return false;
            for (int i = 0; i < buffer.Length; i++)
            {
                LeisureTypeLevel current = buffer[i];
                LeisureProgressionEntry target = wanted[i];
                if ((byte)current.m_LeisureType != target.LeisureType ||
                    current.m_AchievedLevel != target.AchievedLevel ||
                    current.m_TotalExperience != target.TotalExperience)
                    return false;
            }
            return true;
        }

        /// <summary>Queues vanilla LeisureTypeLevelUpEvent notifications for levels gained after initial join.</summary>
        private void QueueLevelUpNotifications(
            int[] achievedByType,
            NativeArray<Entity> unlockEntities,
            NativeArray<LeisureTypeUnlockData> unlockData)
        {
            for (int type = 0; type < LeisureProgressionSnapshot.LeisureTypeCount; type++)
            {
                int previous = _lastAuthoritativeLevel[type];
                int next = achievedByType[type];
                if (next <= previous) continue;

                for (int level = previous + 1; level <= next; level++)
                {
                    // Level 1 is the unlocked base tier and does not fire a level-up popup.
                    if (level <= 1) continue;
                    Entity unlockEntity = FindUnlockEntity((LeisureType)type, level, unlockEntities, unlockData);
                    if (unlockEntity == Entity.Null) continue;

                    EntityCommandBuffer ecb = _barrier.CreateCommandBuffer();
                    Entity levelUpEvent = ecb.CreateEntity(_levelUpEventArchetype);
                    ecb.SetComponent(levelUpEvent, new LeisureTypeLevelUpEvent(unlockEntity, level));
                    SyncLog.Detail(LogTopic.City, "LeisureProgression: queued client level-up popup for type " +
                        type + " level " + level + ".");
                }
            }
        }

        /// <summary>Unlocks any park/leisure prefabs whose required level was reached on the host.</summary>
        private int ReconcileUnlocks(
            EntityManager em,
            int[] achievedByType,
            NativeArray<Entity> unlockEntities,
            NativeArray<LeisureTypeUnlockData> unlockData)
        {
            int queued = 0;
            for (int i = 0; i < unlockData.Length; i++)
            {
                int typeValue = (int)unlockData[i].m_LeisureType;
                if (typeValue < 0 || typeValue >= LeisureProgressionSnapshot.LeisureTypeCount) continue;
                if (unlockData[i].m_Level > achievedByType[typeValue]) continue;

                Entity unlockEntity = unlockEntities[i];
                bool locked = em.HasComponent<Locked>(unlockEntity) &&
                              em.IsComponentEnabled<Locked>(unlockEntity);
                if (locked && _unlocks.TryQueue(unlockEntity)) queued++;
            }
            return queued;
        }

        private static Entity FindUnlockEntity(
            LeisureType leisureType,
            int level,
            NativeArray<Entity> unlockEntities,
            NativeArray<LeisureTypeUnlockData> unlockData)
        {
            for (int i = 0; i < unlockData.Length; i++)
            {
                if (unlockData[i].m_LeisureType == leisureType && unlockData[i].m_Level == level)
                    return unlockEntities[i];
            }
            return Entity.Null;
        }
    }
}
