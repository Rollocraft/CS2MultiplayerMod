using System;
using System.Collections.Generic;
using CS2MultiplayerMod.Core.Protocol;

namespace CS2MultiplayerMod.Game.Sync.Commands
{
    /// <summary>City-wide level and total experience for one tracked leisure type.</summary>
    public struct LeisureProgressionEntry
    {
        public byte LeisureType;
        public int AchievedLevel;
        public uint TotalExperience;
    }

    /// <summary>
    /// Host-authoritative park and leisure progression snapshot (City <c>LeisureTypeLevel</c>
    /// buffer), sorted by <see cref="LeisureProgressionEntry.LeisureType"/>.
    /// </summary>
    public sealed class LeisureProgressionSnapshot
    {
        public const int MaxEntries = 32;
        // CS2 1.7.0f1 LeisureType enum values span 0..14.
        public const int LeisureTypeCount = 15;
        public const int MaxAchievedLevel = 100;
        public const int MaxEncodedBytes = 1024;

        public readonly List<LeisureProgressionEntry> Entries = new List<LeisureProgressionEntry>();

        /// <summary>Validates uniqueness/level bounds and writes City leisure progression entries.</summary>
        public void Write(NetworkWriter writer)
        {
            if (writer == null) throw new ArgumentNullException(nameof(writer));
            if (Entries.Count > MaxEntries)
                throw new ProtocolException("Leisure progression snapshot exceeds its entry cap.");

            var seen = new HashSet<byte>();
            for (int i = 0; i < Entries.Count; i++)
            {
                LeisureProgressionEntry entry = Entries[i];
                ValidateEntry(entry, seen);
            }

            int startLength = writer.Length;
            writer.WriteShort((short)Entries.Count);
            for (int i = 0; i < Entries.Count; i++)
            {
                LeisureProgressionEntry entry = Entries[i];
                writer.WriteByte(entry.LeisureType);
                writer.WriteInt(entry.AchievedLevel);
                writer.WriteInt(unchecked((int)entry.TotalExperience));
            }

            if (writer.Length - startLength > MaxEncodedBytes)
                throw new ProtocolException("Leisure progression snapshot exceeds its byte cap.");
        }

        /// <summary>Reads and bounds-checks City leisure progression entries (9 wire bytes each).</summary>
        public static LeisureProgressionSnapshot Read(NetworkReader reader)
        {
            if (reader == null) throw new ArgumentNullException(nameof(reader));
            if (reader.Remaining > MaxEncodedBytes)
                throw new ProtocolException("Leisure progression snapshot exceeds its byte cap.");

            var snapshot = new LeisureProgressionSnapshot();
            // Each entry is 1B LeisureType + 4B AchievedLevel + 4B TotalExperience = 9 bytes.
            int count = WireGuard.ReadCount(reader, 9, MaxEntries);
            var seen = new HashSet<byte>();
            for (int i = 0; i < count; i++)
            {
                var entry = new LeisureProgressionEntry
                {
                    LeisureType = reader.ReadByte(),
                    AchievedLevel = reader.ReadInt(),
                    TotalExperience = unchecked((uint)reader.ReadInt()),
                };
                ValidateEntry(entry, seen);
                snapshot.Entries.Add(entry);
            }

            WireGuard.RequireNoTrailingBytes(reader, "leisure progression snapshot");

            return snapshot;
        }

        internal static void ValidateUniqueLeisureType(byte leisureType, HashSet<byte> seen, string what)
        {
            if (leisureType >= LeisureTypeCount)
                throw new ProtocolException("Invalid " + what + ": " + leisureType + ".");
            if (!seen.Add(leisureType))
                throw new ProtocolException("Duplicate " + what + ": " + leisureType + ".");
        }

        private static void ValidateEntry(LeisureProgressionEntry entry, HashSet<byte> seen)
        {
            ValidateUniqueLeisureType(entry.LeisureType, seen, "leisure type id");
            if (entry.AchievedLevel < 0 || entry.AchievedLevel > MaxAchievedLevel)
                throw new ProtocolException("Leisure achieved level " + entry.AchievedLevel +
                    " outside bounds 0.." + MaxAchievedLevel + ".");
        }
    }
}
