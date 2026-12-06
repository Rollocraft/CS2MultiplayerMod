using CS2MultiplayerMod.Game.Sync.Commands;
using CS2MultiplayerMod.Game.Sync.Systems;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;

namespace CS2MultiplayerMod.Game.Sync.Infrastructure
{
    /// <summary>Shared component accessors for CS2 custom color sets.</summary>
    internal static class GameColorSet
    {
        /// <summary>Reads custom fence/net edge colors from a committed NetCustomColorVariation component.</summary>
        internal static bool TryReadEdge(EntityManager em, Entity edge, out VisualColorSet color)
        {
            color = default(VisualColorSet);
            if (!em.HasComponent<NetCustomColorVariation>(edge)) return false;
            color = VisualCustomizationSyncSystem.FromGameColor(
                em.GetComponentData<NetCustomColorVariation>(edge).m_ColorSet);
            return true;
        }

        /// <summary>Reads custom colors staged on a tool CreationDefinition's ColorVariationDefinition.</summary>
        internal static bool TryReadDefinition(EntityManager em, Entity definition, out VisualColorSet color)
        {
            color = default(VisualColorSet);
            if (!em.HasComponent<ColorVariationDefinition>(definition)) return false;
            color = VisualCustomizationSyncSystem.FromGameColor(
                em.GetComponentData<ColorVariationDefinition>(definition).m_ColorSet);
            return true;
        }

        /// <summary>Clears custom color when replacing with a net prefab that lacks NetCustomColorData.</summary>
        internal static bool ResolveForPrefab(EntityManager em, Entity prefab, bool hasColor,
            VisualColorSet color, out VisualColorSet resolved)
        {
            resolved = default(VisualColorSet);
            if (!hasColor || !em.HasComponent<NetCustomColorData>(prefab)) return false;
            resolved = color;
            return true;
        }

        /// <summary>Attaches ColorVariationDefinition to an outgoing placement/replacement definition entity.</summary>
        internal static void AttachToDefinition(EntityManager em, Entity definition, bool hasColor,
            VisualColorSet color)
        {
            if (!hasColor) return;
            em.AddComponentData(definition, new ColorVariationDefinition
            {
                m_ColorSet = VisualCustomizationSyncSystem.ToGameColor(color),
            });
        }
    }
}
