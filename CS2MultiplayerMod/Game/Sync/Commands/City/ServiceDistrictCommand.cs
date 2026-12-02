using CS2MultiplayerMod.Core.Protocol;
using CS2MultiplayerMod.Core.Sync;

namespace CS2MultiplayerMod.Game.Sync.Commands
{
    /// <summary>
    /// The complete set of districts a service building is restricted to (regular and, from 1.7.0, park
    /// districts). Absolute state, so a repeat or a reordering converges.
    /// </summary>
    public sealed class ServiceDistrictCommand : ISimulationCommand
    {
        public const ushort Id = 35;
        public const int MaxDistricts = 64;

        public string BuildingPrefabName;
        public float AnchorX, AnchorY, AnchorZ;
        public string[] DistrictPrefabNames;
        public float[] DistrictX, DistrictZ;

        public ushort CommandId => Id;

        public void Write(NetworkWriter writer)
        {
            int count = DistrictPrefabNames != null ? DistrictPrefabNames.Length : 0;
            if (count > MaxDistricts)
                throw new ProtocolException("Too many service districts: " + count + ".");
            writer.WriteString(BuildingPrefabName);
            writer.WriteFloat(AnchorX); writer.WriteFloat(AnchorY); writer.WriteFloat(AnchorZ);
            writer.WriteShort((short)count);
            for (int i = 0; i < count; i++)
            {
                writer.WriteString(DistrictPrefabNames[i]);
                writer.WriteFloat(DistrictX[i]);
                writer.WriteFloat(DistrictZ[i]);
            }
        }

        public void Read(NetworkReader reader)
        {
            BuildingPrefabName = WireGuard.ReadName(reader);
            AnchorX = WireGuard.ReadCoordinate(reader);
            AnchorY = WireGuard.ReadCoordinate(reader);
            AnchorZ = WireGuard.ReadCoordinate(reader);
            int count = reader.ReadShort();
            if (count < 0 || count > MaxDistricts)
                throw new ProtocolException("Invalid service district count " + count + ".");
            DistrictPrefabNames = new string[count];
            DistrictX = new float[count];
            DistrictZ = new float[count];
            for (int i = 0; i < count; i++)
            {
                DistrictPrefabNames[i] = WireGuard.ReadName(reader);
                DistrictX[i] = WireGuard.ReadCoordinate(reader);
                DistrictZ[i] = WireGuard.ReadCoordinate(reader);
            }
            if (reader.Remaining != 0)
                throw new ProtocolException("Trailing bytes in service district command.");
        }

        public byte[] Encode()
        {
            var writer = new NetworkWriter(64 + (DistrictPrefabNames != null ? DistrictPrefabNames.Length * 48 : 0));
            Write(writer);
            return writer.ToArray();
        }

        public static ServiceDistrictCommand Decode(byte[] body)
        {
            var command = new ServiceDistrictCommand();
            command.Read(new NetworkReader(body));
            return command;
        }
    }
}
