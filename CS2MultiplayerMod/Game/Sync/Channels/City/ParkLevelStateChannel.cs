using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Game;
using Game.City;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Protocol;
using CS2MultiplayerMod.Core.Session;
using CS2MultiplayerMod.Game.Diagnostics;
using CS2MultiplayerMod.Game.Sync.Infrastructure;

namespace CS2MultiplayerMod.Game.Sync.Channels
{
    /// <summary>
    /// Park type Exp and levels (game 1.7.0). Each city earns them from its own visitors, and they unlock
    /// attractions and policies, so the host's totals decide: a client holds its level system off and
    /// replays the unlocks and level-up popups from the host's numbers.
    /// </summary>
    public sealed class ParkLevelStateChannel : IStateChannel, IPumpedStateChannel
    {
        public const byte Id = 25;
        public byte ChannelId => Id;

        private const int MaxEntries = 16;
        private const int MaxLevel = 64;

        private static readonly Type LevelSystemType = typeof(global::Game.Simulation.SimulationSystem)
            .Assembly.GetType("Game.Simulation.LeisureTypeLevelSystem");

        private readonly LocalAuthorityHold _authority = new LocalAuthorityHold(
            "ParkLevels", "park type progression", "park Exp, levels and their unlocks",
            "park authority", LevelSystemType != null ? new[] { LevelSystemType } : new Type[0]);

        private readonly Dictionary<byte, int> _authoritativeLevels = new Dictionary<byte, int>();
        private DeferredPrefabUnlocker _unlocks;
        private EntityQuery _cityLevels;
        private EntityQuery _unlockCatalogue;
        private bool _ready;
        private bool _hasSnapshot;
        private World _world;

        private bool Ensure(EntityManager em)
        {
            if (LevelSystemType == null) return false;
            if (_ready) return true;
            _cityLevels = ParkLevelAccess.CityLevelQuery(em);
            _unlockCatalogue = ParkLevelAccess.UnlockCatalogueQuery(em);
            _unlocks = new DeferredPrefabUnlocker(em);
            _ready = true;
            return true;
        }

        public bool Capture(EntityManager em, NetworkWriter writer)
        {
            if (!Ensure(em) || _cityLevels.CalculateEntityCount() != 1) return false;
            ParkLevel[] levels = ParkLevelAccess.Read(em, _cityLevels.GetSingletonEntity());
            if (levels.Length > MaxEntries) return false;
            writer.WriteByte((byte)levels.Length);
            for (int i = 0; i < levels.Length; i++)
            {
                writer.WriteByte(levels[i].Type);
                writer.WriteInt(levels[i].Level);
                writer.WriteInt(unchecked((int)levels[i].TotalExperience));
            }
            return true;
        }

        public void Apply(EntityManager em, NetworkReader reader)
        {
            int count = reader.ReadByte();
            if (count > MaxEntries)
                throw new ProtocolException("Too many park types: " + count + ".");
            var levels = new ParkLevel[count];
            for (int i = 0; i < count; i++)
            {
                levels[i].Type = reader.ReadByte();
                levels[i].Level = reader.ReadInt();
                levels[i].TotalExperience = unchecked((uint)reader.ReadInt());
                if (levels[i].Type >= (byte)global::Game.Agents.LeisureType.Count)
                    throw new ProtocolException("Unknown park type " + levels[i].Type + ".");
                if (levels[i].Level < 0 || levels[i].Level > MaxLevel)
                    throw new ProtocolException("Implausible park level " + levels[i].Level + ".");
            }
            if (reader.Remaining != 0)
                throw new ProtocolException("Trailing bytes in park level state.");
            if (!Ensure(em) || _cityLevels.CalculateEntityCount() != 1) return;

            _world = em.World;
            int queued = ParkLevelAccess.Apply(em, _cityLevels.GetSingletonEntity(), _unlockCatalogue,
                levels, _unlocks, _hasSnapshot ? _authoritativeLevels : null);
            for (int i = 0; i < levels.Length; i++) _authoritativeLevels[levels[i].Type] = levels[i].Level;
            _hasSnapshot = true;
            if (queued > 0)
                SyncLog.Detail(LogTopic.City, "ParkLevels: queued " + queued + " park unlock(s).");

            MultiplayerService service = Mod.Service;
            if (service != null && service.GameplaySyncReady)
                _authority.Apply(em.World, service.Session);
        }

        public void Pump(EntityManager em)
        {
            _world = em.World;
            if (_unlocks != null) _unlocks.PruneCompleted();
            MultiplayerService service = Mod.Service;
            if (_hasSnapshot && service != null && service.GameplaySyncReady &&
                service.Session.Role == SessionRole.Client)
                _authority.Apply(em.World, service.Session);
            else
                _authority.Restore(em.World);
        }

        public void ResetPending()
        {
            _hasSnapshot = false;
            _authoritativeLevels.Clear();
            if (_unlocks != null) _unlocks.Reset();
            if (_world != null) _authority.Restore(_world);
        }
    }

    internal struct ParkLevel
    {
        public byte Type;
        public int Level;
        public uint TotalExperience;
    }

    /// <summary>The 1.7.0-only types, isolated so an older build never resolves them.</summary>
    internal static class ParkLevelAccess
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EntityQuery CityLevelQuery(EntityManager em) =>
            em.CreateEntityQuery(ComponentType.ReadWrite<LeisureTypeLevel>());

        // The level system's own catalogue query; the unlock entries need no IncludePrefab.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EntityQuery UnlockCatalogueQuery(EntityManager em) =>
            em.CreateEntityQuery(ComponentType.ReadOnly<LeisureTypeUnlockData>());

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ParkLevel[] Read(EntityManager em, Entity city)
        {
            DynamicBuffer<LeisureTypeLevel> buffer = em.GetBuffer<LeisureTypeLevel>(city, true);
            var result = new ParkLevel[buffer.Length];
            for (int i = 0; i < buffer.Length; i++)
            {
                result[i].Type = (byte)buffer[i].m_LeisureType;
                result[i].Level = buffer[i].m_AchievedLevel;
                result[i].TotalExperience = buffer[i].m_TotalExperience;
            }
            return result;
        }

        /// <summary>
        /// Writes the host's totals and levels, queues every unlock they reach, and, after the first
        /// snapshot, the popup the level system would have shown. Returns the unlocks queued.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int Apply(EntityManager em, Entity city, EntityQuery catalogue, ParkLevel[] levels,
            DeferredPrefabUnlocker unlocks, Dictionary<byte, int> previousLevels)
        {
            NativeArray<Entity> entries = catalogue.ToEntityArray(Allocator.Temp);
            NativeArray<LeisureTypeUnlockData> data =
                catalogue.ToComponentDataArray<LeisureTypeUnlockData>(Allocator.Temp);
            try
            {
                var totals = new Dictionary<byte, uint>();
                DynamicBuffer<LeisureTypeLevel> buffer = em.GetBuffer<LeisureTypeLevel>(city);
                for (int i = 0; i < levels.Length; i++)
                {
                    ParkLevel level = levels[i];
                    totals[level.Type] = level.TotalExperience;
                    int index = -1;
                    for (int j = 0; j < buffer.Length; j++)
                        if ((byte)buffer[j].m_LeisureType == level.Type) { index = j; break; }
                    int localLevel = index >= 0 ? buffer[index].m_AchievedLevel : 0;
                    if (previousLevels != null && previousLevels.TryGetValue(level.Type, out int previous))
                        for (int step = Math.Max(Math.Max(previous, localLevel), 1) + 1; step <= level.Level; step++)
                            QueueLevelUpPopup(em, level.Type, step, entries, data);

                    var value = new LeisureTypeLevel
                    {
                        m_LeisureType = (global::Game.Agents.LeisureType)level.Type,
                        m_AchievedLevel = level.Level,
                        m_TotalExperience = level.TotalExperience,
                    };
                    if (index >= 0) buffer[index] = value;
                    else buffer.Add(value);
                }

                int queued = 0;
                for (int i = 0; i < data.Length; i++)
                {
                    totals.TryGetValue((byte)data[i].m_LeisureType, out uint total);
                    if (total >= (long)data[i].m_ExpRequired && unlocks.TryQueue(entries[i])) queued++;
                }
                return queued;
            }
            finally
            {
                data.Dispose();
                entries.Dispose();
            }
        }

        private static void QueueLevelUpPopup(EntityManager em, byte type, int level,
            NativeArray<Entity> entries, NativeArray<LeisureTypeUnlockData> data)
        {
            Entity unlock = Entity.Null;
            for (int i = 0; i < data.Length; i++)
                if ((byte)data[i].m_LeisureType == type && data[i].m_Level == level) { unlock = entries[i]; break; }
            EntityCommandBuffer ecb = em.World.GetOrCreateSystemManaged<EndFrameBarrier>().CreateCommandBuffer();
            Entity popup = ecb.CreateEntity();
            ecb.AddComponent(popup, default(global::Game.Common.Event));
            ecb.AddComponent(popup, new LeisureTypeLevelUpEvent(unlock, level));
        }
    }
}
