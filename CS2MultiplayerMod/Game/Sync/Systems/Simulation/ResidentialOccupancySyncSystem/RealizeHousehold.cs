using CS2MultiplayerMod.Game.Sync.Infrastructure;
using CS2MultiplayerMod.Game.Sync.Commands;
using Game.Agents;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Prefabs;
using Unity.Entities;

namespace CS2MultiplayerMod.Game.Sync.Systems
{
    public partial class ResidentialOccupancySyncSystem
    {
        private bool IsHouseholdAtProperty(Entity household, Entity property)
        {
            if (HomeOf(household) != property) return false;
            var renters = new BufferEdit<Renter>(EntityManager, property);
            bool found = false;
            for (int i = renters.Length - 1; i >= 0; i--)
            {
                if (renters[i].m_Renter != household) continue;
                if (!found) found = true;
                else renters.RemoveAt(i);
            }
            if (!found)
            {
                renters.Add(new Renter { m_Renter = household });
                MarkRentersUpdated(property);
            }
            return true;
        }

        private void CancelUnauthorizedDeparture(Entity household)
        {
            _authorizedMoveAways.Remove(household);
            if (EntityManager.HasComponent<MovingAway>(household))
                EntityManager.RemoveComponent<MovingAway>(household);
            if (EntityManager.HasComponent<PropertySeeker>(household))
                EntityManager.SetComponentEnabled<PropertySeeker>(household, false);
        }

        private void RemoveRenterReference(Entity property, Entity household)
        {
            if (!EntityManager.HasBuffer<Renter>(property)) return;
            var renters = new BufferEdit<Renter>(EntityManager, property);
            bool changed = false;
            for (int i = renters.Length - 1; i >= 0; i--)
            {
                if (renters[i].m_Renter != household) continue;
                renters.RemoveAt(i);
                changed = true;
            }
            if (changed) MarkRentersUpdated(property);
        }

        private void ReleaseUnhousedHousehold(ulong householdId, Entity household, Entity property)
        {
            _authorizedMoveAways.Remove(household);
            RemoveRenterReference(property, household);
            EntityManager.RemoveComponent<PropertyRenter>(household);
            if (EntityManager.HasComponent<HomelessHousehold>(household))
                EntityManager.SetComponentData(household, default(HomelessHousehold));
            if (EntityManager.HasComponent<PropertySeeker>(household))
                EntityManager.SetComponentEnabled<PropertySeeker>(household, false);
            _pendingMoveIns.Remove(householdId);
            _stagedTransfers.Remove(householdId);
            _stagedTransferCooldownUntil.Remove(householdId);
            _settling.Remove(household);
            _unreachableSince.Remove(household);
        }

        private void MarkRentersUpdated(Entity property)
        {
            // The notification is an event entity, not a tag; clean up the old malformed marker too.
            if (EntityManager.HasComponent<RentersUpdated>(property) &&
                !EntityManager.HasComponent<global::Game.Common.Event>(property))
                EntityManager.RemoveComponent<RentersUpdated>(property);

            Entity update = EntityManager.CreateEntity();
            EntityManager.AddComponent<global::Game.Common.Event>(update);
            EntityManager.AddComponentData(update, new RentersUpdated(property));
        }

        /// <summary>Families a building takes; a shelter holds one per four lot cells, as the game counts.</summary>
        private int HouseholdCapacity(Entity property)
        {
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(property).m_Prefab;
            if (EntityManager.HasComponent<BuildingPropertyData>(prefab))
                return EntityManager.GetComponentData<BuildingPropertyData>(prefab)
                    .CountProperties(global::Game.Zones.AreaType.Residential);
            if (!EntityManager.HasComponent<BuildingData>(prefab)) return 0;
            Unity.Mathematics.int2 lot = EntityManager.GetComponentData<BuildingData>(prefab).m_LotSize;
            return lot.x * lot.y / 4;
        }

        private int FreeResidentialSlots(Entity property)
        {
            int capacity = HouseholdCapacity(property);
            DynamicBuffer<Renter> renters = EntityManager.GetBuffer<Renter>(property, true);
            for (int i = 0; i < renters.Length; i++)
            {
                Entity renter = renters[i].m_Renter;
                if (renter == Entity.Null || !EntityManager.Exists(renter) ||
                    !EntityManager.HasComponent<Household>(renter) ||
                    EntityManager.HasComponent<Deleted>(renter) || HomeOf(renter) != property)
                    continue;
                capacity--;
            }
            return capacity;
        }

        private bool CanStageTransferTo(Entity destination)
        {
            if (!CanEnqueueRentAction() || !IsLiveProperty(destination)) return false;
            if (!_cache.TryGetValue(destination, out CachedProperty cached) || cached.RemoveAfterApply ||
                cached.Households == null) return false;
            if (EntityManager.HasComponent<global::Game.Objects.UnderConstruction>(destination) &&
                cached.ConstructionSpeed == 0) return false;

            int capacity = HouseholdCapacity(destination);

            int desiredCount = 0;
            for (int i = 0; i < cached.Households.Length; i++)
            {
                OccupancyHousehold wanted = cached.Households[i];
                if (!wanted.Departing && IsHouseholdDesiredHere(wanted.HouseholdId, destination))
                    desiredCount++;
            }

            int fixedOccupants = 0;
            DynamicBuffer<Renter> renters = EntityManager.GetBuffer<Renter>(destination, true);
            for (int i = 0; i < renters.Length; i++)
            {
                Entity renter = renters[i].m_Renter;
                if (renter == Entity.Null || !EntityManager.Exists(renter) ||
                    !EntityManager.HasComponent<Household>(renter) ||
                    EntityManager.HasComponent<Deleted>(renter) || HomeOf(renter) != destination)
                    continue;
                if (EntityManager.HasComponent<TouristHousehold>(renter) ||
                    EntityManager.HasComponent<CommuterHousehold>(renter))
                {
                    fixedOccupants++;
                    continue;
                }

                if (!TryGetBoundHouseholdId(renter, out ulong renterId))
                    continue; // an unbound bootstrap extra is retireable
                if (!TryGetDesiredPropertyIdentity(renterId, out PropertyIdentity desiredIdentity))
                {
                    if (HasActiveDesiredCitizenStillLinked(renter)) fixedOccupants++;
                    continue;
                }
                if (!TryGetPropertyIdentity(destination, out PropertyIdentity destinationIdentity))
                {
                    fixedOccupants++;
                    continue;
                }

                if (desiredIdentity.Equals(destinationIdentity))
                {
                    bool inRoster = false;
                    for (int h = 0; h < cached.Households.Length; h++)
                    {
                        if (cached.Households[h].Departing ||
                            cached.Households[h].HouseholdId != renterId) continue;
                        inRoster = true;
                        break;
                    }
                    if (!inRoster) fixedOccupants++;
                    continue;
                }

                if (!TryGetDesiredProperty(renterId, out Entity outgoingDestination)) fixedOccupants++;
            }
            return desiredCount + fixedOccupants <= capacity;
        }

        private bool HasResidentialRenter(Entity property)
        {
            if (!IsLiveProperty(property)) return false;
            DynamicBuffer<Renter> renters = EntityManager.GetBuffer<Renter>(property, true);
            for (int i = 0; i < renters.Length; i++)
            {
                Entity renter = renters[i].m_Renter;
                if (renter != Entity.Null && EntityManager.Exists(renter) &&
                    EntityManager.HasComponent<Household>(renter) &&
                    !EntityManager.HasComponent<TouristHousehold>(renter) &&
                    !EntityManager.HasComponent<CommuterHousehold>(renter) &&
                    !EntityManager.HasComponent<Deleted>(renter)) return true;
            }
            return false;
        }

        /// <summary>False while anything is still outstanding: a missing member, pet or settle window.</summary>
        private bool ApplyHousehold(Entity household, Entity property, OccupancyHousehold wanted)
        {
            if (ResolvePrefab<HouseholdData>(wanted.PrefabName, out Entity prefab) &&
                EntityManager.HasComponent<PrefabRef>(household) &&
                EntityManager.GetComponentData<PrefabRef>(household).m_Prefab != prefab)
                EntityManager.SetComponentData(household, new PrefabRef(prefab));

            Household data = EntityManager.GetComponentData<Household>(household);
            var flags = (HouseholdFlags)(wanted.Flags & HouseholdFlagMask);
            // Arrival at a rented home owns MovedIn on every peer; never import it early. Only families that had
            // moved in before ever reach a shelter.
            if ((data.m_Flags & HouseholdFlags.MovedIn) != 0 || IsShelter(property))
                flags |= HouseholdFlags.MovedIn;
            if (data.m_Flags != flags)
            {
                data.m_Flags = flags;
                EntityManager.SetComponentData(household, data);
            }
            ApplyHouseholdEconomy(household, property,
                DesiredHouseholdEconomy.From(wanted, default(PropertyIdentity), 0));

            ApplyNameIndices(household, wanted.NameIndices);
            bool complete = ApplyCitizens(household, property, wanted);
            complete &= ApplyPets(household, property, wanted);
            ApplyOwnedVehicles(household, property, wanted);
            return complete;
        }
    }
}
