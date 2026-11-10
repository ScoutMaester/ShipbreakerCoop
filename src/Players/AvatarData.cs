using System;
using System.IO;
using System.IO.Compression;

namespace ShipbreakerCoop
{
    /// <summary>
    /// The astronaut mesh, embedded in the mod's DLL in the mod's own packed format (a small header, then
    /// deflate-compressed vertex and triangle arrays scrambled with a fixed keystream). The model is licensed
    /// for use inside products only, so the mod never writes it out as a model file, and the data is not part
    /// of the public source. Decoding only produces vertex, normal and index arrays for a Unity mesh.
    /// Pure C# (no Unity calls) so it can run on a worker thread and be tested outside the game.
    /// </summary>
    internal sealed class AvatarData
    {
        public const string ResourceName = "ShipbreakerCoop.Avatar.bin";

        // Material slots, in the order they are stored.
        public const int SlotVisor = 0;
        public const int SlotVisorRing = 1;
        public const int SlotSuit = 2;
        public const int SlotAccent = 3;
        public const int SlotCuffs = 4;
        public const int SlotHoses = 5;

        public int VertexCount;
        public float[] Positions; // xyz, avatar space (origin = the player's eyes, +Z = where they look)
        public float[] Normals;   // xyz
        public int[][] Triangles; // per material slot
        public float[] Muzzle;    // where tool beams start (the right hand)

        public static AvatarData Decode(byte[] blob)
        {
            if (blob == null || blob.Length < 8 || blob[0] != 'S' || blob[1] != 'C' || blob[2] != 'A' || blob[3] != '1')
            {
                throw new InvalidDataException("bad avatar data");
            }
            int rawLength = BitConverter.ToInt32(blob, 4);
            if (rawLength <= 0 || rawLength > 16 * 1024 * 1024)
            {
                throw new InvalidDataException("bad avatar data length");
            }
            var packed = new byte[blob.Length - 8];
            uint key = 0x5EED1E55;
            for (int i = 0; i < packed.Length; i++)
            {
                key = unchecked(key * 1664525u + 1013904223u);
                packed[i] = (byte)(blob[8 + i] ^ (byte)(key >> 24));
            }
            var raw = new byte[rawLength];
            using (var ms = new MemoryStream(packed))
            using (var z = new DeflateStream(ms, CompressionMode.Decompress))
            {
                int read = 0;
                while (read < rawLength)
                {
                    int n = z.Read(raw, read, rawLength - read);
                    if (n <= 0)
                    {
                        break;
                    }
                    read += n;
                }
                if (read != rawLength)
                {
                    throw new InvalidDataException("truncated avatar data");
                }
            }

            using (var r = new BinaryReader(new MemoryStream(raw)))
            {
                if (r.ReadUInt32() != 0x56414353u) // "SCAV"
                {
                    throw new InvalidDataException("bad avatar mesh header");
                }
                if (r.ReadInt32() != 1)
                {
                    throw new InvalidDataException("unsupported avatar mesh version");
                }
                var d = new AvatarData();
                int nv = r.ReadInt32();
                int slots = r.ReadInt32();
                if (nv <= 0 || nv > 65535 || slots <= 0 || slots > 16)
                {
                    throw new InvalidDataException("bad avatar mesh sizes");
                }
                d.VertexCount = nv;
                d.Positions = new float[nv * 3];
                for (int i = 0; i < nv * 3; i++)
                {
                    d.Positions[i] = r.ReadSingle();
                }
                d.Normals = new float[nv * 3];
                for (int i = 0; i < nv; i++)
                {
                    float x = r.ReadSByte() / 127f;
                    float y = r.ReadSByte() / 127f;
                    float zc = r.ReadSByte() / 127f;
                    float l = (float)Math.Sqrt(x * x + y * y + zc * zc);
                    if (l < 1e-6f)
                    {
                        l = 1f;
                    }
                    d.Normals[i * 3] = x / l;
                    d.Normals[i * 3 + 1] = y / l;
                    d.Normals[i * 3 + 2] = zc / l;
                }
                d.Triangles = new int[slots][];
                for (int s = 0; s < slots; s++)
                {
                    int count = r.ReadInt32();
                    if (count < 0 || count % 3 != 0 || count > 3 * 200000)
                    {
                        throw new InvalidDataException("bad avatar index count");
                    }
                    var tris = new int[count];
                    for (int i = 0; i < count; i++)
                    {
                        int v = r.ReadUInt16();
                        if (v >= nv)
                        {
                            throw new InvalidDataException("bad avatar index");
                        }
                        tris[i] = v;
                    }
                    d.Triangles[s] = tris;
                }
                d.Muzzle = new[] { r.ReadSingle(), r.ReadSingle(), r.ReadSingle() };
                return d;
            }
        }
    }
}
