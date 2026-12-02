using CS2MultiplayerMod.Core.Protocol;
using CS2MultiplayerMod.Core.Sync;

namespace CS2MultiplayerMod.Game.Sync.Commands
{
    /// <summary>How a native net-course endpoint relates to existing network geometry.</summary>
    public enum NetEndpointTargetKind : byte
    {
        /// <summary>No captured intent is available; the receiver must classify from geometry.</summary>
        Infer = 0,
        /// <summary>The endpoint deliberately creates a new node.</summary>
        Free = 1,
        /// <summary>The endpoint reuses an owner-less network node.</summary>
        Node = 2,
        /// <summary>The endpoint splits an existing network edge.</summary>
        Edge = 3,
        /// <summary>The endpoint reuses an owned connector node.</summary>
        OwnedNode = 4,
        /// <summary>The endpoint targets an owned connector edge.</summary>
        OwnedEdge = 5,
    }

    /// <summary>
    /// A portable course endpoint: no entity ids, a source anchor, optional prefab and, for an edge,
    /// its curve. The rest is copied into the receiver's CoursePos.
    /// </summary>
    public struct NetEndpointIntent
    {
        public NetEndpointTargetKind Kind;

        public float PosX, PosY, PosZ;
        public float RotX, RotY, RotZ, RotW;
        public float ElevationLeft, ElevationRight;
        public float CourseDelta;
        public float SplitPosition;
        public uint Flags;
        public int ParentMesh;

        public string TargetPrefabName;
        public float AnchorX, AnchorY, AnchorZ;
        public uint TargetRequiredLayers;
        public uint TargetConnectLayers;
        public string OwnerPrefabName;
        public float OwnerX, OwnerY, OwnerZ;
        public float OwnerRotX, OwnerRotY, OwnerRotZ, OwnerRotW;

        // Separates close parallel carriageways; the anchor still allows different subdivision.
        public float TargetAx, TargetAy, TargetAz;
        public float TargetBx, TargetBy, TargetBz;
        public float TargetCx, TargetCy, TargetCz;
        public float TargetDx, TargetDy, TargetDz;
    }

    /// <summary>
    /// A committed course plus the generator's inputs: endpoint mode, target identity, elevation,
    /// course flags and creation state. Courses of one Apply share <see cref="OperationId"/>.
    /// </summary>
    public sealed class NetPlacementCommand : ISimulationCommand
    {
        public const ushort Id = 2;
        public const int MaxEncodedBytes = 4096;
        public const int MaxCoursesPerOperation = 1024;

        /// <summary>
        /// Shorter courses are cursor markers. Capture and realize must agree: endpoints merge only on an
        /// exact position, so a dropped link leaves two disconnected nets that look continuous.
        /// </summary>
        public const float MinCourseLength = 0.1f;

        private const uint KnownCoursePosFlags = 0x7fffu;
        private const uint KnownCreationFlags = 0xfffffu;

        public long OperationId;
        public short CourseIndex;
        public short CourseCount;
        public bool HasNativeCourse;

        public string PrefabName;
        public string SubPrefabName;

        // Cubic Bezier control points a -> b -> c -> d (start, two handles, end).
        public float Ax, Ay, Az;
        public float Bx, By, Bz;
        public float Cx, Cy, Cz;
        public float Dx, Dy, Dz;
        // Generator length, which can differ from the curve's arc length.
        public float Length;

        public int RandomSeed;
        public uint CreationFlags;
        /// <summary>
        /// Geometry-only: commit a straight deck between the source's endpoint heights instead of local
        /// terrain/water. Native courses never set it; they carry the tool's own unsplit input.
        /// </summary>
        public bool PinProfile;
        public float CourseElevationLeft, CourseElevationRight;
        public int FixedIndex;
        /// <summary>Native only: the tool's custom color (1.7.0 fences), 3 RGBA channels; null = prefab default.</summary>
        public float[] CustomColor;
        public NetEndpointIntent Start;
        public NetEndpointIntent End;

        private const int CustomColorFloats = 12;

        public ushort CommandId => Id;

        public void Write(NetworkWriter w)
        {
            int count = CourseCount > 0 ? CourseCount : 1;
            int index = CourseIndex >= 0 ? CourseIndex : 0;
            if (count > MaxCoursesPerOperation || index >= count)
                throw new ProtocolException("Invalid net-course operation index/count " + index + "/" + count + ".");

            w.WriteLong(OperationId);
            w.WriteShort((short)index);
            w.WriteShort((short)count);
            w.WriteBool(HasNativeCourse);
            w.WriteString(PrefabName);
            WriteCurve(w, Ax, Ay, Az, Bx, By, Bz, Cx, Cy, Cz, Dx, Dy, Dz);
            w.WriteFloat(Length);

            if (!HasNativeCourse)
            {
                // Elevation always travels: an endpoint at 0 is ground-snapped, which over water is the lakebed.
                w.WriteFloat(Start.ElevationLeft);
                w.WriteFloat(Start.ElevationRight);
                w.WriteFloat(End.ElevationLeft);
                w.WriteFloat(End.ElevationRight);
                w.WriteBool(PinProfile);
                return;
            }

            w.WriteInt(RandomSeed);
            w.WriteInt(unchecked((int)CreationFlags));
            bool hasSubPrefab = !string.IsNullOrEmpty(SubPrefabName);
            w.WriteBool(hasSubPrefab);
            if (hasSubPrefab) w.WriteString(SubPrefabName);
            w.WriteFloat(CourseElevationLeft);
            w.WriteFloat(CourseElevationRight);
            w.WriteInt(FixedIndex);
            w.WriteBool(PinProfile);
            WriteCustomColor(w, CustomColor);
            WriteEndpoint(w, Start);
            WriteEndpoint(w, End);
        }

        public void Read(NetworkReader r)
        {
            OperationId = r.ReadLong();
            CourseIndex = r.ReadShort();
            CourseCount = r.ReadShort();
            if (CourseCount <= 0 || CourseCount > MaxCoursesPerOperation ||
                CourseIndex < 0 || CourseIndex >= CourseCount)
                throw new ProtocolException("Invalid net-course operation index/count " +
                                            CourseIndex + "/" + CourseCount + ".");

            HasNativeCourse = r.ReadBool();
            PrefabName = WireGuard.ReadName(r);
            ReadCurve(r, out Ax, out Ay, out Az, out Bx, out By, out Bz,
                out Cx, out Cy, out Cz, out Dx, out Dy, out Dz);
            Length = ReadBounded(r, 0f, WireGuard.MaxCoordinate, "net-course length");

            if (HasNativeCourse)
            {
                RandomSeed = r.ReadInt();
                CreationFlags = unchecked((uint)r.ReadInt());
                if ((CreationFlags & ~KnownCreationFlags) != 0)
                    throw new ProtocolException("Unknown net creation flags 0x" + CreationFlags.ToString("x") + ".");
                if (r.ReadBool()) SubPrefabName = WireGuard.ReadName(r);
                CourseElevationLeft = ReadBounded(r, -100000f, 100000f, "course elevation");
                CourseElevationRight = ReadBounded(r, -100000f, 100000f, "course elevation");
                FixedIndex = r.ReadInt();
                if (FixedIndex < -1 || FixedIndex > 1000000)
                    throw new ProtocolException("Implausible fixed-net index " + FixedIndex + ".");
                PinProfile = r.ReadBool();
                CustomColor = ReadCustomColor(r);
                Start = ReadEndpoint(r);
                End = ReadEndpoint(r);
            }
            else
            {
                Start.ElevationLeft = ReadBounded(r, -100000f, 100000f, "endpoint elevation");
                Start.ElevationRight = ReadBounded(r, -100000f, 100000f, "endpoint elevation");
                End.ElevationLeft = ReadBounded(r, -100000f, 100000f, "endpoint elevation");
                End.ElevationRight = ReadBounded(r, -100000f, 100000f, "endpoint elevation");
                PinProfile = r.ReadBool();
            }

            if (r.Remaining != 0)
                throw new ProtocolException("Trailing bytes in net-placement command: " + r.Remaining + ".");
        }

        public byte[] Encode()
        {
            var w = new NetworkWriter(512);
            Write(w);
            if (w.Length > MaxEncodedBytes)
                throw new ProtocolException("Net-placement command body " + w.Length +
                                            " exceeds the " + MaxEncodedBytes + "-byte cap.");
            return w.ToArray();
        }

        /// <summary>A net's custom color (1.7.0 fences): a presence flag, then 3 RGBA channels.</summary>
        internal static void WriteCustomColor(NetworkWriter w, float[] color)
        {
            if (color != null && color.Length != CustomColorFloats)
                throw new ProtocolException("Invalid net color length " + color.Length + ".");
            w.WriteBool(color != null);
            if (color != null)
                for (int i = 0; i < CustomColorFloats; i++) w.WriteFloat(color[i]);
        }

        internal static float[] ReadCustomColor(NetworkReader r)
        {
            if (!r.ReadBool()) return null;
            var color = new float[CustomColorFloats];
            for (int i = 0; i < CustomColorFloats; i++) color[i] = WireGuard.ReadFinite(r);
            return color;
        }

        public static NetPlacementCommand Decode(byte[] body)
        {
            if (body == null) throw new ProtocolException("Null net-placement command body.");
            if (body.Length > MaxEncodedBytes)
                throw new ProtocolException("Net-placement command body " + body.Length +
                                            " exceeds the " + MaxEncodedBytes + "-byte cap.");
            var c = new NetPlacementCommand();
            c.Read(new NetworkReader(body));
            return c;
        }

        private static void WriteEndpoint(NetworkWriter w, NetEndpointIntent endpoint)
        {
            w.WriteByte((byte)endpoint.Kind);
            w.WriteFloat(endpoint.PosX); w.WriteFloat(endpoint.PosY); w.WriteFloat(endpoint.PosZ);
            w.WriteFloat(endpoint.RotX); w.WriteFloat(endpoint.RotY);
            w.WriteFloat(endpoint.RotZ); w.WriteFloat(endpoint.RotW);
            w.WriteFloat(endpoint.ElevationLeft); w.WriteFloat(endpoint.ElevationRight);
            w.WriteFloat(endpoint.CourseDelta);
            w.WriteFloat(endpoint.SplitPosition);
            w.WriteInt(unchecked((int)endpoint.Flags));
            w.WriteInt(endpoint.ParentMesh);

            bool hasTarget = endpoint.Kind == NetEndpointTargetKind.Node ||
                             endpoint.Kind == NetEndpointTargetKind.OwnedNode ||
                             endpoint.Kind == NetEndpointTargetKind.Edge ||
                             endpoint.Kind == NetEndpointTargetKind.OwnedEdge;
            if (!hasTarget) return;

            bool hasTargetPrefab = !string.IsNullOrEmpty(endpoint.TargetPrefabName);
            w.WriteBool(hasTargetPrefab);
            if (hasTargetPrefab) w.WriteString(endpoint.TargetPrefabName);
            w.WriteFloat(endpoint.AnchorX); w.WriteFloat(endpoint.AnchorY); w.WriteFloat(endpoint.AnchorZ);
            w.WriteInt(unchecked((int)endpoint.TargetRequiredLayers));
            w.WriteInt(unchecked((int)endpoint.TargetConnectLayers));
            bool hasOwner = !string.IsNullOrEmpty(endpoint.OwnerPrefabName);
            w.WriteBool(hasOwner);
            if (hasOwner)
            {
                w.WriteString(endpoint.OwnerPrefabName);
                w.WriteFloat(endpoint.OwnerX); w.WriteFloat(endpoint.OwnerY); w.WriteFloat(endpoint.OwnerZ);
                w.WriteFloat(endpoint.OwnerRotX); w.WriteFloat(endpoint.OwnerRotY);
                w.WriteFloat(endpoint.OwnerRotZ); w.WriteFloat(endpoint.OwnerRotW);
            }
            if (endpoint.Kind == NetEndpointTargetKind.Edge ||
                endpoint.Kind == NetEndpointTargetKind.OwnedEdge)
                WriteCurve(w,
                    endpoint.TargetAx, endpoint.TargetAy, endpoint.TargetAz,
                    endpoint.TargetBx, endpoint.TargetBy, endpoint.TargetBz,
                    endpoint.TargetCx, endpoint.TargetCy, endpoint.TargetCz,
                    endpoint.TargetDx, endpoint.TargetDy, endpoint.TargetDz);
        }

        private static NetEndpointIntent ReadEndpoint(NetworkReader r)
        {
            var endpoint = new NetEndpointIntent { Kind = (NetEndpointTargetKind)r.ReadByte() };
            if (endpoint.Kind < NetEndpointTargetKind.Infer || endpoint.Kind > NetEndpointTargetKind.OwnedEdge)
                throw new ProtocolException("Unknown net endpoint kind " + (byte)endpoint.Kind + ".");

            endpoint.PosX = WireGuard.ReadCoordinate(r);
            endpoint.PosY = WireGuard.ReadCoordinate(r);
            endpoint.PosZ = WireGuard.ReadCoordinate(r);
            endpoint.RotX = ReadBounded(r, -2f, 2f, "course rotation");
            endpoint.RotY = ReadBounded(r, -2f, 2f, "course rotation");
            endpoint.RotZ = ReadBounded(r, -2f, 2f, "course rotation");
            endpoint.RotW = ReadBounded(r, -2f, 2f, "course rotation");
            float rotationLengthSq = endpoint.RotX * endpoint.RotX + endpoint.RotY * endpoint.RotY +
                                     endpoint.RotZ * endpoint.RotZ + endpoint.RotW * endpoint.RotW;
            if (rotationLengthSq < 0.25f || rotationLengthSq > 2.25f)
                throw new ProtocolException("Implausible course rotation length " +
                                            rotationLengthSq + ".");
            endpoint.ElevationLeft = ReadBounded(r, -100000f, 100000f, "endpoint elevation");
            endpoint.ElevationRight = ReadBounded(r, -100000f, 100000f, "endpoint elevation");
            endpoint.CourseDelta = ReadBounded(r, -2f, 3f, "course delta");
            // Not 0..1: a node-snapped endpoint carries an extended curve parameter.
            endpoint.SplitPosition = ReadBounded(r, -WireGuard.MaxSplitPosition,
                WireGuard.MaxSplitPosition, "split position");
            endpoint.Flags = unchecked((uint)r.ReadInt());
            if ((endpoint.Flags & ~KnownCoursePosFlags) != 0)
                throw new ProtocolException("Unknown course-position flags 0x" + endpoint.Flags.ToString("x") + ".");
            endpoint.ParentMesh = r.ReadInt();
            if (endpoint.ParentMesh < -1 || endpoint.ParentMesh > 1000000)
                throw new ProtocolException("Implausible parent mesh " + endpoint.ParentMesh + ".");

            bool hasTarget = endpoint.Kind == NetEndpointTargetKind.Node ||
                             endpoint.Kind == NetEndpointTargetKind.OwnedNode ||
                             endpoint.Kind == NetEndpointTargetKind.Edge ||
                             endpoint.Kind == NetEndpointTargetKind.OwnedEdge;
            if (!hasTarget) return endpoint;

            if (r.ReadBool()) endpoint.TargetPrefabName = WireGuard.ReadName(r);
            endpoint.AnchorX = WireGuard.ReadCoordinate(r);
            endpoint.AnchorY = WireGuard.ReadCoordinate(r);
            endpoint.AnchorZ = WireGuard.ReadCoordinate(r);
            endpoint.TargetRequiredLayers = unchecked((uint)r.ReadInt());
            endpoint.TargetConnectLayers = unchecked((uint)r.ReadInt());
            if (r.ReadBool())
            {
                endpoint.OwnerPrefabName = WireGuard.ReadName(r);
                endpoint.OwnerX = WireGuard.ReadCoordinate(r);
                endpoint.OwnerY = WireGuard.ReadCoordinate(r);
                endpoint.OwnerZ = WireGuard.ReadCoordinate(r);
                endpoint.OwnerRotX = ReadBounded(r, -2f, 2f, "connector owner rotation");
                endpoint.OwnerRotY = ReadBounded(r, -2f, 2f, "connector owner rotation");
                endpoint.OwnerRotZ = ReadBounded(r, -2f, 2f, "connector owner rotation");
                endpoint.OwnerRotW = ReadBounded(r, -2f, 2f, "connector owner rotation");
                float ownerRotationLengthSq = endpoint.OwnerRotX * endpoint.OwnerRotX +
                    endpoint.OwnerRotY * endpoint.OwnerRotY + endpoint.OwnerRotZ * endpoint.OwnerRotZ +
                    endpoint.OwnerRotW * endpoint.OwnerRotW;
                if (ownerRotationLengthSq < 0.25f || ownerRotationLengthSq > 2.25f)
                    throw new ProtocolException("Implausible connector owner rotation length " +
                                                ownerRotationLengthSq + ".");
            }
            if ((endpoint.Kind == NetEndpointTargetKind.OwnedNode ||
                 endpoint.Kind == NetEndpointTargetKind.OwnedEdge) &&
                string.IsNullOrEmpty(endpoint.OwnerPrefabName))
                throw new ProtocolException("Owned net target has no portable owner identity.");
            if (endpoint.Kind == NetEndpointTargetKind.Edge ||
                endpoint.Kind == NetEndpointTargetKind.OwnedEdge)
                ReadCurve(r,
                    out endpoint.TargetAx, out endpoint.TargetAy, out endpoint.TargetAz,
                    out endpoint.TargetBx, out endpoint.TargetBy, out endpoint.TargetBz,
                    out endpoint.TargetCx, out endpoint.TargetCy, out endpoint.TargetCz,
                    out endpoint.TargetDx, out endpoint.TargetDy, out endpoint.TargetDz);
            return endpoint;
        }

        private static void WriteCurve(NetworkWriter w,
            float ax, float ay, float az, float bx, float by, float bz,
            float cx, float cy, float cz, float dx, float dy, float dz)
        {
            w.WriteFloat(ax); w.WriteFloat(ay); w.WriteFloat(az);
            w.WriteFloat(bx); w.WriteFloat(by); w.WriteFloat(bz);
            w.WriteFloat(cx); w.WriteFloat(cy); w.WriteFloat(cz);
            w.WriteFloat(dx); w.WriteFloat(dy); w.WriteFloat(dz);
        }

        private static void ReadCurve(NetworkReader r,
            out float ax, out float ay, out float az, out float bx, out float by, out float bz,
            out float cx, out float cy, out float cz, out float dx, out float dy, out float dz)
        {
            ax = WireGuard.ReadCoordinate(r); ay = WireGuard.ReadCoordinate(r); az = WireGuard.ReadCoordinate(r);
            bx = WireGuard.ReadCoordinate(r); by = WireGuard.ReadCoordinate(r); bz = WireGuard.ReadCoordinate(r);
            cx = WireGuard.ReadCoordinate(r); cy = WireGuard.ReadCoordinate(r); cz = WireGuard.ReadCoordinate(r);
            dx = WireGuard.ReadCoordinate(r); dy = WireGuard.ReadCoordinate(r); dz = WireGuard.ReadCoordinate(r);
        }

        private static float ReadBounded(NetworkReader r, float min, float max, string name)
        {
            float value = WireGuard.ReadFinite(r);
            if (value < min || value > max)
                throw new ProtocolException("Implausible " + name + " " + value + ".");
            return value;
        }
    }
}
