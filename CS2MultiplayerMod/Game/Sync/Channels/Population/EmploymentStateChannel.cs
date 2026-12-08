using Game.Companies;
using Game.Simulation;
using Unity.Entities;
using CS2MultiplayerMod.Core.Protocol;

using CS2MultiplayerMod.Game.Sync.Infrastructure;
using CS2MultiplayerMod.Game.Sync.Systems;
namespace CS2MultiplayerMod.Game.Sync.Channels
{
    /// <summary>
    /// The city's employment: residents able to work, residents with a job in the city, and jobs. Staff of
    /// service buildings and pupils are drawn per machine, so counting them locally never gives the host's rate.
    /// The population travels for the log only; it follows from the rosters of channel 21.
    /// </summary>
    public sealed class EmploymentStateChannel : IStateChannel, IPumpedStateChannel
    {
        public const byte Id = 27;
        public byte ChannelId => Id;

        private readonly EmploymentCorrectionSystem _correction;

        public EmploymentStateChannel(EmploymentCorrectionSystem correction)
        {
            _correction = correction;
        }

        public bool Capture(EntityManager em, NetworkWriter writer)
        {
            if (Mod.Service == null || !Mod.Service.SimulationSyncEnabled) return false;
            var households = em.World.GetExistingSystemManaged<CountHouseholdDataSystem>();
            var workplaces = em.World.GetExistingSystemManaged<CountWorkplacesSystem>();
            if (households == null || workplaces == null) return false;

            writer.WriteInt(households.MovedInCitizenCount);
            writer.WriteInt(households.WorkableCitizenCount);
            writer.WriteInt(households.CityWorkerCount);
            Workplaces jobs = workplaces.GetTotalWorkplaces();
            for (int level = 0; level < EmploymentCorrectionSystem.EducationLevels; level++)
                writer.WriteInt(jobs[level]);
            return true;
        }

        public void Apply(EntityManager em, NetworkReader reader)
        {
            int population = ReadCount(reader);
            int workable = ReadCount(reader);
            int workers = ReadCount(reader);
            var jobs = new Workplaces();
            for (int level = 0; level < EmploymentCorrectionSystem.EducationLevels; level++)
                jobs[level] = ReadCount(reader);
            if (Mod.Service == null || !Mod.Service.SimulationSyncEnabled) return;
            _correction.Install(population, workable, workers, jobs);
        }

        private static int ReadCount(NetworkReader reader)
        {
            int count = reader.ReadInt();
            if (count < 0) throw new ProtocolException("Negative employment count.");
            return count;
        }

        public void Pump(EntityManager em) { }

        public void ResetPending() => _correction.Clear();
    }
}
