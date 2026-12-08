using Game.City;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using CS2MultiplayerMod.Core.Protocol;

using CS2MultiplayerMod.Game.Sync.Infrastructure;
namespace CS2MultiplayerMod.Game.Sync.Channels
{
    /// <summary>Tourism aggregates: simulation output, so the host's numbers are shown.</summary>
    public sealed class TourismStateChannel : IStateChannel, IPumpedStateChannel
    {
        public const byte Id = 9;
        public byte ChannelId => Id;

        /// <summary>The only writer of <see cref="Tourism"/>; it would replace the host's figures.</summary>
        private readonly LocalAuthorityHold _authority = new LocalAuthorityHold("Tourism", "tourism figures",
            "attractiveness and tourist figures", "tourism authority", typeof(TourismSystem));

        private EntityQuery _query;
        private World _world;

        private void Ensure(EntityManager em)
        {
            if (_world != null) return;
            _world = em.World;
            _query = em.CreateEntityQuery(ComponentType.ReadWrite<Tourism>());
        }

        public bool Capture(EntityManager em, NetworkWriter writer)
        {
            Ensure(em);
            if (_query.CalculateEntityCount() == 0) return false;
            Tourism tourism = em.GetComponentData<Tourism>(_query.GetSingletonEntity());
            writer.WriteInt(tourism.m_AverageTourists);
            writer.WriteInt(tourism.m_CurrentTourists);
            writer.WriteInt(tourism.m_Attractiveness);
            writer.WriteInt(tourism.m_Lodging.x);
            writer.WriteInt(tourism.m_Lodging.y);
            return true;
        }

        public void Apply(EntityManager em, NetworkReader reader)
        {
            Ensure(em);
            var tourism = new Tourism
            {
                m_AverageTourists = reader.ReadInt(),
                m_CurrentTourists = reader.ReadInt(),
                m_Attractiveness = reader.ReadInt(),
                m_Lodging = new int2(reader.ReadInt(), reader.ReadInt()),
            };
            if (_query.CalculateEntityCount() == 0) return;
            if (Mod.Service != null) _authority.Apply(_world, Mod.Service.Session);
            em.SetComponentData(_query.GetSingletonEntity(), tourism);
        }

        public void Pump(EntityManager em) { }

        public void ResetPending()
        {
            if (_world != null) _authority.Restore(_world);
        }
    }
}
