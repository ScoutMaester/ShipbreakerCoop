using System.IO;
using System.Text;
using UnityEngine;

namespace ShipbreakerCoop
{
    internal enum Msg : byte
    {
        // Session
        Hello = 1,          // C->H  int protocol, string build, string name
        Welcome = 2,        // H->C  byte yourIndex, string hostName
        Reject = 3,         // H->C  string reason
        PeerList = 4,       // H->C  byte count, [ulong steamId, byte index, string name]
        Bye = 5,            // any   (leaving)
        Toast = 6,          // H->C  string text (notification)

        // Players
        PlayerState = 10,   // any (unreliable)

        // Ship transfer
        ClientReady = 20,   // C->H  bool ready (in a Free Play bay and wants the host's ship)
        ShipBegin = 21,     // H->C  int transferId, int totalBytes, int rawBytes, int chunkCount, bool full
        ShipChunk = 22,     // H->C  int transferId, int index, bytes
        ShipTable = 23,     // H->C  int transferId, int count, [uint netId, ulong shipMemberId, vec3 pos]
        ShipEnd = 24,       // H->C  int transferId
        ShipCleared = 25,   // H->C  host's ship despawned
        ShipLoaded = 26,    // C->H  int transfer, bool success, string info
        ShipRequestLite = 27, // C->H  int transfer; full snapshot failed to load, ask for generated-only data
        ShipFailed = 28,    // H->C  int transfer, string reason (host gave up on this client)

        // World events
        Split = 30,         // H->C
        CutRequest = 31,    // C->H
        Destroy = 32,       // H->C  ushort count, [uint netId]
        Explode = 33,       // H->C  uint netId
        StingerTick = 34,   // C->H  uint netId, float progress (0..1, 1 = melted)
        StingerGlow = 37,   // H->C (unreliable)  ushort count, [uint netId, float progress]  (melt glow for everyone's stinger)
        Dejoint = 35,       // H->C  uint netId, short keepCount (-1 none), [uint keepId]
        DejointRequest = 36, // C->H  same layout as Dejoint
        GroupQuery = 38,    // C->H  ushort count, [uint netId]: "these are attached differently here; which parts make them up for you?"
        GroupState = 39,    // H->C  ushort count, [uint netId, byte flags, ushort memberCount, [uint memberId]]

        // Shared career (host in a Career shift)
        CareerState = 50,   // H->C  bool career, ushort n, [uint upgradeKey], ushort m, [string guid, string name, float value, float spent], string mainGuid
        CareerSpend = 51,   // C->H  string currencyGuid, float amount, string detail
        CareerDeath = 52,   // C->H  (a friend died: add a clone fee to the host's shift)

        // Switches, door panels, airlock controls
        Interact = 60,      // any   uint netId, uint nameHash, byte ordinal, byte n, [byte breakerOutcome] (C->H, then H->other clients)

        // Physics
        Poses = 40,         // unreliable; H->C (authoritative) or C->H (owned bodies)
        PoseRest = 41,      // reliable; same layout as Poses, objects that just went to sleep / ownership released
    }

    internal static class Channels
    {
        public const int Reliable = 0;
        public const int Unreliable = 1;
    }

    internal static class BinExt
    {
        public static void Write(this BinaryWriter w, Vector3 v)
        {
            w.Write(v.x); w.Write(v.y); w.Write(v.z);
        }

        public static void Write(this BinaryWriter w, Quaternion q)
        {
            w.Write(q.x); w.Write(q.y); w.Write(q.z); w.Write(q.w);
        }

        public static Vector3 ReadVector3(this BinaryReader r)
        {
            return new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        }

        public static Quaternion ReadQuaternion(this BinaryReader r)
        {
            var q = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            float mag = Mathf.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
            if (mag < 1e-6f || float.IsNaN(mag))
            {
                return Quaternion.identity;
            }
            return new Quaternion(q.x / mag, q.y / mag, q.z / mag, q.w / mag);
        }

        public static void WriteStr(this BinaryWriter w, string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s ?? string.Empty);
            if (bytes.Length > 1024)
            {
                System.Array.Resize(ref bytes, 1024);
            }
            w.Write((ushort)bytes.Length);
            w.Write(bytes);
        }

        public static string ReadStr(this BinaryReader r)
        {
            int len = r.ReadUInt16();
            return Encoding.UTF8.GetString(r.ReadBytes(len));
        }
    }

    /// <summary>Small helper for building a message into a reusable buffer.</summary>
    internal sealed class MsgWriter
    {
        private readonly MemoryStream mStream = new MemoryStream(2048);
        public readonly BinaryWriter W;

        public MsgWriter()
        {
            W = new BinaryWriter(mStream);
        }

        public BinaryWriter Begin(Msg type)
        {
            mStream.SetLength(0);
            mStream.Position = 0;
            W.Write((byte)type);
            return W;
        }

        public int Length => (int)mStream.Length;

        public byte[] ToArray()
        {
            W.Flush();
            return mStream.ToArray();
        }
    }
}
