using CS2MultiplayerMod.Core.Protocol;
using CS2MultiplayerMod.Core.Sync;

namespace CS2MultiplayerMod.Game.Sync.Commands
{
    /// <summary>
    /// A building's lot surface swapped for another with the area tool's Replace mode (1.7.0). The surface
    /// keeps its shape, so the old one is named by prefab, centroid and node count under its owner.
    /// </summary>
    public sealed class OwnedSurfaceReplaceCommand : ISimulationCommand
    {
        public const ushort Id = 36;
        private const byte MaxSurfaceLayer = 2;

        public string OwnerPrefabName;
        public float OwnerX, OwnerY, OwnerZ;
        public float OwnerRotX, OwnerRotY, OwnerRotZ, OwnerRotW;
        public string OldPrefabName;
        public string NewPrefabName;
        public float CentroidX, CentroidZ;
        public short NodeCount;
        public byte SurfaceLayer;

        public ushort CommandId => Id;

        public void Write(NetworkWriter writer)
        {
            writer.WriteString(OwnerPrefabName);
            writer.WriteFloat(OwnerX); writer.WriteFloat(OwnerY); writer.WriteFloat(OwnerZ);
            writer.WriteFloat(OwnerRotX); writer.WriteFloat(OwnerRotY);
            writer.WriteFloat(OwnerRotZ); writer.WriteFloat(OwnerRotW);
            writer.WriteString(OldPrefabName);
            writer.WriteString(NewPrefabName);
            writer.WriteFloat(CentroidX); writer.WriteFloat(CentroidZ);
            writer.WriteShort(NodeCount);
            writer.WriteByte(SurfaceLayer);
        }

        public void Read(NetworkReader reader)
        {
            OwnerPrefabName = WireGuard.ReadName(reader);
            OwnerX = WireGuard.ReadCoordinate(reader);
            OwnerY = WireGuard.ReadCoordinate(reader);
            OwnerZ = WireGuard.ReadCoordinate(reader);
            OwnerRotX = WireGuard.ReadFinite(reader);
            OwnerRotY = WireGuard.ReadFinite(reader);
            OwnerRotZ = WireGuard.ReadFinite(reader);
            OwnerRotW = WireGuard.ReadFinite(reader);
            OldPrefabName = WireGuard.ReadName(reader);
            NewPrefabName = WireGuard.ReadName(reader);
            CentroidX = WireGuard.ReadCoordinate(reader);
            CentroidZ = WireGuard.ReadCoordinate(reader);
            NodeCount = reader.ReadShort();
            if (NodeCount < 3 || NodeCount > 4096)
                throw new ProtocolException("Invalid lot surface node count " + NodeCount + ".");
            SurfaceLayer = reader.ReadByte();
            if (SurfaceLayer > MaxSurfaceLayer)
                throw new ProtocolException("Unknown surface layer " + SurfaceLayer + ".");
            if (reader.Remaining != 0)
                throw new ProtocolException("Trailing bytes in lot surface replacement.");
        }

        public byte[] Encode()
        {
            var writer = new NetworkWriter(160);
            Write(writer);
            return writer.ToArray();
        }

        public static OwnedSurfaceReplaceCommand Decode(byte[] body)
        {
            var command = new OwnedSurfaceReplaceCommand();
            command.Read(new NetworkReader(body));
            return command;
        }
    }
}
