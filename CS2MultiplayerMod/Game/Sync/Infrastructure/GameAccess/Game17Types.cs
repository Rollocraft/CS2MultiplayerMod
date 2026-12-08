using System.Collections.Generic;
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

        private static readonly bool HasPlaceableZoned =
            GameAssembly.GetType("Game.Prefabs.PlaceableZonedBuildingData") != null;

        /// <summary>
        /// Zoning grows this building and no player can place it. 1.7.0 park shops are zoned and placeable
        /// without being signature buildings.
        /// </summary>
        internal static bool IsZoneGrown(EntityManager em, Entity prefab) =>
            prefab != Entity.Null && em.Exists(prefab) &&
            em.HasComponent<global::Game.Prefabs.SpawnableBuildingData>(prefab) &&
            !em.HasComponent<global::Game.Prefabs.SignatureBuildingData>(prefab) &&
            !(HasPlaceableZoned && IsPlaceableZoned(em, prefab));

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool IsPlaceableZoned(EntityManager em, Entity prefab) =>
            em.HasComponent<global::Game.Prefabs.PlaceableZonedBuildingData>(prefab);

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

        /// <summary>Buildings that can be restricted to districts; 1.7.0 adds park-district assignment.</summary>
        internal static ComponentType[] ServiceDistrictBuffers() => HasOverlayDistricts
            ? ServiceDistrictBuffersWithOverlay()
            : new[] { ComponentType.ReadOnly<ServiceDistrict>() };

        /// <summary>Every district a service building is restricted to: regular, then park districts.</summary>
        internal static void ReadServiceDistricts(EntityManager em, Entity building, List<Entity> into)
        {
            into.Clear();
            if (em.HasBuffer<ServiceDistrict>(building))
            {
                DynamicBuffer<ServiceDistrict> buffer = em.GetBuffer<ServiceDistrict>(building, true);
                for (int i = 0; i < buffer.Length; i++) into.Add(buffer[i].m_District);
            }
            if (HasOverlayDistricts) ReadOverlayServiceDistricts(em, building, into);
        }

        /// <summary>Replaces both assignment buffers; each district lands in the buffer of its kind.</summary>
        internal static void WriteServiceDistricts(EntityManager em, Entity building, List<Entity> districts)
        {
            if (em.HasBuffer<ServiceDistrict>(building))
            {
                DynamicBuffer<ServiceDistrict> buffer = em.GetBuffer<ServiceDistrict>(building);
                buffer.Clear();
                for (int i = 0; i < districts.Count; i++)
                    if (em.HasComponent<District>(districts[i])) buffer.Add(new ServiceDistrict(districts[i]));
            }
            if (HasOverlayDistricts) WriteOverlayServiceDistricts(em, building, districts);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ComponentType[] ServiceDistrictBuffersWithOverlay() => new[]
        {
            ComponentType.ReadOnly<ServiceDistrict>(), ComponentType.ReadOnly<ServiceOverlayDistrict>(),
        };

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadOverlayServiceDistricts(EntityManager em, Entity building, List<Entity> into)
        {
            if (!em.HasBuffer<ServiceOverlayDistrict>(building)) return;
            DynamicBuffer<ServiceOverlayDistrict> buffer = em.GetBuffer<ServiceOverlayDistrict>(building, true);
            for (int i = 0; i < buffer.Length; i++) into.Add(buffer[i].m_District);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteOverlayServiceDistricts(EntityManager em, Entity building, List<Entity> districts)
        {
            if (!em.HasBuffer<ServiceOverlayDistrict>(building)) return;
            DynamicBuffer<ServiceOverlayDistrict> buffer = em.GetBuffer<ServiceOverlayDistrict>(building);
            buffer.Clear();
            for (int i = 0; i < districts.Count; i++)
                if (em.HasComponent<OverlayDistrict>(districts[i])) buffer.Add(new ServiceOverlayDistrict(districts[i]));
        }
    }
}
