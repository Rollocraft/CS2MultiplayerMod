using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Protocol.Messages;
using CS2MultiplayerMod.Core.Session;

namespace CS2MultiplayerMod.Game.Sync.Infrastructure
{
    /// <summary>
    /// Applies host commands that name a building, tree or road. One whose target is not here yet is kept in
    /// order and tried again until its deadline.
    /// </summary>
    internal sealed class TargetRetryInbox<T>
    {
        private struct Pending
        {
            public T Command;
            public long Deadline;
        }

        private readonly List<Pending> _retry = new List<Pending>();
        private readonly string _owner;
        private readonly LogTopic _topic;
        private readonly int _maxRetries;
        private readonly long _windowMs;
        private readonly Func<byte[], T> _decode;
        private readonly Func<T, bool> _apply;
        private readonly Action<T> _expired;

        /// <param name="apply">False only while the target is missing.</param>
        /// <param name="expired">Told about a command whose target never appeared.</param>
        public TargetRetryInbox(string owner, LogTopic topic, int maxRetries, long windowMs,
            Func<byte[], T> decode, Func<T, bool> apply, Action<T> expired)
        {
            _owner = owner;
            _topic = topic;
            _maxRetries = maxRetries;
            _windowMs = windowMs;
            _decode = decode;
            _apply = apply;
            _expired = expired;
        }

        public void Clear() => _retry.Clear();

        /// <summary>
        /// Applies what arrived when this client is <paramref name="acting"/>. While another player joins it only
        /// pauses, and the reports wait: a last one is never repeated. A replaced world drains them on install.
        /// </summary>
        public void Pump(ConcurrentQueue<SimulationCommandMessage> incoming, MultiplayerSession session,
            bool acting, int budget, long now)
        {
            if (acting)
            {
                Drain(incoming, budget, now);
                return;
            }
            if (session.Role == SessionRole.Client && session.Status == SessionStatus.Connected) return;
            SyncInbox.Clear(incoming);
            _retry.Clear();
        }

        public void Drain(ConcurrentQueue<SimulationCommandMessage> incoming, int budget, long now)
        {
            for (int i = 0; i < _retry.Count && budget > 0;)
            {
                budget--;
                Pending pending = _retry[i];
                bool done = _apply(pending.Command);
                if (!done && pending.Deadline >= now)
                {
                    i++;
                    continue;
                }
                if (!done) _expired(pending.Command);
                _retry.RemoveAt(i);
            }

            while (budget > 0 && incoming.TryDequeue(out SimulationCommandMessage message))
            {
                if (!CommandDecode.TryDecode(message, _decode, _topic, _owner, out T command)) continue;

                budget--;
                if (_apply(command)) continue;
                if (_retry.Count >= _maxRetries) _retry.RemoveAt(0);
                _retry.Add(new Pending { Command = command, Deadline = now + _windowMs });
            }
        }
    }
}
