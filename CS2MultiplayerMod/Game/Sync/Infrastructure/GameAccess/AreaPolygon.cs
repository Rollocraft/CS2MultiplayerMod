using Game.Areas;
using Game.Common;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;

namespace CS2MultiplayerMod.Game.Sync.Infrastructure
{
    internal static class AreaPolygon
    {
        // Matches both classic Districts and Park Adventures OverlayDistrict zones (parks/zoos/amusements).
        internal static bool IsDistrict(EntityManager em, Entity entity) =>
            em.HasComponent<District>(entity) || em.HasComponent<OverlayDistrict>(entity);

        // Computes horizontal XZ polygon centroid used as a stable cross-machine anchor for districts/parks.
        internal static bool TryCentroidXZ(EntityManager em, Entity entity, out float3 centroid)
        {
            centroid = default(float3);
            if (!em.HasBuffer<Node>(entity)) return false;

            DynamicBuffer<Node> nodes = em.GetBuffer<Node>(entity, true);
            if (nodes.Length == 0) return false;

            float3 sum = float3.zero;
            for (int i = 0; i < nodes.Length; i++) sum += nodes[i].m_Position;
            centroid = sum / nodes.Length;
            centroid.y = 0f;
            return true;
        }

        // Reads CS2 1.7.0f1 surface paint layer (0..2) so layered surfaces match draw order across peers.
        internal static bool TryReadSurfaceLayer(EntityManager em, Entity entity, out byte layer)
        {
            layer = 0;
            if (!em.HasComponent<SurfaceLayerData>(entity)) return true;

            layer = (byte)em.GetComponentData<SurfaceLayerData>(entity).m_Layer;
            return layer <= (byte)SurfaceLayer.Above;
        }

        internal static byte ReadSurfaceLayer(EntityManager em, Entity entity) =>
            TryReadSurfaceLayer(em, entity, out byte layer) ? layer : (byte)0;

        // Only non-default layers (1..2) need an explicit SurfaceLayerData on the creation definition.
        internal static void AttachSurfaceLayer(EntityManager em, Entity definition, byte layer)
        {
            if (layer != 0)
                em.AddComponentData(definition, new SurfaceLayerData((SurfaceLayer)layer));
        }

        // Live polygons omit the closing vertex; creation definitions require it to set Complete.
        internal static void CloseDefinitionRing(DynamicBuffer<Node> nodes)
        {
            if (nodes.Length < 3 ||
                nodes[0].m_Position.Equals(nodes[nodes.Length - 1].m_Position)) return;
            nodes.Add(nodes[0]);
        }

        internal static bool Complete(EntityManager em, Entity entity)
        {
            Area area = em.GetComponentData<Area>(entity);
            if ((area.m_Flags & AreaFlags.Complete) != 0) return false;
            area.m_Flags |= AreaFlags.Complete;
            em.SetComponentData(entity, area);
            return true;
        }

        // Replicas saved without Complete lose their edit actions; only standalone districts qualify.
        internal static bool RepairDistrict(EntityManager em, Entity entity)
        {
            if (!em.Exists(entity) || !IsDistrict(em, entity) ||
                !em.HasComponent<Area>(entity) || !em.HasBuffer<Node>(entity) ||
                em.HasComponent<Temp>(entity) || em.HasComponent<Deleted>(entity) ||
                em.HasComponent<Created>(entity) || em.HasComponent<Hidden>(entity) ||
                em.HasComponent<Owner>(entity) || em.HasComponent<MapTile>(entity) ||
                em.GetBuffer<Node>(entity, true).Length < 3) return false;
            return Complete(em, entity);
        }
    }
}
