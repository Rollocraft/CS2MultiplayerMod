using System.Runtime.CompilerServices;
using Game.Areas;
using Game.Rendering;
using Game.Tools;
using Unity.Entities;

namespace CS2MultiplayerMod.Game.Sync.Infrastructure
{
    /// <summary>
    /// Components introduced by game 1.7.0. Pre-1.7 players still run the mod, and the JIT resolves every
    /// type a method names, so these are probed by name and only touched from NoInlining methods that run
    /// when the type exists.
    /// </summary>
    internal static class Game17Types
    {
        private static readonly System.Reflection.Assembly GameAssembly = typeof(Area).Assembly;

        private static readonly bool HasOverlayDistricts =
            GameAssembly.GetType("Game.Areas.OverlayDistrict") != null;

        /// <summary>Regular districts plus 1.7.0 park districts, which carry no <see cref="District"/>.</summary>
        internal static ComponentType[] DistrictKinds() => HasOverlayDistricts
            ? DistrictKindsWithOverlay()
            : new[] { ComponentType.ReadOnly<District>() };

        internal static bool IsDistrict(EntityManager em, Entity entity) =>
            em.HasComponent<District>(entity) || (HasOverlayDistricts && IsOverlayDistrict(em, entity));

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ComponentType[] DistrictKindsWithOverlay() => new[]
        {
            ComponentType.ReadOnly<District>(), ComponentType.ReadOnly<OverlayDistrict>(),
        };

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool IsOverlayDistrict(EntityManager em, Entity entity) =>
            em.HasComponent<OverlayDistrict>(entity);

        private static readonly bool HasNetPlacementColor =
            GameAssembly.GetType("Game.Tools.ColorVariationDefinition") != null;

        /// <summary>A net definition's custom placement color as 3 RGBA channels, or null for the prefab default.</summary>
        internal static float[] ReadNetPlacementColor(EntityManager em, Entity definition) =>
            HasNetPlacementColor ? ReadColorDefinition(em, definition) : null;

        internal static void WriteNetPlacementColor(EntityManager em, Entity definition, float[] color)
        {
            if (HasNetPlacementColor && color != null) WriteColorDefinition(em, definition, color);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static float[] ReadColorDefinition(EntityManager em, Entity definition) =>
            em.HasComponent<ColorVariationDefinition>(definition)
                ? ToFloats(em.GetComponentData<ColorVariationDefinition>(definition).m_ColorSet)
                : null;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteColorDefinition(EntityManager em, Entity definition, float[] color)
        {
            UnityEngine.Color Channel(int i) =>
                new UnityEngine.Color(color[i * 4], color[i * 4 + 1], color[i * 4 + 2], color[i * 4 + 3]);
            em.AddComponentData(definition, new ColorVariationDefinition
            {
                m_ColorSet = new ColorSet(Channel(0), Channel(1), Channel(2)),
            });
        }

        private static float[] ToFloats(ColorSet set)
        {
            var color = new float[12];
            for (int channel = 0; channel < 3; channel++)
            {
                UnityEngine.Color c = set[channel];
                color[channel * 4] = c.r;
                color[channel * 4 + 1] = c.g;
                color[channel * 4 + 2] = c.b;
                color[channel * 4 + 3] = c.a;
            }
            return color;
        }

        private static readonly bool HasSurfaceLayers =
            GameAssembly.GetType("Game.Areas.SurfaceLayerData") != null;

        /// <summary>A surface's below/above-lots layer, or 0 when this build has none.</summary>
        internal static byte ReadSurfaceLayer(EntityManager em, Entity area) =>
            HasSurfaceLayers ? ReadLayer(em, area) : (byte)0;

        internal static void WriteSurfaceLayer(EntityManager em, Entity definition, byte layer)
        {
            if (HasSurfaceLayers && layer != 0) WriteLayer(em, definition, layer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static byte ReadLayer(EntityManager em, Entity area) =>
            em.HasComponent<SurfaceLayerData>(area)
                ? (byte)em.GetComponentData<SurfaceLayerData>(area).m_Layer
                : (byte)0;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteLayer(EntityManager em, Entity definition, byte layer) =>
            em.AddComponentData(definition, new SurfaceLayerData((SurfaceLayer)layer));

        /// <summary>True when no color is asked for, or the edge already carries exactly this one.</summary>
        internal static bool EdgeHasColor(EntityManager em, Entity edge, float[] color) =>
            color == null || (HasNetPlacementColor && EdgeColorEquals(em, edge, color));

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool EdgeColorEquals(EntityManager em, Entity edge, float[] color)
        {
            if (!em.HasComponent<global::Game.Net.NetCustomColorVariation>(edge)) return false;
            float[] current = ToFloats(em.GetComponentData<global::Game.Net.NetCustomColorVariation>(edge).m_ColorSet);
            for (int i = 0; i < current.Length; i++)
                if (current[i] != color[i]) return false;
            return true;
        }
    }
}
