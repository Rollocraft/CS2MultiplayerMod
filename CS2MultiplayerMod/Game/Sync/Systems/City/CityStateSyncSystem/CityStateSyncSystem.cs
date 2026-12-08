using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Game;
using Unity.Entities;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Protocol;
using CS2MultiplayerMod.Core.Protocol.Messages;
using CS2MultiplayerMod.Core.Session;
using CS2MultiplayerMod.Game.Diagnostics;
using CS2MultiplayerMod.Game.Sync.Infrastructure;
using CS2MultiplayerMod.Game.Sync.Channels;
namespace CS2MultiplayerMod.Game.Sync.Systems
{
    /// <summary>
    /// Replicates city state through <see cref="IStateChannel"/> snapshots. Authoritative channels flow
    /// host to clients; editable ones accept client edits that the host arbitrates and rebroadcasts.
    /// </summary>
    public partial class CityStateSyncSystem : GameSystemBase
    {
        /// <summary>How often the host publishes a fresh snapshot of each channel.</summary>
        private const long SnapshotIntervalMs = 1000;

        /// <summary>How often a client compares its local editable state against the host's.</summary>
        private const long EditDetectIntervalMs = 250;

        /// <summary>How long a client trusts its own in-flight edit over incoming snapshots.</summary>
        private const long EditPendingTimeoutMs = 5000;
        private const int OrderedApplyPerFrame = 16;
        private const int OrderedDeferredCap = 256;

        private readonly Dictionary<byte, IStateChannel> _channels = new Dictionary<byte, IStateChannel>();
        private readonly List<IPumpedStateChannel> _pumped = new List<IPumpedStateChannel>();
        private readonly HashSet<byte> _editable = new HashSet<byte>();
        private readonly HashSet<byte> _ordered = new HashSet<byte>();
        // Newest queued snapshot per channel, rebuilt per drain.
        private readonly Dictionary<byte, StateSnapshotMessage> _newestSnapshot =
            new Dictionary<byte, StateSnapshotMessage>();
        private readonly List<byte> _newestOrder = new List<byte>();
        private readonly ConcurrentQueue<StateSnapshotMessage> _incoming = new ConcurrentQueue<StateSnapshotMessage>();
        private readonly ConcurrentQueue<StateEditMessage> _incomingEdits = new ConcurrentQueue<StateEditMessage>();
        private readonly ConcurrentQueue<StateSnapshotMessage> _orderedDeferred =
            new ConcurrentQueue<StateSnapshotMessage>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        // Per editable channel: what the host last sent, and our edit awaiting confirmation.
        private readonly Dictionary<byte, byte[]> _lastHostPayload = new Dictionary<byte, byte[]>();
        private readonly Dictionary<byte, PendingEdit> _pendingEdits = new Dictionary<byte, PendingEdit>();

        private Observer _observer;
        private TreeStateChannel _treeStateChannel;
        // Each channel keeps the 1 s cadence on its own phase: captured together, the paged channels
        // (occupancy, companies, rents, trees) stacked into one 30-40 ms host frame every second.
        private readonly Dictionary<byte, long> _channelDueMs = new Dictionary<byte, long>();
        private readonly List<byte> _captureOrder = new List<byte>();
        private int _broadcastSinceLog;
        private long _lastEditScanMs;
        private long _lastLogMs;
        private int _applied;
        private int _superseded;
        private bool _orderedInvalidated;
        private int _orderedPoisonRequested;

        private readonly HashSet<byte> _captureFaulted = new HashSet<byte>();
        // Each snapshot is a different page of buildings: coalescing to the newest would drop the rest.
        private readonly HashSet<byte> _paged = new HashSet<byte>();

        private struct PendingEdit
        {
            public byte[] Payload;
            public long SentMs;
        }

        protected override void OnCreate()
        {
            base.OnCreate();

            // Simulation-owned values: one source of truth, host → clients.
            Register(new MoneyStateChannel());
            // No population channel (id 2 retired): the HUD count is each peer's own simulation output.
            Register(new XpStateChannel());
            Register(new MilestoneStateChannel());
            // Park type Exp and levels (1.7.0) unlock attractions; the host's visitors decide them.
            Register(new ParkLevelStateChannel());
            Register(new DevTreePointsStateChannel());
            Register(new TourismStateChannel());
            // Apart from the figures above: those are compared byte for byte in a state repair.
            Register(new VisitorCountChannel());
            Register(new EmploymentStateChannel(
                World.GetOrCreateSystemManaged<EmploymentCorrectionSystem>()));
            Register(new StatisticsStateChannel());
            // Displayed tax amounts come from taxable-income statistics, apart from the editable rates.
            Register(new TaxIncomeStateChannel());
            // The terminal accounting view is host-owned; channel 8 stays the editable fee table.
            Register(new ServiceAccountingStateChannel(
                World.GetOrCreateSystemManaged<ServiceAccountingCorrectionSystem>()));
            Register(new WeatherStateChannel());
            Register(new GameClockStateChannel());
            _treeStateChannel = new TreeStateChannel();
            Register(_treeStateChannel);
            // On a client this holds the three demand writers and feeds the host's arrays to readers.
            Register(new ZoneDemandChannel());
            // Rolling rent pages, applied between RentAdjust and rent payment.
            Register(new PropertyRentStateChannel(
                World.GetOrCreateSystemManaged<PropertyRentSyncSystem>()));
            // Residential rosters, reconciled through the game's renter pipeline.
            Register(new ResidentialOccupancyChannel(
                World.GetOrCreateSystemManaged<ResidentialOccupancySyncSystem>()));
            // Workplace tenancy, figures and goods, corrected in the frame the game recomputes them.
            Register(new CompanyStatsStateChannel(
                World.GetOrCreateSystemManaged<CompanyStatsSyncSystem>()));

            // Player-editable settings: every player may change them; the host arbitrates.
            RegisterEditable(new TaxStateChannel());
            RegisterEditable(new CityPolicyStateChannel());
            RegisterEditable(new ServiceFeeStateChannel());
            RegisterEditable(new ServiceBudgetStateChannel());
            RegisterEditable(new SimulationSpeedStateChannel());
            RegisterEditable(new LoanStateChannel());
            RegisterEditable(new CityNameStateChannel());

            SyncLog.Detail(LogTopic.City, nameof(CityStateSyncSystem) + " ready with " +
                _channels.Count + " state channel(s), " + _editable.Count + " player-editable.");

            _repairObserver = SyncObserverBinding.Bind(() => new RepairObserver(this));
            _observer = SyncObserverBinding.Bind(
                () => new Observer(_incoming, _incomingEdits, RequestOrderedPoison,
                    channelId => _editable.Contains(channelId)),
                DrainQueues);
        }

        protected override void OnDestroy()
        {
            SyncObserverBinding.Unbind(_repairObserver);
            SyncObserverBinding.Unbind(_observer, DrainQueues);
            if (_treeStateChannel != null) _treeStateChannel.Dispose();
            base.OnDestroy();
        }

        /// <summary>Ensure a newly placed host tree is included in the next bounded snapshot.</summary>
        internal void PrioritizeTree(Entity entity)
        {
            if (_treeStateChannel != null) _treeStateChannel.Prioritize(entity);
        }

        private void Register(IStateChannel channel)
        {
            _channels[channel.ChannelId] = channel;
            if (channel is IPumpedStateChannel pumped) _pumped.Add(pumped);
            if (channel is IOrderedStateChannel) _ordered.Add(channel.ChannelId);
            if (channel is IPropertyStateChannel) _paged.Add(channel.ChannelId);
        }

        private void RegisterEditable(IStateChannel channel)
        {
            Register(channel);
            _editable.Add(channel.ChannelId);
        }

        protected override void OnUpdate()
        {
            using (Diagnostics.SyncProfiler.Measure("CityState"))
            {
                if (Interlocked.Exchange(ref _orderedPoisonRequested, 0) != 0)
                    PoisonOrderedStream("invalid or overflowed ordered-state ingress");
                MultiplayerService service = Mod.Service;
                if (service == null) return;

                MultiplayerSession session = service.Session;
                if (!service.GameplaySyncReady)
                {
                    ClearRepairQueues();
                    // Leaving a session invalidates everything we knew about the host's state.
                    if (_lastHostPayload.Count > 0) { _lastHostPayload.Clear(); _pendingEdits.Clear(); }
                    _captureOrder.Clear();
                    _channelDueMs.Clear();
                    _captureFaulted.Clear();
                    for (int i = 0; i < _pumped.Count; i++) _pumped[i].ResetPending();
                    SyncInbox.Clear(_incoming);
                    SyncInbox.Clear(_incomingEdits);
                    SyncInbox.Clear(_orderedDeferred);
                    _newestSnapshot.Clear();
                    _newestOrder.Clear();
                    _orderedInvalidated = false;
                    Interlocked.Exchange(ref _orderedPoisonRequested, 0);
                    return;
                }

                PumpRepairs(session);
                if (session.Role == SessionRole.Host)
                {
                    ApplyIncomingEdits();
                    CaptureAndBroadcast(session);
                }
                else
                {
                    DetectLocalEdits(session);
                    ApplyIncoming();
                    PumpChannels();
                }
            }
        }

        // ---- Host ------------------------------------------------------------

        /// <summary>
        /// Every channel once per interval, each at its own phase: the paged channels build a whole page
        /// per capture, and capturing all of them in one frame was a once-a-second hitch in a large city.
        /// </summary>
        private void CaptureAndBroadcast(MultiplayerSession session)
        {
            long now = _clock.ElapsedMilliseconds;
            if (_captureOrder.Count != _channels.Count) ScheduleChannelPhases(now);

            for (int i = 0; i < _captureOrder.Count; i++)
            {
                byte channelId = _captureOrder[i];
                long due = _channelDueMs[channelId];
                if (now < due) continue;
                // Keep the phase after a hitch so the channels do not stay bunched together.
                do due += SnapshotIntervalMs; while (due <= now);
                _channelDueMs[channelId] = due;

                var writer = new NetworkWriter(64);
                try
                {
                    if (!_channels[channelId].Capture(EntityManager, writer)) continue;
                }
                catch (System.Exception ex)
                {
                    // One channel's fault must not starve the channels after it.
                    if (_captureFaulted.Add(channelId))
                        SyncLog.Error(LogTopic.City, "CityState: channel " + channelId +
                            " could not be captured and is not being sent: " + ex);
                    continue;
                }
                session.SendState(channelId, writer.ToArray());
                _broadcastSinceLog++;
            }

            // Heartbeat every ~30 s so the log shows state replication is alive without spam.
            if (now - _lastLogMs >= 30000)
            {
                _lastLogMs = now;
                SyncLog.Detail(LogTopic.City, "CityState: broadcast " + _broadcastSinceLog +
                    " channel snapshot(s) to clients in the last 30s.");
                _broadcastSinceLog = 0;
            }
        }

        /// <summary>Spreads the channels' first captures evenly over one interval.</summary>
        private void ScheduleChannelPhases(long now)
        {
            _captureOrder.Clear();
            _channelDueMs.Clear();
            foreach (byte channelId in _channels.Keys) _captureOrder.Add(channelId);
            for (int i = 0; i < _captureOrder.Count; i++)
                _channelDueMs[_captureOrder[i]] = now + SnapshotIntervalMs * i / _captureOrder.Count;
        }

        /// <summary>The next capture of this channel runs on the coming frame.</summary>
        private void CaptureChannelNow(byte channelId)
        {
            long now = _clock.ElapsedMilliseconds;
            // An edit can arrive before the first scheduled host capture.
            if (_captureOrder.Count != _channels.Count) ScheduleChannelPhases(now);
            if (_channelDueMs.ContainsKey(channelId)) _channelDueMs[channelId] = now;
        }

        // ---- Client ------------------------------------------------------------

        /// <summary>
        /// A local edit is a capture that differs from the host's last payload and anything already sent.
        /// Runs before <see cref="ApplyIncoming"/> so a stale snapshot cannot overwrite it.
        /// </summary>
        private void DetectLocalEdits(MultiplayerSession session)
        {
            long now = _clock.ElapsedMilliseconds;
            if (now - _lastEditScanMs < EditDetectIntervalMs) return;
            _lastEditScanMs = now;

            foreach (byte channelId in _editable)
            {
                // Before the host's first snapshot we may still hold pre-join defaults.
                if (!_lastHostPayload.TryGetValue(channelId, out byte[] hostPayload)) continue;

                var writer = new NetworkWriter(64);
                if (!_channels[channelId].Capture(EntityManager, writer)) continue;
                byte[] local = writer.ToArray();

                if (BytesEqual(local, hostPayload)) { _pendingEdits.Remove(channelId); continue; }

                if (_pendingEdits.TryGetValue(channelId, out PendingEdit pending) &&
                    BytesEqual(local, pending.Payload) &&
                    now - pending.SentMs < EditPendingTimeoutMs)
                    continue; // already in flight

                _pendingEdits[channelId] = new PendingEdit { Payload = local, SentMs = now };
                session.SendStateEdit(channelId, local);
                SyncLog.Detail(LogTopic.City, "CityState: local edit on channel " + channelId +
                    " sent to host.");
            }
        }

        /// <summary>Bridges session callbacks (sim thread) into this system's queues.</summary>
        private sealed class Observer : SessionObserver
        {
            private const int EditIngressCap = 256;
            private readonly ConcurrentQueue<StateSnapshotMessage> _snapshots;
            private readonly ConcurrentQueue<StateEditMessage> _edits;
            private readonly System.Action _poisonOrdered;
            private readonly System.Func<byte, bool> _isEditable;

            public Observer(ConcurrentQueue<StateSnapshotMessage> snapshots,
                ConcurrentQueue<StateEditMessage> edits, System.Action poisonOrdered,
                System.Func<byte, bool> isEditable)
            {
                _snapshots = snapshots;
                _edits = edits;
                _poisonOrdered = poisonOrdered;
                _isEditable = isEditable;
            }

            public override void OnStateReceived(StateSnapshotMessage snapshot)
            {
                if (!SyncInbox.Push(_snapshots, snapshot)) _poisonOrdered();
            }
            public override void OnStateEditReceived(StateEditMessage edit)
            {
                // Non-editable channels (e.g. 19, host-only) are rejected before queuing.
                if (edit == null || !_isEditable(edit.ChannelId)) return;
                // Edits are absolute proposals: under a burst drop the excess; the next snapshot is authoritative.
                lock (_edits)
                {
                    if (_edits.Count >= EditIngressCap) return;
                    _edits.Enqueue(edit);
                }
            }
        }

        private void DrainQueues()
        {
            ClearRepairQueues();
            SyncInbox.Clear(_incoming);
            SyncInbox.Clear(_incomingEdits);
            _newestSnapshot.Clear();
            _newestOrder.Clear();
            SyncInbox.Clear(_orderedDeferred);
            _orderedInvalidated = false;
            Interlocked.Exchange(ref _orderedPoisonRequested, 0);
            _lastHostPayload.Clear();
            _pendingEdits.Clear();
            _captureFaulted.Clear();
            for (int i = 0; i < _pumped.Count; i++) _pumped[i].ResetPending();
        }

        private void RequestOrderedPoison() => Interlocked.Exchange(ref _orderedPoisonRequested, 1);

        private void PoisonOrderedStream(string reason)
        {
            if (_orderedInvalidated) return;
            _orderedInvalidated = true;
            SyncInbox.Clear(_orderedDeferred);
            // The ordered stream is revisioned: after a lost page nothing local can catch up.
            SyncInbox.RequestResync(CS2MultiplayerMod.Game.Diagnostics.ResyncReport
                .Create(reason, "city-state", CS2MultiplayerMod.Game.Diagnostics.ResyncEvidence.StreamLoss)
                .About("ordered city-state stream")
                .Tried("nothing - the ordered stream was invalidated and its deferred pages dropped"));
        }
    }
}
