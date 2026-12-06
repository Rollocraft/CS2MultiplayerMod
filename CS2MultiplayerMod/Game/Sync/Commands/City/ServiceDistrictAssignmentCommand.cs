using System;
using CS2MultiplayerMod.Core.Protocol;
using CS2MultiplayerMod.Core.Sync;

namespace CS2MultiplayerMod.Game.Sync.Commands
{
    /// <summary>Cross-machine identity of an assigned service or overlay district.</summary>
    public struct ServiceDistrictTarget
    {
        public string PrefabName;
        public float AnchorX, AnchorY, AnchorZ;
    }

    /// <summary>
    /// Full replacement of a building's assigned <c>ServiceDistrict</c> or
    /// <c>ServiceOverlayDistrict</c> buffer. Replacing the whole list handles add, remove, and
    /// clear-all uniformly without index drift across peers.
    /// </summary>
    public sealed class ServiceDistrictAssignmentCommand : ISimulationCommand
    {
        public const ushort Id = 35;
        public const int MaxDistricts = 64;
        public const int MaxEncodedBytes = 8 * 1024;

        private static readonly ServiceDistrictTarget[] EmptyDistricts = new ServiceDistrictTarget[0];

        public bool IsOverlay;
        public string BuildingPrefabName;
        public float BuildingX, BuildingY, BuildingZ;
        public ServiceDistrictTarget[] Districts = EmptyDistricts;

        public ushort CommandId => Id;

        /// <summary>Validates anchors/caps and serializes the overlay flag, building anchor, and district list.</summary>
        public void Write(NetworkWriter writer)
        {
            if (writer == null) throw new ArgumentNullException(nameof(writer));

            ValidateAnchor(BuildingPrefabName, BuildingX, BuildingY, BuildingZ, "building prefab name");

            ServiceDistrictTarget[] districts = Districts ?? EmptyDistricts;
            if (districts.Length > MaxDistricts)
                throw new ProtocolException("Service district count " + districts.Length +
                    " exceeds limit " + MaxDistricts + ".");

            for (int i = 0; i < districts.Length; i++)
            {
                ServiceDistrictTarget target = districts[i];
                ValidateAnchor(target.PrefabName, target.AnchorX, target.AnchorY, target.AnchorZ,
                    "district prefab name");
            }

            int startLength = writer.Length;
            writer.WriteBool(IsOverlay);
            writer.WriteString(BuildingPrefabName);
            writer.WriteFloat(BuildingX);
            writer.WriteFloat(BuildingY);
            writer.WriteFloat(BuildingZ);
            writer.WriteShort((short)districts.Length);
            for (int i = 0; i < districts.Length; i++)
            {
                ServiceDistrictTarget target = districts[i];
                writer.WriteString(target.PrefabName);
                writer.WriteFloat(target.AnchorX);
                writer.WriteFloat(target.AnchorY);
                writer.WriteFloat(target.AnchorZ);
            }

            if (writer.Length - startLength > MaxEncodedBytes)
                throw new ProtocolException("Service district assignment exceeds its byte cap.");
        }

        /// <summary>Deserializes and bounds-checks the assignment command (min 16 bytes per district entry).</summary>
        public void Read(NetworkReader reader)
        {
            if (reader == null) throw new ArgumentNullException(nameof(reader));
            if (reader.Remaining > MaxEncodedBytes)
                throw new ProtocolException("Service district assignment exceeds its byte cap.");

            IsOverlay = WireGuard.ReadStrictBool(reader, "service district overlay flag");
            BuildingPrefabName = WireGuard.ReadName(reader);
            BuildingX = WireGuard.ReadCoordinate(reader);
            BuildingY = WireGuard.ReadCoordinate(reader);
            BuildingZ = WireGuard.ReadCoordinate(reader);

            // Minimum serialized target size: empty string (2B) + 3 floats (12B) < actual min, 16B bounds allocation safely.
            int count = WireGuard.ReadCount(reader, 16, MaxDistricts);
            var districts = count == 0 ? EmptyDistricts : new ServiceDistrictTarget[count];
            for (int i = 0; i < count; i++)
            {
                districts[i] = new ServiceDistrictTarget
                {
                    PrefabName = WireGuard.ReadName(reader),
                    AnchorX = WireGuard.ReadCoordinate(reader),
                    AnchorY = WireGuard.ReadCoordinate(reader),
                    AnchorZ = WireGuard.ReadCoordinate(reader),
                };
            }
            Districts = districts;

            WireGuard.RequireNoTrailingBytes(reader, "service district assignment command");
        }

        public byte[] Encode()
        {
            var writer = new NetworkWriter(128);
            Write(writer);
            return writer.ToArray();
        }

        public static ServiceDistrictAssignmentCommand Decode(byte[] body)
        {
            if (body == null) throw new ProtocolException("Empty service district assignment body.");
            var command = new ServiceDistrictAssignmentCommand();
            command.Read(new NetworkReader(body));
            return command;
        }

        private static void ValidateAnchor(string name, float x, float y, float z, string what)
        {
            WireGuard.ValidateName(name, what);
            WireGuard.ValidateCoordinate(x);
            WireGuard.ValidateCoordinate(y);
            WireGuard.ValidateCoordinate(z);
        }
    }
}
