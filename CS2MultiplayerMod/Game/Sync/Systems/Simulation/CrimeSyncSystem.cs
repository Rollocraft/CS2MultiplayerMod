using System.Collections.Generic;
using Game.Citizens;
using Game.Common;
using Game.Events;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Game.Triggers;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Session;
using CS2MultiplayerMod.Game.Diagnostics;
using CS2MultiplayerMod.Game.Sync.Commands;
using CS2MultiplayerMod.Game.Sync.Infrastructure;
namespace CS2MultiplayerMod.Game.Sync.Systems
{
    /// <summary>
    /// Host-authoritative crime. A client rolls no crimes of its own; it starts the host's on the same resident,
    /// and the trip, the robbery and the police then run natively. The police are local traffic, so a client can
    /// arrest earlier, later or never; whoever it does arrest stays in custody until the host's sentence or
    /// release. Tourists and commuters have no shared identity and are left out.
    /// </summary>
    public partial class CrimeSyncSystem : CommandSyncSystem, IRealizeStage
    {
        private const long HostScanIntervalMs = 250;
        private const long ClientScanIntervalMs = 1000;

        /// <summary>A criminal record lasts a lifetime, so a large city holds thousands; the host walks them in slices.</summary>
        private const int MaxExaminedPerScan = 512;
        private const int MaxReportsPerScan = 32;
        private const int MaxRealizePerFrame = 16;
        private const int MaxRetries = 256;

        /// <summary>A resident the host names may still be on the way in the roster.</summary>
        private const long RetryWindowMs = 30000;
        private const long RestateMs = 120000;

        /// <summary>An open case the host no longer restates is over, and this machine's own court decides.</summary>
        private const long CaseExpiryMs = 3 * RestateMs;

        /// <summary>
        /// Custody a client adds to the host's, about half a minute: long enough that the host's decision arrives
        /// before this machine's own clock would draw one.
        /// </summary>
        private const ushort CustodyMargin = 8;

        private const CriminalFlags Custody =
            CriminalFlags.Arrested | CriminalFlags.Sentenced | CriminalFlags.Prisoner;

        private struct Report
        {
            public ushort Flags;
            public long EventKey;
            public long SentMs;
            public int Pass;
        }

        private struct HostCase
        {
            public CrimeCommand Command;
            public long ReceivedMs;
        }

        private readonly LocalAuthorityHold _authority = new LocalAuthorityHold("CrimeSync", "crime",
            "who commits a crime", "crime authority", typeof(CrimeCheckSystem));

        // Host: what each criminal last reported.
        private readonly Dictionary<Entity, Report> _reported = new Dictionary<Entity, Report>();
        private readonly List<Entity> _reformed = new List<Entity>();
        private int _pass;
        private int _cursor;
        private long _lastScanMs;

        // Client: the newest report per resident.
        private readonly Dictionary<Entity, HostCase> _hostState = new Dictionary<Entity, HostCase>();
        private TargetRetryInbox<CrimeCommand> _retry;

        private PrefabIndex _prefabIndex;
        private ResidentialOccupancySyncSystem _occupancy;
        private TriggerSystem _triggers;
        private EntityQuery _criminals;

        protected override void OnCreate()
        {
            base.OnCreate();
            _prefabIndex = new PrefabIndex(World.GetOrCreateSystemManaged<PrefabSystem>(),
                GetEntityQuery(ComponentType.ReadOnly<PrefabData>()));
            _occupancy = World.GetOrCreateSystemManaged<ResidentialOccupancySyncSystem>();
            _triggers = World.GetOrCreateSystemManaged<TriggerSystem>();
            _criminals = GetEntityQuery(new EntityQueryDesc
            {
                All = SyncQuery.ReadOnly<Criminal, Citizen, HouseholdMember>(),
                None = SyncQuery.ReadOnly<Deleted, Temp>(),
            });
            _retry = new TargetRetryInbox<CrimeCommand>("CrimeSync", LogTopic.City, MaxRetries, RetryWindowMs,
                CrimeCommand.Decode, Realize,
                lost => SyncLog.Detail(LogTopic.City, "CrimeSync: resident 0x" + lost.CitizenId.ToString("X16") +
                    " is not known here; dropping the report."));
            ListenFor(new[] { CrimeCommand.Id }, CrimeCommand.MaxEncodedBytes, hostAuthored: true, restated: true);
        }

        protected override void OnDestroy()
        {
            _authority.Restore(World);
            base.OnDestroy();
        }

        protected override void OnUpdate()
        {
            using (Diagnostics.SyncProfiler.Measure("CrimeSync"))
            {
                MultiplayerService service = Mod.Service;
                if (service == null || !service.SimulationSyncReady)
                {
                    _authority.Restore(World);
                    _reported.Clear();
                    return;
                }

                _authority.Apply(World, service.Session);
                bool host = service.Session.Role == SessionRole.Host;
                if (service.NowMs - _lastScanMs < (host ? HostScanIntervalMs : ClientScanIntervalMs)) return;
                _lastScanMs = service.NowMs;
                if (host) Capture(service.Session, service.NowMs);
                else if (!_criminals.IsEmptyIgnoreFilter) SyncQuery.WithEntities(_criminals, HoldCustody);
            }
        }

        // ---- Host ---------------------------------------------------------------

        private void Capture(MultiplayerSession session, long now)
        {
            if (_reported.Count == 0 && _criminals.IsEmptyIgnoreFilter) return;

            int budget = MaxReportsPerScan;
            bool lapped;
            NativeArray<Entity> criminals = _criminals.ToEntityArray(Allocator.Temp);
            try
            {
                int end = math.min(criminals.Length, _cursor + MaxExaminedPerScan);
                for (int i = _cursor; i < end; i++)
                {
                    Entity citizen = criminals[i];
                    Entity household = EntityManager.GetComponentData<HouseholdMember>(citizen).m_Household;
                    if (EntityManager.HasComponent<TouristHousehold>(household) ||
                        EntityManager.HasComponent<CommuterHousehold>(household)) continue;

                    Criminal criminal = EntityManager.GetComponentData<Criminal>(citizen);
                    string crime = criminal.m_Event != Entity.Null && EntityManager.Exists(criminal.m_Event) &&
                                   EntityManager.HasComponent<PrefabRef>(criminal.m_Event)
                        ? _prefabIndex.NameOf(EntityManager.GetComponentData<PrefabRef>(criminal.m_Event).m_Prefab)
                        : null;
                    var flags = (ushort)((ushort)criminal.m_Flags & CrimeCommand.FlagsMask);
                    long key = string.IsNullOrEmpty(crime)
                        ? 0 : ((long)criminal.m_Event.Index << 32) | (uint)criminal.m_Event.Version;

                    bool known = _reported.TryGetValue(citizen, out Report report);
                    bool open = key != 0 || (criminal.m_Flags & Custody) != 0;
                    // An old record at rest came with the world the clients loaded.
                    if (!known && !open) report = new Report { Flags = flags };
                    else if (!known || report.Flags != flags || report.EventKey != key ||
                             (open && now - report.SentMs >= RestateMs))
                    {
                        if (budget > 0)
                        {
                            budget--;
                            Send(session, citizen, flags, criminal.m_JailTime, key, crime);
                            report = new Report { Flags = flags, EventKey = key, SentMs = now };
                        }
                        else if (!known) continue; // the next lap finds it again
                    }
                    report.Pass = _pass;
                    _reported[citizen] = report;
                }
                lapped = end >= criminals.Length;
                _cursor = lapped ? 0 : end;
            }
            finally
            {
                criminals.Dispose();
            }

            if (!lapped) return;
            // The query's order can shift within a lap, so a missed entry is checked before it counts as reformed.
            _reformed.Clear();
            foreach (KeyValuePair<Entity, Report> pair in _reported)
                if (pair.Value.Pass != _pass && !EntityManager.HasComponent<Criminal>(pair.Key))
                    _reformed.Add(pair.Key);
            _pass++;
            for (int i = 0; i < _reformed.Count; i++)
            {
                _reported.Remove(_reformed[i]);
                if (EntityManager.Exists(_reformed[i]) && !EntityManager.HasComponent<Deleted>(_reformed[i]))
                    Send(session, _reformed[i], 0, 0, 0, null);
            }
        }

        private static void Send(MultiplayerSession session, Entity citizen, ushort flags, ushort jailTime,
            long eventKey, string eventPrefab) =>
            session.SendCommand(0, CrimeCommand.Id, new CrimeCommand
            {
                CitizenId = ResidentialOccupancySyncSystem.PackNetworkCitizenId(citizen),
                Flags = flags,
                JailTime = jailTime,
                EventKey = eventKey,
                EventPrefab = eventPrefab,
            }.Encode());

        // ---- Client -------------------------------------------------------------

        /// <summary>ToolUpdate, so a crime created here is initialized later this frame.</summary>
        public void RealizePending()
        {
            MultiplayerService service = Mod.Service;
            if (service != null)
                _retry.Pump(_incoming, service.Session,
                    service.SimulationSyncReady && service.Session.Role == SessionRole.Client,
                    MaxRealizePerFrame, service.NowMs);
        }

        private bool Realize(CrimeCommand command)
        {
            if (!_occupancy.TryResolveNetworkCitizen(command.CitizenId, out Entity citizen)) return false;

            bool started = _hostState.TryGetValue(citizen, out HostCase last) &&
                           last.Command.EventKey == command.EventKey;
            _hostState[citizen] = new HostCase { Command = command, ReceivedMs = Mod.Service.NowMs };

            bool criminal = EntityManager.HasComponent<Criminal>(citizen);
            Criminal local = criminal ? EntityManager.GetComponentData<Criminal>(citizen) : default(Criminal);
            var host = (CriminalFlags)command.Flags;
            if ((local.m_Flags & Custody) != 0)
            {
                EntityManager.SetComponentData(citizen, Judge(local, host, command));
                return true;
            }
            // A crime under way here ends on its own.
            if (local.m_Event != Entity.Null) return true;

            if (command.EventKey != 0 && (host & Custody) == 0)
            {
                if (!started) StartCrime(citizen, command.EventPrefab);
                return true;
            }

            // Not caught here, or done: only the record is kept. The game drops an empty one.
            local.m_Flags = host & CriminalFlags.Robber;
            if (criminal) EntityManager.SetComponentData(citizen, local);
            else if (local.m_Flags != 0) EntityManager.AddComponentData(citizen, local);
            return true;
        }

        /// <summary>A resident in custody here, brought to what the host decided.</summary>
        private static Criminal Judge(Criminal local, CriminalFlags host, CrimeCommand command)
        {
            if ((host & Custody) != 0)
            {
                local.m_JailTime = (ushort)math.min(ushort.MaxValue, command.JailTime + CustodyMargin);
                // Only an arrested resident can still be sentenced; the ride to prison then follows natively.
                if ((host & (CriminalFlags.Sentenced | CriminalFlags.Prisoner)) != 0 &&
                    (local.m_Flags & CriminalFlags.Arrested) != 0)
                {
                    local.m_Flags |= CriminalFlags.Sentenced;
                    local.m_Event = Entity.Null;
                }
                return local;
            }

            // Still at large on the host: held until it decides.
            if (command.EventKey != 0)
            {
                local.m_JailTime = (ushort)math.max((int)local.m_JailTime, CustodyMargin);
                return local;
            }

            // Free on the host. Without its crime the last unit of custody ends in a release, not a sentence.
            local.m_JailTime = 1;
            local.m_Event = Entity.Null;
            return local;
        }

        /// <summary>
        /// Between reports: custody here must not run out before the host has decided, and an arrest made here
        /// after the host's decision takes that decision over.
        /// </summary>
        private void HoldCustody(NativeArray<Entity> criminals)
        {
            long now = Mod.Service.NowMs;
            for (int i = 0; i < criminals.Length; i++)
            {
                Criminal local = EntityManager.GetComponentData<Criminal>(criminals[i]);
                if ((local.m_Flags & Custody) == 0 ||
                    !_hostState.TryGetValue(criminals[i], out HostCase known) ||
                    now - known.ReceivedMs > CaseExpiryMs) continue;

                CrimeCommand command = known.Command;
                var host = (CriminalFlags)command.Flags;
                bool free = command.EventKey == 0 && (host & Custody) == 0;
                bool sentenced = (host & (CriminalFlags.Sentenced | CriminalFlags.Prisoner)) != 0;
                if (free ? local.m_JailTime > 1 || local.m_Event != Entity.Null
                    : sentenced && (local.m_Flags & Custody) == CriminalFlags.Arrested)
                    local = Judge(local, host, command);
                else if (!free && local.m_JailTime < CustodyMargin) local.m_JailTime = CustodyMargin;
                else continue;
                EntityManager.SetComponentData(criminals[i], local);
            }
        }

        /// <summary>The host's crime on the same resident, created the way the crime roll creates one.</summary>
        private void StartCrime(Entity citizen, string eventPrefab)
        {
            if (!_prefabIndex.TryResolve(eventPrefab, out Entity prefab) ||
                !EntityManager.HasComponent<EventData>(prefab) ||
                !EntityManager.HasComponent<global::Game.Prefabs.CrimeData>(prefab)) return;

            Entity crime = EntityManager.CreateEntity(EntityManager.GetComponentData<EventData>(prefab).m_Archetype);
            if (!EntityManager.HasComponent<global::Game.Events.Crime>(crime) || !EntityManager.HasComponent<PrefabRef>(crime) ||
                !EntityManager.HasBuffer<TargetElement>(crime))
            {
                EntityManager.DestroyEntity(crime);
                return;
            }
            EntityManager.SetComponentData(crime, new PrefabRef(prefab));
            EntityManager.GetBuffer<TargetElement>(crime).Add(new TargetElement(citizen));
            _triggers.CreateActionBuffer().Enqueue(new TriggerAction(TriggerType.CitizenCommitedCrime, prefab,
                citizen, Entity.Null));
            SyncLog.Detail(LogTopic.City, "CrimeSync: started the host's '" + eventPrefab + "'.");
        }

        protected override void DrainQueue()
        {
            base.DrainQueue();
            _retry.Clear();
            _hostState.Clear();
            _reported.Clear();
        }
    }
}
