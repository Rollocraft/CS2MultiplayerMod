using Game.Tools;
using Unity.Collections;
using Unity.Entities;

namespace CS2MultiplayerMod.Game.Sync.Systems
{
    /// <summary>
    /// Batches creating a new top-level object, including network prefabs that own their course graph
    /// through an object.
    /// </summary>
    internal static class NativeObjectGraph
    {
        /// <summary>
        /// The simulation's, not the tool's: a building that grows leaves its sub-net and sub-area definitions
        /// standing until the active tool next clears. No player tool sets Permanent.
        /// </summary>
        internal static bool IsSimulationDefinition(CreationDefinition definition) =>
            (definition.m_Flags & CreationFlags.Permanent) != 0;

        internal static bool HasNewTopLevelObjectRoot(EntityManager entityManager,
            NativeArray<Entity> definitions)
        {
            for (int i = 0; i < definitions.Length; i++)
            {
                Entity entity = definitions[i];
                if (!entityManager.Exists(entity) ||
                    !entityManager.HasComponent<CreationDefinition>(entity) ||
                    !entityManager.HasComponent<ObjectDefinition>(entity) ||
                    entityManager.HasComponent<OwnerDefinition>(entity)) continue;

                CreationDefinition definition =
                    entityManager.GetComponentData<CreationDefinition>(entity);
                if (definition.m_Prefab == Entity.Null ||
                    definition.m_Original != Entity.Null ||
                    definition.m_Owner != Entity.Null) continue;

                CreationFlags flags = definition.m_Flags;
                if ((flags & (CreationFlags.Delete | CreationFlags.Relocate |
                              CreationFlags.Recreate | CreationFlags.Permanent)) == 0)
                    return true;
            }
            return false;
        }
    }
}
