using CS2MultiplayerMod.Core.Protocol;
using CS2MultiplayerMod.Core.Sync;

namespace CS2MultiplayerMod.Game.Sync.Commands
{
    /// <summary>
    /// Host to clients: the damage state of one building that a storm or flood reaches, or that collapsed for
    /// any reason. Always absolute, so it can be repeated or applied late.
    /// </summary>
    public sealed class BuildingDamageCommand : ISimulationCommand
    {
        public const ushort Id = 37;
        public const int MaxEncodedBytes = 512;

        public const byte FlagDestroyed = 1 << 0;
        public const byte FlagFacingWeather = 1 << 1;
        public const byte FlagFlooded = 1 << 2;

        /// <summary>The host's game removed the ruin after its search. Never a reason to destroy a building.</summary>
        public const byte FlagGone = 1 << 3;

        /// <summary>The building, found on the receiver by prefab and position.</summary>
        public string TargetPrefab;
        public float X, Y, Z;

        public byte Flags;

        /// <summary>The disaster behind it, by prefab name; null once it is over or when there is none.</summary>
        public string EventPrefab;

        /// <summary>Physical, fire and water damage, each from untouched to destroyed.</summary>
        public float DamageX, DamageY, DamageZ;

        /// <summary>How much of a ruin the rescue has searched, 0..1; a cleared one can be rebuilt.</summary>
        public float Cleared;

        public ushort CommandId => Id;

        public void Write(NetworkWriter writer)
        {
            writer.WriteString(TargetPrefab);
            writer.WriteFloat(X);
            writer.WriteFloat(Y);
            writer.WriteFloat(Z);
            writer.WriteByte(Flags);
            bool hasEvent = !string.IsNullOrEmpty(EventPrefab);
            writer.WriteBool(hasEvent);
            if (hasEvent) writer.WriteString(EventPrefab);
            writer.WriteFloat(DamageX);
            writer.WriteFloat(DamageY);
            writer.WriteFloat(DamageZ);
            writer.WriteFloat(Cleared);
        }

        public void Read(NetworkReader reader)
        {
            TargetPrefab = WireGuard.ReadName(reader);
            X = WireGuard.ReadCoordinate(reader);
            Y = WireGuard.ReadCoordinate(reader);
            Z = WireGuard.ReadCoordinate(reader);
            Flags = reader.ReadByte();
            if ((Flags & ~(FlagDestroyed | FlagFacingWeather | FlagFlooded | FlagGone)) != 0)
                throw new ProtocolException("Unknown building damage flags: " + Flags + ".");
            EventPrefab = WireGuard.ReadStrictBool(reader, "building damage event marker")
                ? WireGuard.ReadName(reader) : null;
            DamageX = ReadShare(reader);
            DamageY = ReadShare(reader);
            DamageZ = ReadShare(reader);
            Cleared = ReadShare(reader);
            if (reader.Remaining != 0)
                throw new ProtocolException("Trailing bytes in building damage: " + reader.Remaining + ".");
        }

        public byte[] Encode()
        {
            var writer = new NetworkWriter(128);
            Write(writer);
            return writer.ToArray();
        }

        public static BuildingDamageCommand Decode(byte[] body)
        {
            if (body == null || body.Length > MaxEncodedBytes)
                throw new ProtocolException("Missing or oversized building damage body.");
            var command = new BuildingDamageCommand();
            command.Read(new NetworkReader(body));
            return command;
        }

        /// <summary>Whether a building's state moved far enough from the last report to be worth another.</summary>
        public bool DiffersFrom(BuildingDamageCommand last, float step) =>
            Flags != last.Flags || (Cleared >= 1f) != (last.Cleared >= 1f) ||
            System.Math.Abs(Cleared - last.Cleared) >= step ||
            System.Math.Abs(DamageX - last.DamageX) >= step ||
            System.Math.Abs(DamageY - last.DamageY) >= step ||
            System.Math.Abs(DamageZ - last.DamageZ) >= step;

        private static float ReadShare(NetworkReader reader)
        {
            float value = WireGuard.ReadFinite(reader);
            if (value < 0f || value > 1f)
                throw new ProtocolException("Implausible building damage value: " + value + ".");
            return value;
        }
    }
}
