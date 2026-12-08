using System.Reflection;
using Game;
using Game.Companies;
using Game.Simulation;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Game.Diagnostics;

namespace CS2MultiplayerMod.Game.Sync.Systems
{
    /// <summary>
    /// Puts the host's employment into the two native counters after each of their passes. The population
    /// panel, the statistics and the budget read it there; who works where stays as it is.
    /// </summary>
    public sealed partial class EmploymentCorrectionSystem : GameSystemBase
    {
        internal const int EducationLevels = 5;

        /// <summary>Snapshots (~1 Hz) between reports of the local count.</summary>
        private const int ReportEverySnapshots = 60;

        private static readonly FieldInfo HouseholdCounts = typeof(CountHouseholdDataSystem).GetField(
            "m_LastHouseholdCountData", BindingFlags.Instance | BindingFlags.NonPublic);

        private CountHouseholdDataSystem _households;
        private CountWorkplacesSystem _workplaces;
        private bool _installed;
        private int _workable;
        private int _workers;
        private Workplaces _jobs;
        private int _snapshots;

        // For the report only. The household counter runs every second update, so two matches in a row are
        // a local count that equals the host's, not our own value read back.
        private int _localWorkable;
        private int _localWorkers;
        private int _matches;

        /// <summary>Both counters' interval, so each registration runs in its counter's own tick.</summary>
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 16;

        protected override void OnCreate()
        {
            base.OnCreate();
            _households = World.GetOrCreateSystemManaged<CountHouseholdDataSystem>();
            _workplaces = World.GetOrCreateSystemManaged<CountWorkplacesSystem>();
            if (HouseholdCounts == null)
                SyncLog.Warn(LogTopic.City,
                    "Employment: this game build keeps its counter elsewhere; the rate stays locally counted.");
        }

        internal void Install(int population, int workable, int workers, Workplaces jobs)
        {
            _workable = workable;
            _workers = workers;
            _jobs = jobs;
            _installed = true;
            Write();

            if (++_snapshots % ReportEverySnapshots != 0) return;
            SyncLog.Detail(LogTopic.City, "Residents: " + _households.MovedInCitizenCount + " here, " +
                population + " on the host; employed " + _localWorkers + " of " + _localWorkable + " here, " +
                workers + " of " + workable + " on the host.");
        }

        internal void Clear()
        {
            _installed = false;
            _snapshots = 0;
        }

        protected override void OnUpdate()
        {
            if (!_installed) return;
            int workable = _households.WorkableCitizenCount;
            int workers = _households.CityWorkerCount;
            _matches = workable == _workable && workers == _workers ? _matches + 1 : 0;
            if (_matches != 1)
            {
                _localWorkable = workable;
                _localWorkers = workers;
            }
            Write();
        }

        private void Write()
        {
            _workplaces.m_LastTotalWorkplaces = _jobs;

            CountHouseholdDataSystem.HouseholdData counts = _households.GetHouseholdCountData();
            if (HouseholdCounts == null ||
                (counts.m_WorkableCitizenCount == _workable && counts.m_CityWorkerCount == _workers)) return;
            counts.m_WorkableCitizenCount = _workable;
            counts.m_CityWorkerCount = _workers;
            HouseholdCounts.SetValue(_households, counts);
        }
    }
}
