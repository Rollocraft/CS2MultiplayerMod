using System;
using System.Collections.Generic;
using CS2MultiplayerMod.Core.Protocol;

namespace CS2MultiplayerMod.Game.Sync.Commands
{
    /// <summary>Experience earned by one leisure type inside a park district.</summary>
    public struct LeisureExperienceEntry
    {
        public byte LeisureType;
        public uint Count;
    }

    /// <summary>Host-authoritative economy, experience, and latest statistic for one park district.</summary>
    public sealed class LeisureDistrictRecord
    {
        public string PrefabName;
        public float AnchorX;
        public float AnchorZ;
        public int TicketRevenue;
        public int StaffExpense;
        public int MaintenanceExpense;
        public int LandValueUpkeep;
        public bool ParkClosed;
        public LeisureExperienceEntry[] Experience = LeisureDistrictSnapshot.EmptyExperience;
        public bool HasStatistic;
        public int Visitors;
        public int Capacity;
        public int Revenue;
        public int MaintenancePercentage;
        public uint StatFrame;
        public float AverageRating;
        public float AverageRawPoints;
        public float AverageEffectivePoints;
    }

    /// <summary>
    /// Host-authoritative snapshot of every active park/leisure district's economy, experience, and
    /// latest statistic, sorted canonically by prefab name and centroid XZ.
    /// </summary>
    public sealed class LeisureDistrictSnapshot
    {
        public const int MaxParks = 128;
        public const int MaxExperiencePerPark = 16;
        // CS2 1.7.0f1 LeisureType enum covers 0..14 (shared with LeisureProgressionSnapshot).
        public const int LeisureTypeCount = LeisureProgressionSnapshot.LeisureTypeCount;
        public const int MaxEncodedBytes = 64 * 1024;

        internal static readonly LeisureExperienceEntry[] EmptyExperience = new LeisureExperienceEntry[0];

        // Bounds defend against corrupt/malicious snapshots triggering extreme budget or NaN UI math.
        private const int MaxAccountingMagnitude = 2000000000;
        private const float MaxFloatMagnitude = 1e9f;

        public readonly List<LeisureDistrictRecord> Parks = new List<LeisureDistrictRecord>();

        /// <summary>Validates and writes every park record (identity, economy, experience, optional statistic).</summary>
        public void Write(NetworkWriter writer)
        {
            if (writer == null) throw new ArgumentNullException(nameof(writer));
            if (Parks.Count > MaxParks)
                throw new ProtocolException("Leisure district snapshot exceeds its park cap.");

            int startLength = writer.Length;
            writer.WriteShort((short)Parks.Count);
            for (int i = 0; i < Parks.Count; i++)
            {
                LeisureDistrictRecord park = Parks[i];
                ValidateRecord(park);

                writer.WriteString(park.PrefabName);
                writer.WriteFloat(park.AnchorX);
                writer.WriteFloat(park.AnchorZ);
                writer.WriteInt(park.TicketRevenue);
                writer.WriteInt(park.StaffExpense);
                writer.WriteInt(park.MaintenanceExpense);
                writer.WriteInt(park.LandValueUpkeep);
                writer.WriteBool(park.ParkClosed);

                LeisureExperienceEntry[] exp = park.Experience ?? EmptyExperience;
                writer.WriteShort((short)exp.Length);
                for (int e = 0; e < exp.Length; e++)
                {
                    writer.WriteByte(exp[e].LeisureType);
                    writer.WriteInt(unchecked((int)exp[e].Count));
                }

                writer.WriteBool(park.HasStatistic);
                if (!park.HasStatistic) continue;

                writer.WriteInt(park.Visitors);
                writer.WriteInt(park.Capacity);
                writer.WriteInt(park.Revenue);
                writer.WriteInt(park.MaintenancePercentage);
                writer.WriteInt(unchecked((int)park.StatFrame));
                writer.WriteFloat(park.AverageRating);
                writer.WriteFloat(park.AverageRawPoints);
                writer.WriteFloat(park.AverageEffectivePoints);
            }

            if (writer.Length - startLength > MaxEncodedBytes)
                throw new ProtocolException("Leisure district snapshot exceeds its byte cap.");
        }

        /// <summary>Reads and strictly validates every park record, experience buffer, and trailing bytes.</summary>
        public static LeisureDistrictSnapshot Read(NetworkReader reader)
        {
            if (reader == null) throw new ArgumentNullException(nameof(reader));
            if (reader.Remaining > MaxEncodedBytes)
                throw new ProtocolException("Leisure district snapshot exceeds its byte cap.");

            var snapshot = new LeisureDistrictSnapshot();
            // Floor of 32 bytes per record prevents forged headers from pre-sizing oversized lists.
            int parkCount = WireGuard.ReadCount(reader, 32, MaxParks);
            for (int i = 0; i < parkCount; i++)
            {
                var record = new LeisureDistrictRecord
                {
                    PrefabName = WireGuard.ReadName(reader),
                    AnchorX = WireGuard.ReadCoordinate(reader),
                    AnchorZ = WireGuard.ReadCoordinate(reader),
                    TicketRevenue = ReadBoundedInt(reader),
                    StaffExpense = ReadBoundedInt(reader),
                    MaintenanceExpense = ReadBoundedInt(reader),
                    LandValueUpkeep = ReadBoundedInt(reader),
                    ParkClosed = WireGuard.ReadStrictBool(reader, "park closed flag"),
                };

                int expCount = WireGuard.ReadCount(reader, 5, MaxExperiencePerPark);
                LeisureExperienceEntry[] exp = expCount == 0
                    ? EmptyExperience
                    : new LeisureExperienceEntry[expCount];
                var seenTypes = new HashSet<byte>();
                for (int e = 0; e < expCount; e++)
                {
                    byte leisureType = reader.ReadByte();
                    uint count = unchecked((uint)reader.ReadInt());
                    LeisureProgressionSnapshot.ValidateUniqueLeisureType(leisureType, seenTypes,
                        "leisure experience type");
                    exp[e] = new LeisureExperienceEntry
                    {
                        LeisureType = leisureType,
                        Count = count,
                    };
                }
                record.Experience = exp;

                record.HasStatistic = WireGuard.ReadStrictBool(reader, "park statistic flag");
                snapshot.Parks.Add(record);
                if (!record.HasStatistic) continue;

                record.Visitors = ReadBoundedInt(reader);
                record.Capacity = ReadBoundedInt(reader);
                record.Revenue = ReadBoundedInt(reader);
                record.MaintenancePercentage = ReadBoundedInt(reader);
                record.StatFrame = unchecked((uint)reader.ReadInt());
                record.AverageRating = ReadBoundedFloat(reader);
                record.AverageRawPoints = ReadBoundedFloat(reader);
                record.AverageEffectivePoints = ReadBoundedFloat(reader);
            }

            WireGuard.RequireNoTrailingBytes(reader, "leisure district snapshot");

            return snapshot;
        }

        private static void ValidateRecord(LeisureDistrictRecord record)
        {
            if (record == null) throw new ProtocolException("Null leisure district record.");
            WireGuard.ValidateName(record.PrefabName, "park prefab name");
            WireGuard.ValidateCoordinate(record.AnchorX);
            WireGuard.ValidateCoordinate(record.AnchorZ);
            if (!IsBoundedInt(record.TicketRevenue) || !IsBoundedInt(record.StaffExpense) ||
                !IsBoundedInt(record.MaintenanceExpense) || !IsBoundedInt(record.LandValueUpkeep))
                throw new ProtocolException("Leisure district economy field outside bounds.");

            LeisureExperienceEntry[] exp = record.Experience ?? EmptyExperience;
            if (exp.Length > MaxExperiencePerPark)
                throw new ProtocolException("Leisure experience count exceeds its cap.");
            var seenTypes = new HashSet<byte>();
            for (int i = 0; i < exp.Length; i++)
            {
                LeisureProgressionSnapshot.ValidateUniqueLeisureType(exp[i].LeisureType, seenTypes,
                    "leisure experience type");
            }

            if (!record.HasStatistic) return;

            if (!IsBoundedInt(record.Visitors) || !IsBoundedInt(record.Capacity) ||
                !IsBoundedInt(record.Revenue) || !IsBoundedInt(record.MaintenancePercentage))
                throw new ProtocolException("Leisure district statistic integer outside bounds.");
            if (!IsBoundedFloat(record.AverageRating) || !IsBoundedFloat(record.AverageRawPoints) ||
                !IsBoundedFloat(record.AverageEffectivePoints))
                throw new ProtocolException("Leisure district statistic float outside bounds.");
        }

        private static int ReadBoundedInt(NetworkReader reader)
        {
            int value = reader.ReadInt();
            if (!IsBoundedInt(value))
                throw new ProtocolException("Leisure district integer outside bounds: " + value + ".");
            return value;
        }

        private static float ReadBoundedFloat(NetworkReader reader)
        {
            float value = WireGuard.ReadFinite(reader);
            if (!IsBoundedFloat(value))
                throw new ProtocolException("Leisure district float outside bounds.");
            return value;
        }

        private static bool IsBoundedInt(int value) =>
            value >= -MaxAccountingMagnitude && value <= MaxAccountingMagnitude;

        private static bool IsBoundedFloat(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value) &&
            value >= -MaxFloatMagnitude && value <= MaxFloatMagnitude;
    }
}
