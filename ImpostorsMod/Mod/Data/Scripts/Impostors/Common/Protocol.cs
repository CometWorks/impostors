using System;
using VRageMath;

// Compiled into the mod, the server plugin and the client plugin, so it is C# 6 and uses only
// what the mod whitelist allows.
namespace Impostors
{
    // Mod networking between the server plugin and the Impostors mod on the clients.
    // Every message starts with its type byte. Multi-byte values are little endian.
    public static class Protocol
    {
        public const ushort Channel = 47213;
        public const byte Version = 7;

        // The release of the mod, the plugins and the pack readers, the same as
        // Version.Build.props (tests/builds.py checks). The client and the server tell each
        // other theirs and the ids of their packs (SE-1826): Steam keeps an old Workshop mod or
        // pack in a game that kept running over an update, and such a mix draws the asteroids
        // wrong. Any difference counts, not only one of the protocol.
        public const string Release = "1.1.10";

        // What the player reads, from the mod's popup or, for a mod older than the pin, the
        // server's chat line
        public const string RestartText =
            "Your Impostors mod or asteroid pack is not the one this server has: Steam updated it"
            + " while the game was running. Restart Space Engineers to load the new one. Until"
            + " then far asteroids are not shown.";

        // Client to server: byte version, byte 1 while the client has no impostors and no
        // shapes from the server yet (no Welcome), 0 after. Sent when the session is ready and
        // then every HelloInterval seconds, so a server that starts later or a cluster node the
        // client was moved to learns that this client draws impostors. A server that knew the
        // client already starts over with it on a 1. Then byte 1 when the client has a disk
        // cache: a server that starts over with it holds its impostors back until the
        // Inventory arrived, InventoryWait at most. Then byte 1 when the client picks the
        // levels of the asteroids its pack and cache have itself (SE-739): the server sends no
        // states or shapes for those, and for an asteroid whose version the client doesn't have
        // at every level one state and all of its levels at once. Older servers ignore it.
        // Then the pin (SE-1826): string Release, long id of the asteroid pack the client read,
        // 0 for none, -1 when it has one it can't read, and long id of its grid pack, 0 for
        // none. A server that differs in any of them tells the player to restart the game and
        // sends no asteroids; a Hello without them comes from a mod older than the pin. Then
        // byte 1 when the client takes shapes in chunks (SE-2527, see Chunks); older servers
        // ignore it and send every shape inline.
        public const byte Hello = 1;

        // Server to client: byte version, long server instance id, int most impostor quads the
        // client draws per frame (MaxQuadsPerFrame). A new instance id means a different
        // server (process or cluster node): the client drops every impostor it has. Then
        // float meters out to which the server shows asteroids, 0 when it shows none, and
        // float MinPixels: where the client shows the asteroids it has shapes of before the
        // server sends them (see EarlyAsteroids). Older clients ignore the two, an older
        // server doesn't send them. Then byte 1 when the server started over with the client: it
        // waits for the Inventory again and knows none of the shapes it sent before, also when
        // its instance id is the same, as after the player left a cluster node for a moment
        // (SE-1097). Then the server's pin, as in the Hello: string Release, long asteroid pack
        // id and long grid pack id, 0 for none. Older clients ignore it.
        public const byte Welcome = 2;

        // Server to client: ushort count, then count states (see ImpostorState). A state whose
        // level and version the client has in its ShapeStore switches the impostor to that
        // shape, no ShapeData follows. A state may also name a level that is on its way, or
        // waits for the player's shape credit; the client draws the shape it has until then.
        public const byte States = 3;

        // Server to client: ushort count, then count long ids of impostors to drop. Their
        // shapes stay in the ShapeStore.
        public const byte Remove = 4;

        // Server to client: ushort count, then count times long id, int version and a shape
        // (see Shape, or ZoneShape for a safe zone). Small shapes share a message. The client
        // adds each to its ShapeStore. In place of a shape, byte FromCache and the byte level
        // tell the client to take that shape from its disk cache (see Inventory). Or, for a
        // client that said so in its Hello, byte Chunks.Marker, the byte level, int length and
        // int hash of a shape that follows in ShapeChunk messages; the client adds it to its
        // ShapeStore here all the same, empty until all of it came.
        public const byte ShapeData = 5;

        // Client to server: float vertical field of view with zoom (radians), ushort viewport
        // width and height, float forward x, y, z of the camera, byte 1 for a spectator camera
        // and its double position x, y, z. Sent while the view is zoomed (see Zoom) or a
        // spectator camera, when it zoomed, turned or moved noticeably, and once more after
        // that ended. The server sends finer levels for the impostors inside a zoomed view, and
        // picks for the spectator camera's position when the player may spectate.
        public const byte View = 6;

        // Client to server: ushort count, then count long ids of impostors whose real entity
        // now draws on the client; then the same for the ones whose real entity stopped
        // drawing. Inside the replication cube the server keeps sending an impostor until the
        // client reports its entity ready, so nothing is missing while a grid streams in.
        public const byte Ready = 7;

        // Client to server: byte 1 when more Inventory messages follow, 0 in the last one, ushort
        // count, then count times long id, int version and byte level mask (see LodBit) of the
        // shapes in the client's disk cache for this world. Sent after every Welcome of a new
        // server instance, an empty one too. From then on the server counts every shape it
        // sends as cached as well, the client keeps all of them until the session ends. A
        // server without the disk cache ignores the message and the Hello's last byte, an older
        // client never sends them, so the protocol version stays.
        public const byte Inventory = 8;

        // Client to server, right before the Inventory: long id of the world's grid pack the
        // client has (see GridPack). A server with the same one sends FromCache for the shapes
        // in it. Older servers ignore the message, older clients don't send it.
        public const byte GridPack = 9;

        // Server to client, unreliable: int hash of the rest of the message, long id, int
        // version, byte level, ushort index, then
        // that part of the shape, Chunks.PayloadBytes of it but the last (see Chunks). Paced
        // per player at ChunkBytesPerSecond.
        public const byte ShapeChunk = 10;

        // Client to server: long id, int version, byte level, byte flags, then the mask of the
        // missing chunks of a shape announced in ShapeData. With Chunks.Whole in the flags the
        // server sends the whole shape in a reliable ShapeData message instead. A server
        // ignores it for a shape that is no longer that impostor's current version.
        public const byte Resend = 11;

        // Most seconds a server waits for an announced Inventory
        public const int InventoryWait = 10;

        // Marks a ShapeData entry the client has in its disk cache, no shape level is 1
        public const byte FromCache = 1;

        // A spectator camera that moved this far gets a new View message, meters
        public const double ViewMoveMeters = 100;

        // Views at least this much larger than the server's default estimate count as zoomed
        public const double MinZoom = 1.5;

        public const int HelloInterval = 30;

        // The game draws at most this many billboards per frame, shared with every effect
        public const int BillboardLimit = 32768;

        // Reliable messages are split around this size, so a burst doesn't hold up other traffic
        public const int MaxMessageSize = 16 * 1024;

        // Pixels per radian near the screen center the server assumes: a 1080p screen with a
        // 70 degree vertical field of view
        public const double PixelsPerRadian = 540 / 0.7002075382097097;

        // Whether release a is older than b, both "major.minor.patch"
        public static bool Older(string a, string b)
        {
            var x = a.Split('.');
            var y = b.Split('.');
            for (var i = 0; i < Math.Min(x.Length, y.Length); i++)
            {
                int p,
                    q;
                if (!int.TryParse(x[i], out p) || !int.TryParse(y[i], out q))
                    return false;
                if (p != q)
                    return p < q;
            }
            return x.Length < y.Length;
        }

        // The bit of a level in an Inventory mask: bit 0 for level 0 (a safe zone), bit k for
        // level 2^k
        public static byte LodBit(byte lod)
        {
            var bit = 0;
            while (lod > 1)
            {
                lod >>= 1;
                bit++;
            }
            return (byte)(1 << bit);
        }

        // How many times larger a view shows things than the server's default estimate
        public static double Zoom(double fov, double height)
        {
            return height / 2 / Math.Tan(fov / 2) / PixelsPerRadian;
        }
    }

    public enum ImpostorKind : byte
    {
        Grid = 1,
        Voxel = 2,
        SafeZone = 3,
    }

    // Where an impostor is and how it moves. The shape is in the local frame given by
    // Position and Orientation.
    public struct ImpostorState
    {
        public const int Size = 8 + 1 + 4 + 1 + 4 + 24 + 16 + 12 + 4;

        public long Id;
        public ImpostorKind Kind;

        // Content version of the shape, changes whenever the shape does
        public int Version;

        // Level of detail of the shape the server sends for this state
        public byte Lod;

        // Bounding sphere radius around the local origin, meters
        public float Radius;

        public Vector3D Position;
        public Quaternion Orientation;
        public Vector3 Velocity;

        // The color of the safe zone the impostor is inside, alpha 0 when outside of zones
        public Color Tint;

        public void Write(ByteWriter w)
        {
            w.Long(Id);
            w.Byte((byte)Kind);
            w.Int(Version);
            w.Byte(Lod);
            w.Float(Radius);
            w.Double(Position.X);
            w.Double(Position.Y);
            w.Double(Position.Z);
            w.Float(Orientation.X);
            w.Float(Orientation.Y);
            w.Float(Orientation.Z);
            w.Float(Orientation.W);
            w.Float(Velocity.X);
            w.Float(Velocity.Y);
            w.Float(Velocity.Z);
            w.Byte(Tint.R);
            w.Byte(Tint.G);
            w.Byte(Tint.B);
            w.Byte(Tint.A);
        }

        public static ImpostorState Read(ByteReader r)
        {
            var s = new ImpostorState();
            s.Id = r.Long();
            s.Kind = (ImpostorKind)r.Byte();
            s.Version = r.Int();
            s.Lod = r.Byte();
            s.Radius = r.Float();
            s.Position = new Vector3D(r.Double(), r.Double(), r.Double());
            s.Orientation = new Quaternion(r.Float(), r.Float(), r.Float(), r.Float());
            s.Velocity = new Vector3(r.Float(), r.Float(), r.Float());
            s.Tint = new Color(r.Byte(), r.Byte(), r.Byte(), r.Byte());
            return s;
        }
    }

    // The geometry of an impostor: axis aligned quads on the faces of a cell grid, each
    // with a flat color and the surface normal to shade it with. Encoding:
    //   byte lod (cells along the longest axis the shape was built for)
    //   float cellSize, meters
    //   float originX, originY, originZ: local position of the min corner of cell (0,0,0)
    //   ushort quad count
    //   quads, 10 bytes each: byte face, byte x, y, z, byte width, height, ushort RGB565,
    //   ushort normal (see EncodeNormal)
    // Faces are +X, -X, +Y, -Y, +Z, -Z (0 to 5). (x, y, z) is the cell holding the quad's
    // min corner. Width runs along axis U and height along axis V of the face (see Axes).
    // The normal is the face's own for grids, and the smoothed surface's for asteroids, whose
    // stair-stepped faces would otherwise shade as six flat directions.
    public static class Shape
    {
        public const int HeaderSize = 1 + 4 + 12 + 2;
        public const int QuadSize = 10;

        // Octahedral encoding, 6 bits per coordinate (0..62, so 31 is exactly 0, in the high and
        // low byte): within 4 degrees. Coarser steps show: with the sun's weight in the shading,
        // a 17 degree step between neighboring quads made a visible speckle. Finer ones cost
        // quads, fewer neighbors share a normal to merge with.
        public static ushort EncodeNormal(Vector3 n)
        {
            n /= Math.Abs(n.X) + Math.Abs(n.Y) + Math.Abs(n.Z);
            var u = n.X;
            var v = n.Y;
            if (n.Z < 0)
            {
                u = (1 - Math.Abs(n.Y)) * Sign(n.X);
                v = (1 - Math.Abs(n.X)) * Sign(n.Y);
            }
            var iu = (int)Math.Round((u * 0.5f + 0.5f) * 62);
            var iv = (int)Math.Round((v * 0.5f + 0.5f) * 62);
            return (ushort)((MathHelper.Clamp(iu, 0, 62) << 8) | MathHelper.Clamp(iv, 0, 62));
        }

        public static Vector3 DecodeNormal(ushort code)
        {
            var u = (code >> 8) / 62f * 2 - 1;
            var v = (code & 255) / 62f * 2 - 1;
            var n = new Vector3(u, v, 1 - Math.Abs(u) - Math.Abs(v));
            if (n.Z < 0)
            {
                n.X = (1 - Math.Abs(v)) * Sign(u);
                n.Y = (1 - Math.Abs(u)) * Sign(v);
            }
            return Vector3.Normalize(n);
        }

        private static float Sign(float x)
        {
            return x < 0 ? -1f : 1f;
        }

        // The face normal's axis, then the U and V axes of the quad rectangle
        public static void Axes(int face, out int normal, out int u, out int v)
        {
            normal = face >> 1;
            u = (normal + 1) % 3;
            v = (normal + 2) % 3;
        }

        public static ushort ToRgb565(int r, int g, int b)
        {
            return (ushort)(((r >> 3) << 11) | ((g >> 2) << 5) | (b >> 3));
        }

        public static Vector3 FromRgb565(ushort c)
        {
            return new Vector3(((c >> 11) & 31) / 31f, ((c >> 5) & 63) / 63f, (c & 31) / 31f);
        }
    }

    // The shape of a SafeZone impostor: the zone's bubble in its own frame. Encoding:
    //   byte 0 (the shape of a grid or asteroid starts with its level, 2 or more)
    //   byte form: 0 sphere, 1 box
    //   float half extents x, y, z, meters; a sphere's radius three times
    //   byte red, green, blue: the zone's color
    public struct ZoneShape
    {
        public const int Size = 1 + 1 + 12 + 3;

        public bool Box;
        public Vector3 HalfExtents;
        public Color Color;

        public void Write(ByteWriter w)
        {
            w.Byte(0);
            w.Byte((byte)(Box ? 1 : 0));
            w.Float(HalfExtents.X);
            w.Float(HalfExtents.Y);
            w.Float(HalfExtents.Z);
            w.Byte(Color.R);
            w.Byte(Color.G);
            w.Byte(Color.B);
        }

        // Reads what follows the leading 0
        public static ZoneShape Read(ByteReader r)
        {
            var zone = new ZoneShape();
            zone.Box = r.Byte() != 0;
            zone.HalfExtents = new Vector3(r.Float(), r.Float(), r.Float());
            zone.Color = new Color(r.Byte(), r.Byte(), r.Byte());
            return zone;
        }
    }

    // Minimal binary writer, mods have no MemoryStream
    public class ByteWriter
    {
        private byte[] buffer;
        private int length;

        public ByteWriter(int capacity = 256)
        {
            buffer = new byte[capacity];
        }

        public int Length
        {
            get { return length; }
        }

        public void Clear()
        {
            length = 0;
        }

        public byte[] ToArray()
        {
            var result = new byte[length];
            Buffer.BlockCopy(buffer, 0, result, 0, length);
            return result;
        }

        private void Ensure(int size)
        {
            if (length + size <= buffer.Length)
                return;
            var bigger = new byte[Math.Max(buffer.Length * 2, length + size)];
            Buffer.BlockCopy(buffer, 0, bigger, 0, length);
            buffer = bigger;
        }

        public void Byte(byte value)
        {
            Ensure(1);
            buffer[length++] = value;
        }

        // A short ASCII string: byte length, then the characters
        public void Ascii(string value)
        {
            var count = Math.Min(value.Length, 255);
            Byte((byte)count);
            for (var i = 0; i < count; i++)
                Byte((byte)value[i]);
        }

        public void UShort(ushort value)
        {
            Ensure(2);
            buffer[length++] = (byte)value;
            buffer[length++] = (byte)(value >> 8);
        }

        public void Int(int value)
        {
            Ensure(4);
            buffer[length++] = (byte)value;
            buffer[length++] = (byte)(value >> 8);
            buffer[length++] = (byte)(value >> 16);
            buffer[length++] = (byte)(value >> 24);
        }

        public void Long(long value)
        {
            Int((int)value);
            Int((int)(value >> 32));
        }

        public void Float(float value)
        {
            Bytes(BitConverter.GetBytes(value));
        }

        public void Double(double value)
        {
            Long(BitConverter.DoubleToInt64Bits(value));
        }

        public void Bytes(byte[] value)
        {
            Bytes(value, 0, value.Length);
        }

        public void Bytes(byte[] value, int start, int count)
        {
            Ensure(count);
            Buffer.BlockCopy(value, start, buffer, length, count);
            length += count;
        }

        public void ByteAt(int position, byte value)
        {
            buffer[position] = value;
        }

        // Overwrites a ushort written earlier, used for counts known only at the end
        public void UShortAt(int position, ushort value)
        {
            buffer[position] = (byte)value;
            buffer[position + 1] = (byte)(value >> 8);
        }
    }

    public class ByteReader
    {
        private readonly byte[] buffer;
        private int position;

        public ByteReader(byte[] buffer, int position = 0)
        {
            this.buffer = buffer;
            this.position = position;
        }

        public int Remaining
        {
            get { return buffer.Length - position; }
        }

        public int Position
        {
            get { return position; }
        }

        public byte Peek()
        {
            return buffer[position];
        }

        // A copy of bytes read already, from start to the current position
        public byte[] Since(int start)
        {
            var result = new byte[position - start];
            Buffer.BlockCopy(buffer, start, result, 0, result.Length);
            return result;
        }

        public byte Byte()
        {
            return buffer[position++];
        }

        public ushort UShort()
        {
            var value = (ushort)(buffer[position] | (buffer[position + 1] << 8));
            position += 2;
            return value;
        }

        public int Int()
        {
            var value =
                buffer[position]
                | (buffer[position + 1] << 8)
                | (buffer[position + 2] << 16)
                | (buffer[position + 3] << 24);
            position += 4;
            return value;
        }

        public long Long()
        {
            var low = (uint)Int();
            var high = (long)Int();
            return (high << 32) | low;
        }

        public float Float()
        {
            var value = BitConverter.ToSingle(buffer, position);
            position += 4;
            return value;
        }

        public double Double()
        {
            return BitConverter.Int64BitsToDouble(Long());
        }

        public byte[] Bytes(int count)
        {
            var result = new byte[count];
            Buffer.BlockCopy(buffer, position, result, 0, count);
            position += count;
            return result;
        }

        public string Ascii()
        {
            var count = Byte();
            var chars = new char[count];
            for (var i = 0; i < count; i++)
                chars[i] = (char)Byte();
            return new string(chars);
        }
    }
}
