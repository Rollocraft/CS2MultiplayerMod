using CS2MultiplayerMod.Core.Protocol;
using CS2MultiplayerMod.Core.Sync;

namespace CS2MultiplayerMod.Game.Sync.Commands
{
    /// <summary>
    /// Host to clients: where one resident stands with the law. Which resident turns to crime, and what the
    /// court decides, are per-machine draws. Always absolute; all zero means an honest citizen again.
    /// </summary>
    public sealed class CrimeCommand : ISimulationCommand
    {
        public const ushort Id = 38;
        public const int MaxEncodedBytes = 256;

        /// <summary>Every bit of the game's criminal state.</summary>
        public const ushort FlagsMask = 0x7F;

        /// <summary>The host's opaque resident id, shared with the occupancy roster.</summary>
        public ulong CitizenId;

        public ushort Flags;

        /// <summary>Remaining custody, in the game's own units.</summary>
        public ushort JailTime;

        /// <summary>The host's identity for a crime under way, so it is started once; zero when there is none.</summary>
        public long EventKey;

        /// <summary>The crime, by prefab name; only with an <see cref="EventKey"/>.</summary>
        public string EventPrefab;

        public ushort CommandId => Id;

        public void Write(NetworkWriter writer)
        {
            writer.WriteLong(unchecked((long)CitizenId));
            writer.WriteShort(unchecked((short)Flags));
            writer.WriteShort(unchecked((short)JailTime));
            writer.WriteLong(EventKey);
            if (EventKey != 0) writer.WriteString(EventPrefab);
        }

        public void Read(NetworkReader reader)
        {
            CitizenId = unchecked((ulong)reader.ReadLong());
            if (CitizenId == 0) throw new ProtocolException("Crime report names no resident.");
            Flags = unchecked((ushort)reader.ReadShort());
            if ((Flags & ~FlagsMask) != 0) throw new ProtocolException("Unknown criminal flags: " + Flags + ".");
            JailTime = unchecked((ushort)reader.ReadShort());
            EventKey = reader.ReadLong();
            EventPrefab = EventKey != 0 ? WireGuard.ReadName(reader) : null;
            if (reader.Remaining != 0)
                throw new ProtocolException("Trailing bytes in crime report: " + reader.Remaining + ".");
        }

        public byte[] Encode()
        {
            var writer = new NetworkWriter(64);
            Write(writer);
            return writer.ToArray();
        }

        public static CrimeCommand Decode(byte[] body)
        {
            if (body == null || body.Length > MaxEncodedBytes)
                throw new ProtocolException("Missing or oversized crime report body.");
            var command = new CrimeCommand();
            command.Read(new NetworkReader(body));
            return command;
        }
    }
}
