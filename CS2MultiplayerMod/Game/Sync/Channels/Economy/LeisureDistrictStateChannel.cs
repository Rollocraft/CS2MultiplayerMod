using System;
using System.Collections.Generic;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Protocol;
using CS2MultiplayerMod.Game.Diagnostics;
using CS2MultiplayerMod.Game.Sync.Commands;
using CS2MultiplayerMod.Game.Sync.Infrastructure;
using CS2MultiplayerMod.Game.Sync.Systems;
using Game.Areas;
using Game.Common;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace CS2MultiplayerMod.Game.Sync.Channels
{
    /// <summary>
    /// Host-authoritative park/leisure district economy, experience, and latest statistic
    /// snapshot, paired with <see cref="LeisureDistrictCorrectionSystem"/>.
    /// </summary>
    internal sealed class LeisureDistrictStateChannel : IStateChannel, IPumpedStateChannel
    {
        public const byte Id = 26;
        public byte ChannelId => Id;

        private readonly LeisureDistrictCorrectionSystem _correction;
        private EntityQuery _parks;
        private PrefabSystem _prefabs;
        private LeisureDistrictEconomySystem _economySystem;
        private bool _ready;
        private bool _captureWarned;

        internal LeisureDistrictStateChannel(LeisureDistrictCorrectionSystem correction)
        {
            _correction = correction;
        }

        /// <summary>Caches live park district query, prefab lookup, and vanilla economy calculator.</summary>
        private void Ensure(EntityManager em)
        {
            if (_ready) return;
            _parks = em.CreateEntityQuery(LeisureDistrictCorrectionSystem.CreateParkQueryDesc());
            _prefabs = em.World.GetOrCreateSystemManaged<PrefabSystem>();
            _economySystem = em.World.GetOrCreateSystemManaged<LeisureDistrictEconomySystem>();
            _ready = true;
        }

        /// <summary>Host-only: captures all active park districts and writes them to the channel stream.</summary>
        public bool Capture(EntityManager em, NetworkWriter writer)
        {
            Ensure(em);
            try
            {
                var snapshot = new LeisureDistrictSnapshot();
                if (!_parks.IsEmptyIgnoreFilter) CaptureParks(em, snapshot);

                snapshot.Write(writer);
                return true;
            }
            catch (Exception ex)
            {
                // Avoid spamming logs every 1 Hz if a future game update alters park components.
                if (_captureWarned) return false;
                _captureWarned = true;
                SyncLog.Warn(LogTopic.City, "LeisureDistrict: capture failed; channel skipped (logged once): " +
                    ex.Message);
                return false;
            }
        }

        /// <summary>Collects per-park live economy, experience, and latest daily statistic records.</summary>
        private void CaptureParks(EntityManager em, LeisureDistrictSnapshot snapshot)
        {
            NativeArray<Entity> entities = _parks.ToEntityArray(Allocator.Temp);
            NativeHashMap<Entity, LeisureDistrictEconomy> liveEconomies = default(NativeHashMap<Entity, LeisureDistrictEconomy>);
            try
            {
                // Compute fresh upkeep/revenue inline so host snapshot matches UI between simulation ticks.
                if (_economySystem != null && entities.Length > 0)
                    liveEconomies = _economySystem.CalculateEconomies(entities, Allocator.Temp);

                for (int i = 0; i < entities.Length; i++)
                {
                    Entity entity = entities[i];
                    Entity prefab = em.GetComponentData<PrefabRef>(entity).m_Prefab;
                    string prefabName = PrefabIndex.SafeName(_prefabs, prefab);
                    if (string.IsNullOrEmpty(prefabName)) continue;

                    // Park districts sync by prefab + polygon XZ centroid rather than host Entity indices.
                    if (!AreaPolygon.TryCentroidXZ(em, entity, out float3 anchor)) continue;

                    // Fall back to stored component only if CalculateEconomies could not compute an entry.
                    LeisureDistrictEconomy economy;
                    if (!liveEconomies.IsCreated || !liveEconomies.TryGetValue(entity, out economy))
                        economy = em.GetComponentData<LeisureDistrictEconomy>(entity);

                    var record = new LeisureDistrictRecord
                    {
                        PrefabName = prefabName,
                        AnchorX = anchor.x,
                        AnchorZ = anchor.z,
                        TicketRevenue = economy.m_TicketRevenue,
                        StaffExpense = economy.m_StaffExpense,
                        MaintenanceExpense = economy.m_MaintenanceExpense,
                        LandValueUpkeep = economy.m_LandValueUpkeep,
                        ParkClosed = economy.m_ParkClosed,
                        Experience = ReadExperience(em, entity),
                    };
                    CopyLatestStatistic(em, entity, record);
                    snapshot.Parks.Add(record);
                }
            }
            finally
            {
                if (liveEconomies.IsCreated) liveEconomies.Dispose();
                entities.Dispose();
            }

            if (snapshot.Parks.Count > LeisureDistrictSnapshot.MaxParks)
                throw new InvalidOperationException("Park count exceeds the leisure district channel cap.");

            // Sort canonically so snapshot bytes stay stable when entity iteration order varies.
            snapshot.Parks.Sort(CompareRecords);
        }

        /// <summary>Copies the most recent daily LeisureDistrictStatistic sample when present.</summary>
        private static void CopyLatestStatistic(EntityManager em, Entity entity, LeisureDistrictRecord record)
        {
            if (!em.HasBuffer<LeisureDistrictStatistic>(entity)) return;

            DynamicBuffer<LeisureDistrictStatistic> stats = em.GetBuffer<LeisureDistrictStatistic>(entity, true);
            if (stats.Length == 0) return;

            LeisureDistrictStatistic latest = stats[stats.Length - 1];
            record.HasStatistic = true;
            record.Visitors = latest.m_Visitors;
            record.Capacity = latest.m_Capacity;
            record.Revenue = latest.m_Revenue;
            record.MaintenancePercentage = latest.m_MaintenancePercentage;
            record.StatFrame = latest.m_Frame;
            record.AverageRating = latest.m_AverageRating;
            record.AverageRawPoints = latest.m_AverageRawPoints;
            record.AverageEffectivePoints = latest.m_AverageEffectivePoints;
        }

        /// <summary>Client-only: decodes the host park snapshot and installs it into the correction system.</summary>
        public void Apply(EntityManager em, NetworkReader reader)
        {
            Ensure(em);
            LeisureDistrictSnapshot snapshot = LeisureDistrictSnapshot.Read(reader);
            if (_correction == null)
                throw new InvalidOperationException("Leisure-district correction boundary is unavailable.");
            _correction.Install(snapshot);
        }

        /// <summary>Ensures client snapshot corrections are dropped as soon as gameplay sync stops.</summary>
        public void Pump(EntityManager em)
        {
            if (_correction != null) _correction.MaintainAuthority();
        }

        /// <summary>Clears cached park snapshot state on world transition or disconnect.</summary>
        public void ResetPending()
        {
            _captureWarned = false;
            if (_correction != null) _correction.ClearSnapshot();
        }

        /// <summary>Reads deduplicated, sorted LeisureTypeExperience entries for a park district.</summary>
        private static LeisureExperienceEntry[] ReadExperience(EntityManager em, Entity entity)
        {
            if (!em.HasBuffer<LeisureTypeExperience>(entity))
                return LeisureDistrictSnapshot.EmptyExperience;

            DynamicBuffer<LeisureTypeExperience> buffer = em.GetBuffer<LeisureTypeExperience>(entity, true);
            if (buffer.Length == 0) return LeisureDistrictSnapshot.EmptyExperience;

            var list = new List<LeisureExperienceEntry>(buffer.Length);
            var seen = new HashSet<byte>();
            for (int i = 0; i < buffer.Length; i++)
            {
                int typeValue = (int)buffer[i].m_LeisureType;
                if (typeValue < 0 || typeValue >= LeisureDistrictSnapshot.LeisureTypeCount) continue;
                byte leisureType = (byte)typeValue;
                if (!seen.Add(leisureType)) continue;

                list.Add(new LeisureExperienceEntry
                {
                    LeisureType = leisureType,
                    Count = buffer[i].m_Count,
                });
                if (list.Count >= LeisureDistrictSnapshot.MaxExperiencePerPark) break;
            }

            list.Sort((left, right) => left.LeisureType.CompareTo(right.LeisureType));
            return list.ToArray();
        }

        private static int CompareRecords(LeisureDistrictRecord left, LeisureDistrictRecord right)
        {
            int c = string.CompareOrdinal(left.PrefabName, right.PrefabName);
            if (c != 0) return c;
            int x = left.AnchorX.CompareTo(right.AnchorX);
            if (x != 0) return x;
            return left.AnchorZ.CompareTo(right.AnchorZ);
        }
    }
}
