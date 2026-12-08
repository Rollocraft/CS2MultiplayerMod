using System.Collections.Generic;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Events;
using Game.Notifications;
using Game.Objects;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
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
    /// Host-authoritative collapse and disaster damage. Storms wander by a per-machine draw and each machine
    /// sends its own rescue, so a client's storms and floods damage no building (<see cref="GateLocalExposure"/>)
    /// and its ruins are searched at the host's pace (<see cref="PinClearing"/>). The collapse itself, the
    /// rescue vehicles and the removal of a cleared ruin still run natively.
    /// </summary>
    public partial class BuildingDamageSyncSystem : CommandSyncSystem, IRealizeStage
    {
        private const long ScanIntervalMs = 500;
        private const int MaxReportsPerScan = 128;
        private const int MaxRealizePerFrame = 32;
        private const int MaxRetries = 256;

        /// <summary>The building may still be under way, or a level behind.</summary>
        private const long RetryWindowMs = 10000;

        /// <summary>
        /// Covers a report whose building was missing for longer than that. Never for a cleared ruin: a client may
        /// be rebuilding it, and the report would bring the new building down.
        /// </summary>
        private const long RestateMs = 60000;

        /// <summary>Buildings do not move; this only absorbs float noise.</summary>
        private const float MatchRadius = 0.5f;

        private const float ReportStep = 0.02f;

        /// <summary>Just short of cleared: only the host's report finishes a search.</summary>
        private const float MaxLocalCleared = 0.99f;

        private struct Report
        {
            public BuildingDamageCommand Sent;
            public long SentMs;
            public int Pass;
        }

        // Host: what each affected building last reported.
        private readonly Dictionary<Entity, Report> _reported = new Dictionary<Entity, Report>();
        private readonly List<Entity> _stale = new List<Entity>();
        private long _lastScanMs;
        private long _restateBefore;
        private bool _interrupted;
        private readonly BuildingDamageCommand _current = new BuildingDamageCommand();
        private int _pass;

        // Client.
        private readonly Dictionary<Entity, float> _hostCleared = new Dictionary<Entity, float>();
        private readonly HashSet<Entity> _exposedOnHost = new HashSet<Entity>();
        private TargetRetryInbox<BuildingDamageCommand> _retry;

        private PrefabIndex _prefabIndex;
        private ObjectSearch _objectSearch;
        private FireSyncSystem _fireSync;
        private IconCommandSystem _icons;
        private EntityArchetype _journalArchetype;
        private EntityQuery _ruins;
        private EntityQuery _exposed;
        private EntityQuery _faceWeather;
        private EntityQuery _submerge;
        private EntityQuery _disasterSettings;

        protected override void OnCreate()
        {
            base.OnCreate();

            _prefabIndex = new PrefabIndex(World.GetOrCreateSystemManaged<PrefabSystem>(),
                GetEntityQuery(ComponentType.ReadOnly<PrefabData>()));
            _objectSearch = new ObjectSearch(World.GetOrCreateSystemManaged<global::Game.Objects.SearchSystem>());
            _fireSync = World.GetOrCreateSystemManaged<FireSyncSystem>();
            _icons = World.GetOrCreateSystemManaged<IconCommandSystem>();
            _journalArchetype = EntityManager.CreateArchetype(
                ComponentType.ReadWrite<global::Game.Common.Event>(), ComponentType.ReadWrite<AddEventJournalData>());

            _ruins = GetEntityQuery(new EntityQueryDesc
            {
                All = SyncQuery.ReadOnly<Destroyed, Building, PrefabRef, global::Game.Objects.Transform>(),
                None = SyncQuery.ReadOnly<Deleted, Temp>(),
            });
            _exposed = GetEntityQuery(new EntityQueryDesc
            {
                All = SyncQuery.ReadOnly<Building, PrefabRef, global::Game.Objects.Transform>(),
                Any = SyncQuery.ReadOnly<FacingWeather, Flooded>(),
                None = SyncQuery.ReadOnly<Destroyed, Deleted, Temp>(),
            });
            _faceWeather = GetEntityQuery(ComponentType.ReadWrite<FaceWeather>(),
                ComponentType.ReadOnly<global::Game.Common.Event>());
            _submerge = GetEntityQuery(ComponentType.ReadWrite<Submerge>(),
                ComponentType.ReadOnly<global::Game.Common.Event>());
            _disasterSettings = GetEntityQuery(ComponentType.ReadOnly<DisasterConfigurationData>());

            _retry = new TargetRetryInbox<BuildingDamageCommand>("BuildingDamage", LogTopic.City, MaxRetries,
                RetryWindowMs, BuildingDamageCommand.Decode, Realize,
                lost => SyncLog.Detail(LogTopic.City, "BuildingDamage: no '" + lost.TargetPrefab + "' at (" +
                    lost.X + ", " + lost.Z + ") here; dropping its damage."));
            ListenFor(new[] { BuildingDamageCommand.Id }, BuildingDamageCommand.MaxEncodedBytes,
                hostAuthored: true, restated: true);
        }

        /// <summary>
        /// Whether the host decides this building's fate. Without simulation sync each city grows its own zoned
        /// buildings, and those stay local.
        /// </summary>
        internal static bool HostDecides(EntityManager em, Entity building)
        {
            if (building == Entity.Null || !em.Exists(building) || !em.HasComponent<Building>(building) ||
                !em.HasComponent<PrefabRef>(building)) return false;
            return (Mod.Service != null && Mod.Service.SimulationSyncEnabled) ||
                   !Game17Types.IsZoneGrown(em, em.GetComponentData<PrefabRef>(building).m_Prefab);
        }

        private static bool IsActingClient(MultiplayerService service) =>
            service != null && service.GameplaySyncReady && service.Session.Role == SessionRole.Client;

        /// <summary>ModificationEnd: this frame's destructions and exposures are on their buildings.</summary>
        protected override void OnUpdate()
        {
            using (Diagnostics.SyncProfiler.Measure("BuildingDamage"))
            {
                MultiplayerService service = Mod.Service;
                if (service == null || service.Session.Role != SessionRole.Host)
                {
                    _reported.Clear();
                    if (IsActingClient(service) && !_exposed.IsEmptyIgnoreFilter)
                        SyncQuery.WithEntities(_exposed, EndLoadedExposure);
                    return;
                }
                // A player who joined in the meantime may hold an older save, so everything is stated again.
                if (service.GameplaySyncReady) Capture(service.Session, service.NowMs);
                else _interrupted = true;
            }
        }

        // ---- Host ---------------------------------------------------------------

        private void Capture(MultiplayerSession session, long now)
        {
            if (now - _lastScanMs < ScanIntervalMs) return;
            _lastScanMs = now;
            if (_interrupted) _restateBefore = now;
            _interrupted = false;
            if (_reported.Count == 0 && _ruins.IsEmptyIgnoreFilter && _exposed.IsEmptyIgnoreFilter) return;

            _pass++;
            int budget = MaxReportsPerScan;
            Observe(session, _ruins, now, ref budget);
            Observe(session, _exposed, now, ref budget);

            // The storm passed, the water fell, or the ruin was rebuilt or removed: one last state.
            _stale.Clear();
            foreach (KeyValuePair<Entity, Report> pair in _reported)
                if (pair.Value.Pass != _pass) _stale.Add(pair.Key);
            for (int i = 0; i < _stale.Count && budget > 0; i++, budget--)
            {
                BuildingDamageCommand last = _reported[_stale[i]].Sent;
                _reported.Remove(_stale[i]);
                if (EntityManager.Exists(_stale[i]) && !EntityManager.HasComponent<Deleted>(_stale[i]))
                    Read(_stale[i], last);
                else if ((last.Flags & BuildingDamageCommand.FlagDestroyed) != 0)
                    last.Flags = BuildingDamageCommand.FlagGone;
                else continue;
                Send(session, last);
            }
        }

        private void Observe(MultiplayerSession session, EntityQuery query, long now, ref int budget)
        {
            if (query.IsEmptyIgnoreFilter) return;
            NativeArray<Entity> buildings = query.ToEntityArray(Allocator.Temp);
            try
            {
                for (int i = 0; i < buildings.Length; i++)
                {
                    Entity building = buildings[i];
                    if (!HostDecides(EntityManager, building)) continue;

                    bool known = _reported.TryGetValue(building, out Report report);
                    if (!known)
                    {
                        // Over budget: a later scan finds it again.
                        report.Sent = budget > 0 ? Identify(building) : null;
                        if (report.Sent == null) continue;
                    }
                    if (budget > 0 && (Read(building, _current).DiffersFrom(report.Sent, ReportStep) ||
                                       report.SentMs < _restateBefore ||
                                       (report.Sent.Cleared < 1f && now - report.SentMs >= RestateMs)))
                    {
                        budget--;
                        Read(building, report.Sent);
                        Send(session, report.Sent);
                        report.SentMs = now;
                    }
                    report.Pass = _pass;
                    _reported[building] = report;
                }
            }
            finally
            {
                buildings.Dispose();
            }
        }

        /// <summary>A report about this building with nothing read into it yet, or null when it has no name.</summary>
        private BuildingDamageCommand Identify(Entity building)
        {
            string prefab = _prefabIndex.NameOf(EntityManager.GetComponentData<PrefabRef>(building).m_Prefab);
            if (string.IsNullOrEmpty(prefab)) return null;
            float3 position = EntityManager.GetComponentData<global::Game.Objects.Transform>(building).m_Position;
            return new BuildingDamageCommand
            {
                TargetPrefab = prefab,
                X = position.x,
                Y = position.y,
                Z = position.z,
            };
        }

        private BuildingDamageCommand Read(Entity building, BuildingDamageCommand into)
        {
            into.Flags = 0;
            into.Cleared = 0f;
            Entity cause = Entity.Null;
            if (EntityManager.HasComponent<Flooded>(building))
            {
                into.Flags |= BuildingDamageCommand.FlagFlooded;
                cause = EntityManager.GetComponentData<Flooded>(building).m_Event;
            }
            if (EntityManager.HasComponent<FacingWeather>(building))
            {
                into.Flags |= BuildingDamageCommand.FlagFacingWeather;
                cause = EntityManager.GetComponentData<FacingWeather>(building).m_Event;
            }
            if (EntityManager.HasComponent<Destroyed>(building))
            {
                Destroyed ruin = EntityManager.GetComponentData<Destroyed>(building);
                into.Flags |= BuildingDamageCommand.FlagDestroyed;
                // Negative while it collapses, which every machine plays out itself.
                into.Cleared = math.saturate(ruin.m_Cleared);
                cause = ruin.m_Event;
            }
            into.EventPrefab = cause != Entity.Null && EntityManager.Exists(cause) &&
                               EntityManager.HasComponent<PrefabRef>(cause)
                ? _prefabIndex.NameOf(EntityManager.GetComponentData<PrefabRef>(cause).m_Prefab) : null;

            float3 damage = EntityManager.HasComponent<Damaged>(building)
                ? math.saturate(EntityManager.GetComponentData<Damaged>(building).m_Damage) : float3.zero;
            into.DamageX = damage.x;
            into.DamageY = damage.y;
            into.DamageZ = damage.z;
            return into;
        }

        private static void Send(MultiplayerSession session, BuildingDamageCommand command) =>
            session.SendCommand(0, BuildingDamageCommand.Id, command.Encode());

        // ---- Client -------------------------------------------------------------

        /// <summary>ToolUpdate, so a destruction raised here is carried out later this frame.</summary>
        public void RealizePending()
        {
            MultiplayerService service = Mod.Service;
            if (service != null)
                _retry.Pump(_incoming, service.Session, IsActingClient(service), MaxRealizePerFrame, service.NowMs);
        }

        private bool Realize(BuildingDamageCommand command)
        {
            if (!_prefabIndex.TryResolve(command.TargetPrefab, out Entity prefab)) return true;
            var position = new float3(command.X, command.Y, command.Z);
            Entity building = _objectSearch.FindNearest(EntityManager, position, MatchRadius, p => p == prefab);
            // A zoned building can be a level behind the host's.
            if (building == Entity.Null && Game17Types.IsZoneGrown(EntityManager, prefab))
                building = _objectSearch.FindNearest(EntityManager, position, MatchRadius,
                    p => Game17Types.IsZoneGrown(EntityManager, p));
            bool gone = (command.Flags & BuildingDamageCommand.FlagGone) != 0;
            if (building == Entity.Null) return gone;
            if (!HostDecides(EntityManager, building)) return true;
            if (gone)
            {
                if (EntityManager.HasComponent<Destroyed>(building)) _hostCleared[building] = 1f;
                return true;
            }

            Entity cause = command.EventPrefab != null &&
                           _prefabIndex.TryResolve(command.EventPrefab, out Entity eventPrefab)
                ? _fireSync.FindLiveEvent(eventPrefab) : Entity.Null;
            var damage = new float3(command.DamageX, command.DamageY, command.DamageZ);
            SetDamage(building, damage);
            ShowExposure(building, command.Flags, cause);
            if ((command.Flags & BuildingDamageCommand.FlagDestroyed) == 0) return true;

            _hostCleared[building] = command.Cleared;
            if (_fireSync.DestroyAsHost(building, cause, damage))
                SyncLog.Detail(LogTopic.City, "BuildingDamage: '" + command.TargetPrefab +
                    "' collapsed, as on the host.");
            return true;
        }

        private void SetDamage(Entity building, float3 damage)
        {
            bool damaged = EntityManager.HasComponent<Damaged>(building);
            if (math.any(damage > 0f))
            {
                if (damaged)
                {
                    EntityManager.SetComponentData(building, new Damaged(damage));
                    return;
                }
                EntityManager.AddComponentData(building, new Damaged(damage));
            }
            else if (damaged) EntityManager.RemoveComponent<Damaged>(building);
            else return;
            EntityManager.AddComponent<BatchesUpdated>(building);
        }

        /// <summary>The warning sign of a building in a storm or flood, and its entry in the event journal.</summary>
        private void ShowExposure(Entity building, byte flags, Entity cause)
        {
            const byte exposure = BuildingDamageCommand.FlagFacingWeather | BuildingDamageCommand.FlagFlooded;
            bool exposed = (flags & exposure) != 0 && (flags & BuildingDamageCommand.FlagDestroyed) == 0;
            if (exposed ? !_exposedOnHost.Add(building) : !_exposedOnHost.Remove(building)) return;
            if (_disasterSettings.IsEmptyIgnoreFilter) return;

            DisasterConfigurationData settings = _disasterSettings.GetSingleton<DisasterConfigurationData>();
            IconCommandBuffer icons = _icons.CreateCommandBuffer();
            if (!exposed)
            {
                icons.Remove(building, settings.m_WeatherDamageNotificationPrefab);
                icons.Remove(building, settings.m_WaterDamageNotificationPrefab);
                return;
            }
            icons.Add(building, (flags & BuildingDamageCommand.FlagFacingWeather) != 0
                    ? settings.m_WeatherDamageNotificationPrefab : settings.m_WaterDamageNotificationPrefab,
                IconPriority.Problem, IconClusterLayer.Default, IconFlags.IgnoreTarget, cause);
            if (cause == Entity.Null) return;
            EntityManager.SetComponentData(EntityManager.CreateEntity(_journalArchetype),
                new AddEventJournalData(cause, EventDataTrackingType.Damages));
        }

        /// <summary>
        /// Before the weather and flood systems mark buildings: empties this machine's own exposures. They skip
        /// a target without a prefab.
        /// </summary>
        public void GateLocalExposure()
        {
            if (!IsActingClient(Mod.Service)) return;
            if (!_faceWeather.IsEmptyIgnoreFilter) SyncQuery.WithEntities(_faceWeather, EmptyFaceWeather);
            if (!_submerge.IsEmptyIgnoreFilter) SyncQuery.WithEntities(_submerge, EmptySubmerge);
        }

        private void EmptyFaceWeather(NativeArray<Entity> events)
        {
            for (int i = 0; i < events.Length; i++)
            {
                FaceWeather exposure = EntityManager.GetComponentData<FaceWeather>(events[i]);
                if (!HostDecides(EntityManager, exposure.m_Target)) continue;
                exposure.m_Target = Entity.Null;
                EntityManager.SetComponentData(events[i], exposure);
            }
        }

        private void EmptySubmerge(NativeArray<Entity> events)
        {
            for (int i = 0; i < events.Length; i++)
            {
                Submerge exposure = EntityManager.GetComponentData<Submerge>(events[i]);
                if (!HostDecides(EntityManager, exposure.m_Target)) continue;
                exposure.m_Target = Entity.Null;
                EntityManager.SetComponentData(events[i], exposure);
            }
        }

        /// <summary>A downloaded world can already hold exposed buildings; the host restates those it still has.</summary>
        private void EndLoadedExposure(NativeArray<Entity> buildings)
        {
            for (int i = 0; i < buildings.Length; i++)
            {
                if (!HostDecides(EntityManager, buildings[i])) continue;
                _exposedOnHost.Add(buildings[i]);
                EntityManager.RemoveComponent<FacingWeather>(buildings[i]);
                EntityManager.RemoveComponent<Flooded>(buildings[i]);
            }
        }

        /// <summary>
        /// Before CollapsedBuildingSystem, which removes or frees a ruin once it is cleared: this machine's
        /// rescue may search it, but only the host's report clears it.
        /// </summary>
        public void PinClearing()
        {
            if (!IsActingClient(Mod.Service)) return;

            _stale.Clear();
            foreach (KeyValuePair<Entity, float> pair in _hostCleared)
                if (!EntityManager.Exists(pair.Key) || !EntityManager.HasComponent<Destroyed>(pair.Key))
                    _stale.Add(pair.Key);
            for (int i = 0; i < _stale.Count; i++) _hostCleared.Remove(_stale[i]);

            if (!_ruins.IsEmptyIgnoreFilter) SyncQuery.WithEntities(_ruins, PinClearing);
        }

        private void PinClearing(NativeArray<Entity> ruins)
        {
            for (int i = 0; i < ruins.Length; i++)
            {
                Destroyed ruin = EntityManager.GetComponentData<Destroyed>(ruins[i]);
                if (ruin.m_Cleared < 0f || !HostDecides(EntityManager, ruins[i])) continue;
                float cleared = _hostCleared.TryGetValue(ruins[i], out float host)
                    ? host : math.min(ruin.m_Cleared, MaxLocalCleared);
                if (cleared == ruin.m_Cleared) continue;
                ruin.m_Cleared = cleared;
                EntityManager.SetComponentData(ruins[i], ruin);
            }
        }

        protected override void DrainQueue()
        {
            base.DrainQueue();
            _retry.Clear();
            _reported.Clear();
            _hostCleared.Clear();
            _exposedOnHost.Clear();
        }
    }

    /// <summary>Runs <see cref="BuildingDamageSyncSystem.PinClearing"/> on the collapse system's own clock.</summary>
    public partial class CollapseClearingBoundarySystem : GameSystemBase
    {
        private BuildingDamageSyncSystem _damageSync;

        protected override void OnCreate()
        {
            base.OnCreate();
            _damageSync = World.GetOrCreateSystemManaged<BuildingDamageSyncSystem>();
        }

        public override int GetUpdateInterval(SystemUpdatePhase phase) =>
            phase == SystemUpdatePhase.GameSimulation ? 64 : 1;

        protected override void OnUpdate() => _damageSync.PinClearing();
    }
}
