using System;
using System.Reflection;
using Colossal.UI.Binding;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Game.Diagnostics;
using Game;
using Game.Areas;
using Game.UI.InGame;
using Unity.Entities;

namespace CS2MultiplayerMod.Game.Sync.Systems
{
    /// <summary>
    /// Client-side UI correction boundary for park upkeep displays. Vanilla
    /// <see cref="DistrictUpkeepSection"/> and <see cref="LeisureDistrictEconomyUISystem"/> compute
    /// economy figures on demand from local land values and buildings instead of reading the
    /// synchronized <see cref="LeisureDistrictEconomy"/> component; this system aligns their cached
    /// state with Channel 26's host snapshot.
    /// </summary>
    public sealed partial class LeisureDistrictUiCorrectionSystem : GameSystemBase
    {
        private const BindingFlags NonPublicInstance = BindingFlags.Instance | BindingFlags.NonPublic;

        // Cached reflection members keep UI alignment zero-Harmony across Selected Info and Park Management panels.
        private static readonly FieldInfo UpkeepCachedEntityField =
            typeof(DistrictUpkeepSection).GetField("m_CachedEntity", NonPublicInstance);

        private static readonly FieldInfo UpkeepWagesField =
            typeof(DistrictUpkeepSection).GetField("<wages>k__BackingField", NonPublicInstance);

        private static readonly FieldInfo UpkeepMaintenanceField =
            typeof(DistrictUpkeepSection).GetField("<maintenance>k__BackingField", NonPublicInstance);

        private static readonly FieldInfo UpkeepDistrictField =
            typeof(DistrictUpkeepSection).GetField("<districtUpkeep>k__BackingField", NonPublicInstance);

        private static readonly MethodInfo InfoSectionSetVisibleMethod =
            typeof(InfoSectionBase).GetMethod("set_visible", NonPublicInstance);

        private static readonly FieldInfo SelectedParkEconomyField =
            typeof(LeisureDistrictEconomyUISystem).GetField("m_SelectedParkEconomy", NonPublicInstance);

        private static readonly FieldInfo ParkBalanceBindingField =
            typeof(LeisureDistrictEconomyUISystem).GetField("m_ParkBalanceDataBinding", NonPublicInstance);

        private LeisureDistrictCorrectionSystem _correction;
        private SelectedInfoUISystem _selectedInfo;
        private DistrictUpkeepSection _upkeepSection;
        private LeisureDistrictEconomyUISystem _parkEconomyUi;
        private bool _warnedMissingUpkeepMembers;
        private bool _warnedMissingBalanceMembers;

        protected override void OnCreate()
        {
            base.OnCreate();
            _correction = World.GetExistingSystemManaged<LeisureDistrictCorrectionSystem>();
            _selectedInfo = World.GetExistingSystemManaged<SelectedInfoUISystem>();
            _upkeepSection = World.GetExistingSystemManaged<DistrictUpkeepSection>();
            _parkEconomyUi = World.GetExistingSystemManaged<LeisureDistrictEconomyUISystem>();
        }

        protected override void OnUpdate()
        {
            if (_correction == null)
                _correction = World.GetExistingSystemManaged<LeisureDistrictCorrectionSystem>();
            if (_correction == null || !_correction.HasActiveSnapshot) return;

            if (_selectedInfo == null)
                _selectedInfo = World.GetExistingSystemManaged<SelectedInfoUISystem>();
            if (_selectedInfo == null) return;

            if (_upkeepSection == null)
                _upkeepSection = World.GetExistingSystemManaged<DistrictUpkeepSection>();
            if (_parkEconomyUi == null)
                _parkEconomyUi = World.GetExistingSystemManaged<LeisureDistrictEconomyUISystem>();

            SyncDistrictUpkeepSection();
            SyncParkEconomyBalance();
        }

        /// <summary>Overwrites DistrictUpkeepSection's cached backing fields for the selected park and refreshes UI.</summary>
        private void SyncDistrictUpkeepSection()
        {
            if (_upkeepSection == null) return;
            if (!HasUpkeepReflectionMembers())
            {
                WarnMissingUpkeepMembersOnce();
                return;
            }

            Entity selected = _selectedInfo.selectedEntity;
            if (selected == Entity.Null || !EntityManager.Exists(selected) ||
                !EntityManager.HasComponent<LeisureDistrict>(selected) ||
                !EntityManager.HasComponent<LeisureDistrictEconomy>(selected))
                return;

            LeisureDistrictEconomy synced = EntityManager.GetComponentData<LeisureDistrictEconomy>(selected);
            bool wantVisible = synced.m_StaffExpense + synced.m_MaintenanceExpense + synced.m_LandValueUpkeep > 0;

            Entity cachedEntity = (Entity)UpkeepCachedEntityField.GetValue(_upkeepSection);
            int wages = (int)UpkeepWagesField.GetValue(_upkeepSection);
            int maintenance = (int)UpkeepMaintenanceField.GetValue(_upkeepSection);
            int districtUpkeep = (int)UpkeepDistrictField.GetValue(_upkeepSection);

            // Skip if UI already reflects the synced values so we don't trigger redundant panel rebuilds every frame.
            if (cachedEntity == selected &&
                wages == synced.m_StaffExpense &&
                maintenance == synced.m_MaintenanceExpense &&
                districtUpkeep == synced.m_LandValueUpkeep &&
                _upkeepSection.visible == wantVisible)
                return;

            UpkeepCachedEntityField.SetValue(_upkeepSection, selected);
            UpkeepWagesField.SetValue(_upkeepSection, synced.m_StaffExpense);
            UpkeepMaintenanceField.SetValue(_upkeepSection, synced.m_MaintenanceExpense);
            UpkeepDistrictField.SetValue(_upkeepSection, synced.m_LandValueUpkeep);
            InfoSectionSetVisibleMethod.Invoke(_upkeepSection, new object[] { wantVisible });
            _selectedInfo.RequestUpdate();
        }

        /// <summary>Updates Park Management Balance tab's m_SelectedParkEconomy and pushes the Cohtml binding.</summary>
        private void SyncParkEconomyBalance()
        {
            if (_parkEconomyUi == null) return;
            if (!HasBalanceReflectionMembers())
            {
                WarnMissingBalanceMembersOnce();
                return;
            }

            Entity selectedPark = _selectedInfo.selectedPark;
            if (selectedPark == Entity.Null || !EntityManager.Exists(selectedPark) ||
                !EntityManager.HasComponent<LeisureDistrict>(selectedPark) ||
                !EntityManager.HasComponent<LeisureDistrictEconomy>(selectedPark))
                return;

            LeisureDistrictEconomy synced = EntityManager.GetComponentData<LeisureDistrictEconomy>(selectedPark);
            LeisureDistrictEconomy current =
                (LeisureDistrictEconomy)SelectedParkEconomyField.GetValue(_parkEconomyUi);
            if (LeisureDistrictCorrectionSystem.EconomyEquals(current, synced)) return;

            SelectedParkEconomyField.SetValue(_parkEconomyUi, synced);
            var binding = ParkBalanceBindingField.GetValue(_parkEconomyUi) as RawValueBinding;
            if (binding != null) binding.Update();
        }

        private static bool HasUpkeepReflectionMembers() =>
            UpkeepCachedEntityField != null &&
            UpkeepWagesField != null &&
            UpkeepMaintenanceField != null &&
            UpkeepDistrictField != null &&
            InfoSectionSetVisibleMethod != null;

        private static bool HasBalanceReflectionMembers() =>
            SelectedParkEconomyField != null &&
            ParkBalanceBindingField != null;

        private void WarnMissingUpkeepMembersOnce()
        {
            if (_warnedMissingUpkeepMembers) return;
            _warnedMissingUpkeepMembers = true;
            SyncLog.Warn(LogTopic.City,
                "LeisureDistrictUi: DistrictUpkeepSection layout changed; upkeep panel sync skipped (logged once).");
        }

        private void WarnMissingBalanceMembersOnce()
        {
            if (_warnedMissingBalanceMembers) return;
            _warnedMissingBalanceMembers = true;
            SyncLog.Warn(LogTopic.City,
                "LeisureDistrictUi: LeisureDistrictEconomyUISystem layout changed; balance sync skipped (logged once).");
        }
    }
}
