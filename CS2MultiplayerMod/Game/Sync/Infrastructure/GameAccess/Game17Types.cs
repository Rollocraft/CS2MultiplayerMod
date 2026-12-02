using System.Runtime.CompilerServices;
using Game.Areas;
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
    }
}
