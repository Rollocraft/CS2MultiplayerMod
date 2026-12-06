using System;
using System.Collections.Generic;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Session;
using CS2MultiplayerMod.Game.Diagnostics;
using CS2MultiplayerMod.Game.Sync.Commands;
using CS2MultiplayerMod.Game.Sync.Infrastructure;
using Game;
using Game.Agents;
using Game.Areas;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace CS2MultiplayerMod.Game.Sync.Systems
{
    /// <summary>
    /// Always-on client correction boundary for park/leisure districts, reasserting host
    /// economy, experience, and latest statistic records after native simulation writers run.
    /// </summary>
    public sealed partial class LeisureDistrictCorrectionSystem : GameSystemBase
    {
        // Maximum XZ distance squared (500 m radius) to tolerate slight centroid drift between peers.
        private const float MaxMatchDistanceSq = 250000f;

        private struct LivePark
        {
            public Entity Entity;
            public Entity Prefab;
            public float AnchorX;
            public float AnchorZ;
        }

        private PrefabIndex _prefabIndex;
        private EntityQuery _parkQuery;
        private readonly HashSet<Entity> _matched = new HashSet<Entity>();
        private readonly List<LivePark> _liveParks = new List<LivePark>();
        private LeisureDistrictSnapshot _snapshot;
        private bool _warned;

        /// <summary>Shared ECS query matching active park/leisure overlay districts (excluding Temp/Deleted).</summary>
        internal static EntityQueryDesc CreateParkQueryDesc() => new EntityQueryDesc
        {
            All = SyncQuery.ReadOnly<OverlayDistrict, LeisureDistrict, LeisureDistrictEconomy, Node, PrefabRef>(),
            None = SyncQuery.ReadOnly<Temp, Deleted>(),
        };

        protected override void OnCreate()
        {
            base.OnCreate();
            var prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            EntityQuery prefabQuery = GetEntityQuery(ComponentType.ReadOnly<PrefabData>());
            _prefabIndex = new PrefabIndex(prefabs, prefabQuery);
            _parkQuery = GetEntityQuery(CreateParkQueryDesc());
        }

        /// <summary>True while holding an active host snapshot as a synced client.</summary>
        internal bool HasActiveSnapshot => IsAuthoritativeClient();

        /// <summary>Stores the latest host snapshot and immediately reconciles client park districts.</summary>
        internal void Install(LeisureDistrictSnapshot snapshot)
        {
            _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
            CorrectAll();
        }

        /// <summary>Releases cached park snapshot and matching scratch state.</summary>
        internal void ClearSnapshot()
        {
            _snapshot = null;
            _matched.Clear();
            _liveParks.Clear();
            _warned = false;
        }

        /// <summary>Drops stale snapshots if the session disconnected or changed role.</summary>
        internal void MaintainAuthority()
        {
            if (_snapshot != null && !IsAuthoritativeClient()) ClearSnapshot();
        }

        protected override void OnUpdate() => CorrectAll();

        protected override void OnDestroy()
        {
            ClearSnapshot();
            base.OnDestroy();
        }

        private bool IsAuthoritativeClient()
        {
            if (_snapshot == null) return false;
            MultiplayerService service = Mod.Service;
            return service != null && service.GameplaySyncReady &&
                   service.Session.Role == SessionRole.Client;
        }

        /// <summary>Runs after each native leisure simulation writer to reassert host values.</summary>
        private void CorrectAll()
        {
            if (!IsAuthoritativeClient()) return;
            if (_snapshot.Parks.Count == 0 || _parkQuery.IsEmptyIgnoreFilter) return;

            try
            {
                ApplySnapshotToLiveParks();
            }
            catch (Exception ex)
            {
                if (_warned) return;
                _warned = true;
                SyncLog.Warn(LogTopic.City, "LeisureDistrict: correction failed (logged once): " +
                    ex.Message);
            }
        }

        /// <summary>Matches each host park record by prefab + nearest unmatched centroid and applies host state.</summary>
        private void ApplySnapshotToLiveParks()
        {
            NativeArray<Entity> entities = _parkQuery.ToEntityArray(Allocator.Temp);
            try
            {
                BuildLiveParks(entities);
                _matched.Clear();

                for (int i = 0; i < _snapshot.Parks.Count; i++)
                {
                    LeisureDistrictRecord record = _snapshot.Parks[i];
                    if (!_prefabIndex.TryResolve(record.PrefabName, out Entity wantedPrefab)) continue;

                    Entity target = MatchPark(wantedPrefab, record.AnchorX, record.AnchorZ);
                    if (target == Entity.Null) continue;

                    // Prevent two host records from matching the same client park entity.
                    _matched.Add(target);
                    ApplyEconomy(target, record);
                    ApplyExperience(target, record);
                    ApplyStatistic(target, record);
                }
            }
            finally
            {
                entities.Dispose();
                _liveParks.Clear();
                _matched.Clear();
            }
        }

        /// <summary>Indexes all live client park districts with their prefab and XZ polygon centroid.</summary>
        private void BuildLiveParks(NativeArray<Entity> entities)
        {
            _liveParks.Clear();
            for (int i = 0; i < entities.Length; i++)
            {
                Entity entity = entities[i];
                if (!AreaPolygon.TryCentroidXZ(EntityManager, entity, out float3 anchor)) continue;

                _liveParks.Add(new LivePark
                {
                    Entity = entity,
                    Prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab,
                    AnchorX = anchor.x,
                    AnchorZ = anchor.z,
                });
            }
        }

        /// <summary>Finds the closest unmatched live park with matching prefab within <see cref="MaxMatchDistanceSq"/>.</summary>
        private Entity MatchPark(Entity wantedPrefab, float anchorX, float anchorZ)
        {
            Entity best = Entity.Null;
            float bestSq = MaxMatchDistanceSq;
            for (int i = 0; i < _liveParks.Count; i++)
            {
                LivePark candidate = _liveParks[i];
                if (candidate.Prefab != wantedPrefab || _matched.Contains(candidate.Entity)) continue;
                float dx = candidate.AnchorX - anchorX;
                float dz = candidate.AnchorZ - anchorZ;
                float sq = dx * dx + dz * dz;
                if (sq > bestSq) continue;
                bestSq = sq;
                best = candidate.Entity;
            }
            return best;
        }

        /// <summary>Overwrites LeisureDistrictEconomy only on mismatch so unchanged chunks stay clean.</summary>
        private void ApplyEconomy(Entity entity, LeisureDistrictRecord record)
        {
            var wanted = new LeisureDistrictEconomy
            {
                m_TicketRevenue = record.TicketRevenue,
                m_StaffExpense = record.StaffExpense,
                m_MaintenanceExpense = record.MaintenanceExpense,
                m_LandValueUpkeep = record.LandValueUpkeep,
                m_ParkClosed = record.ParkClosed,
            };

            LeisureDistrictEconomy current = EntityManager.GetComponentData<LeisureDistrictEconomy>(entity);
            if (!EconomyEquals(current, wanted)) EntityManager.SetComponentData(entity, wanted);
        }

        /// <summary>Replaces park LeisureTypeExperience buffer only when counts or types differ.</summary>
        private void ApplyExperience(Entity entity, LeisureDistrictRecord record)
        {
            if (!EntityManager.HasBuffer<LeisureTypeExperience>(entity)) return;

            LeisureExperienceEntry[] wanted = record.Experience;
            DynamicBuffer<LeisureTypeExperience> buffer = EntityManager.GetBuffer<LeisureTypeExperience>(entity);
            if (ExperienceMatches(buffer, wanted)) return;

            buffer.ResizeUninitialized(wanted.Length);
            for (int i = 0; i < wanted.Length; i++)
            {
                buffer[i] = new LeisureTypeExperience
                {
                    m_LeisureType = (LeisureType)wanted[i].LeisureType,
                    m_Count = wanted[i].Count,
                };
            }
        }

        private static bool ExperienceMatches(DynamicBuffer<LeisureTypeExperience> buffer,
            LeisureExperienceEntry[] wanted)
        {
            if (buffer.Length != wanted.Length) return false;
            for (int i = 0; i < buffer.Length; i++)
            {
                LeisureTypeExperience current = buffer[i];
                if ((byte)current.m_LeisureType != wanted[i].LeisureType ||
                    current.m_Count != wanted[i].Count)
                    return false;
            }
            return true;
        }

        /// <summary>Updates the latest daily LeisureDistrictStatistic sample from the host snapshot.</summary>
        private void ApplyStatistic(Entity entity, LeisureDistrictRecord record)
        {
            if (!record.HasStatistic || !EntityManager.HasBuffer<LeisureDistrictStatistic>(entity)) return;

            var wanted = new LeisureDistrictStatistic
            {
                m_Visitors = record.Visitors,
                m_Capacity = record.Capacity,
                m_AverageRating = record.AverageRating,
                m_Revenue = record.Revenue,
                m_Frame = record.StatFrame,
                m_MaintenancePercentage = record.MaintenancePercentage,
                m_AverageRawPoints = record.AverageRawPoints,
                m_AverageEffectivePoints = record.AverageEffectivePoints,
            };

            DynamicBuffer<LeisureDistrictStatistic> stats = EntityManager.GetBuffer<LeisureDistrictStatistic>(entity);
            if (stats.Length == 0)
            {
                stats.Add(wanted);
                return;
            }

            int lastIndex = stats.Length - 1;
            if (!StatisticEquals(stats[lastIndex], wanted)) stats[lastIndex] = wanted;
        }

        internal static bool EconomyEquals(LeisureDistrictEconomy left, LeisureDistrictEconomy right) =>
            left.m_TicketRevenue == right.m_TicketRevenue &&
            left.m_StaffExpense == right.m_StaffExpense &&
            left.m_MaintenanceExpense == right.m_MaintenanceExpense &&
            left.m_LandValueUpkeep == right.m_LandValueUpkeep &&
            left.m_ParkClosed == right.m_ParkClosed;

        private static bool StatisticEquals(LeisureDistrictStatistic left, LeisureDistrictStatistic right) =>
            left.m_Visitors == right.m_Visitors &&
            left.m_Capacity == right.m_Capacity &&
            left.m_AverageRating.Equals(right.m_AverageRating) &&
            left.m_Revenue == right.m_Revenue &&
            left.m_Frame == right.m_Frame &&
            left.m_MaintenancePercentage == right.m_MaintenancePercentage &&
            left.m_AverageRawPoints.Equals(right.m_AverageRawPoints) &&
            left.m_AverageEffectivePoints.Equals(right.m_AverageEffectivePoints);
    }
}
