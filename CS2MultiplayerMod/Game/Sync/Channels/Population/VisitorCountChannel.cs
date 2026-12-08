using Game.Agents;
using Game.Citizens;
using Game.Common;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using CS2MultiplayerMod.Core.Protocol;

using CS2MultiplayerMod.Game.Sync.Infrastructure;
namespace CS2MultiplayerMod.Game.Sync.Channels
{
    /// <summary>
    /// How many tourist and commuter families the host has. They are drawn per machine and share no identity,
    /// so only their number follows the host, not who they are.
    /// </summary>
    public sealed class VisitorCountChannel : IStateChannel, IPumpedStateChannel
    {
        public const byte Id = 26;
        public byte ChannelId => Id;

        /// <summary>Families sent home per snapshot (~1 Hz).</summary>
        private const int MaxLeavingPerSnapshot = 4;

        /// <summary>A surplus below this, or below a twentieth of the host's number, settles on its own.</summary>
        private const int SurplusTolerance = 5;

        private EntityQuery _tourists;
        private EntityQuery _commuters;
        private World _world;
        private bool _steering;

        private void Ensure(EntityManager em)
        {
            if (_world != null) return;
            _world = em.World;
            _tourists = Families<TouristHousehold>(em);
            _commuters = Families<CommuterHousehold>(em);
        }

        private static EntityQuery Families<T>(EntityManager em) => em.CreateEntityQuery(new EntityQueryDesc
        {
            All = SyncQuery.ReadOnly<Household, T>(),
            None = SyncQuery.ReadOnly<MovingAway, Deleted, Temp>(),
        });

        public bool Capture(EntityManager em, NetworkWriter writer)
        {
            if (Mod.Service == null || !Mod.Service.SimulationSyncEnabled) return false;
            Ensure(em);
            writer.WriteInt(_tourists.CalculateEntityCount());
            writer.WriteInt(_commuters.CalculateEntityCount());
            return true;
        }

        public void Apply(EntityManager em, NetworkReader reader)
        {
            int tourists = reader.ReadInt();
            int commuters = reader.ReadInt();
            if (tourists < 0 || commuters < 0) throw new ProtocolException("Negative visitor count.");
            if (Mod.Service == null || !Mod.Service.SimulationSyncEnabled) return;

            Ensure(em);
            _steering = true;
            Follow<TouristSpawnSystem>(em, _tourists, tourists);
            Follow<CommuterSpawnSystem>(em, _commuters, commuters);
        }

        /// <summary>No one new arrives while this city has as many as the host; a clear surplus goes home.</summary>
        private void Follow<TSpawner>(EntityManager em, EntityQuery families, int hostCount)
            where TSpawner : ComponentSystemBase
        {
            int surplus = families.CalculateEntityCount() - hostCount;
            SetEnabled<TSpawner>(surplus < 0);

            int leaving = math.min(MaxLeavingPerSnapshot,
                surplus - math.max(SurplusTolerance, hostCount / 20));
            if (leaving <= 0) return;
            using NativeArray<Entity> present = families.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < leaving; i++)
                em.AddComponentData(present[i], new MovingAway { m_Reason = MoveAwayReason.NoSuitableProperty });
        }

        private void SetEnabled<TSpawner>(bool enabled) where TSpawner : ComponentSystemBase
        {
            TSpawner spawner = _world.GetExistingSystemManaged<TSpawner>();
            if (spawner != null) spawner.Enabled = enabled;
        }

        public void Pump(EntityManager em) { }

        /// <summary>After the session this machine draws its own visitors again.</summary>
        public void ResetPending()
        {
            if (!_steering) return;
            _steering = false;
            SetEnabled<TouristSpawnSystem>(true);
            SetEnabled<CommuterSpawnSystem>(true);
        }
    }
}
