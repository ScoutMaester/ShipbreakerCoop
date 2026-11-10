using System;
using System.Collections.Generic;
using System.IO;
using BBI.Unity.Game;
using HarmonyLib;
using UnityEngine;

namespace ShipbreakerCoop
{
    /// <summary>
    /// Keeps loose pieces moving the same way for everyone. The host streams every awake rigid body;
    /// clients steer their copies toward it. While a client grapples, tethers or shoves something it
    /// "owns" that body and streams it to the host instead, so it feels immediate for them.
    /// </summary>
    internal sealed class PoseSync
    {
        private const byte kFlagRest = 1;
        private const byte kFlagRelease = 2;
        private const byte kFlagKeyframe = 4;
        private const int kKeyframesPerSend = 20;
        private const int kRecordSize = 4 + 1 + 4 + 12 + 16 + 12 + 12;
        private const int kMaxPacket = 1150;

        private const float kSnapDistance = 4f;
        private const float kSnapAngle = 50f;
        private const float kPosGain = 6f;
        private const float kRotGain = 6f;
        private const float kMaxLead = 0.25f;      // how far past the last update a moving body is predicted
        private const float kUnknownHold = 0.75f;  // how long a moving update waits for a piece that isn't here yet

        private sealed class Target
        {
            public float Mass;
            public Vector3 Pos;
            public Quaternion Rot;
            public Vector3 Vel;
            public Vector3 AngVel;
            public float Time;
            public bool Rest;
            public bool Keyframe;
        }

        private struct Rep
        {
            public StructurePart Part;
            public uint Id;
        }

        private struct Record
        {
            public uint Id;
            public byte Flags;
            public float Mass;
            public Vector3 Pos;
            public Quaternion Rot;
            public Vector3 Vel;
            public Vector3 AngVel;
        }

        private sealed class RemoteOwner
        {
            public Peer Peer;
            public float Last;
        }

        private readonly CoopManager mMgr;
        private readonly MsgWriter mW = new MsgWriter();
        private readonly Dictionary<uint, Target> mTargets = new Dictionary<uint, Target>();
        private readonly Dictionary<int, Rep> mRepCache = new Dictionary<int, Rep>();
        private readonly HashSet<int> mAppliedThisStep = new HashSet<int>();
        private readonly List<uint> mRemoveTargets = new List<uint>();
        private readonly List<Record> mRecords = new List<Record>(256);
        private readonly List<Record> mRestRecords = new List<Record>(64);

        // Host
        private readonly List<Rigidbody> mSleepers = new List<Rigidbody>(512);
        private readonly List<Record> mKeyRecords = new List<Record>(kKeyframesPerSend);
        private int mKeyframeCursor;
        private readonly Dictionary<int, bool> mAwake = new Dictionary<int, bool>();
        private readonly Dictionary<int, RemoteOwner> mRemoteOwned = new Dictionary<int, RemoteOwner>();
        private float mNextSend;
        private float mNextAwakeCleanup;
        private static AccessTools.FieldRef<HierarchyProcessor, Dictionary<int, HierarchyParent>> sParents;

        // Client
        private readonly Dictionary<Rigidbody, float> mOwnedUntil = new Dictionary<Rigidbody, float>();
        private readonly List<Rigidbody> mReleased = new List<Rigidbody>();
        private float mNextOwnedSend;
        private GrapplingHook mHook;
        private TetherController mTethers;
        private float mNextFind;
        private static AccessTools.FieldRef<TetherController, List<Tether>> sActiveTethers;

        public PoseSync(CoopManager mgr)
        {
            mMgr = mgr;
        }

        public void Reset()
        {
            mTargets.Clear();
            mRepCache.Clear();
            mAwake.Clear();
            mRemoteOwned.Clear();
            mOwnedUntil.Clear();
            mReleased.Clear();
            mMgr.Groups?.Reset();
        }

        public void OnPeerRemoved(Peer p)
        {
            var drop = new List<int>();
            foreach (KeyValuePair<int, RemoteOwner> kv in mRemoteOwned)
            {
                if (kv.Value.Peer == p)
                {
                    drop.Add(kv.Key);
                }
            }
            foreach (int k in drop)
            {
                mRemoteOwned.Remove(k);
            }
        }

        /// <summary>Host: after a client finishes loading, send where every loose body is right now.</summary>
        public void HostSendFullState(Peer peer)
        {
            HierarchyProcessor hp = HierarchyProcessor.Instance;
            if (hp == null || !NetRegistry.Active)
            {
                return;
            }
            if (sParents == null)
            {
                sParents = AccessTools.FieldRefAccess<HierarchyProcessor, Dictionary<int, HierarchyParent>>("mHierarchyParents");
            }
            Dictionary<int, HierarchyParent> parents = sParents(hp);
            if (parents == null)
            {
                return;
            }
            var records = new List<Record>(parents.Count);
            foreach (HierarchyParent parent in parents.Values)
            {
                if (parent == null || !parent.TryGetRidigbody(out Rigidbody rb) || rb == null || rb.isKinematic)
                {
                    continue;
                }
                if (TryRep(rb, out Rep rep))
                {
                    records.Add(MakeRecord(rb, rep, rb.IsSleeping() ? kFlagRest : (byte)0));
                }
            }
            foreach (byte[] packet in Pack(records, Msg.PoseRest))
            {
                mMgr.SendReliable(peer, packet);
            }
            CoopPlugin.Log.LogInfo($"Sent {records.Count} body positions to {peer.Name}.");
        }

        public void HostOnSnapshot(List<Peer> peers)
        {
            // Make sure the new peers get every awake body on the next send.
            mAwake.Clear();
        }

        // ------------------------------------------------------------------ shared helpers

        private bool TryRep(Rigidbody rb, out Rep rep)
        {
            int key = rb.GetInstanceID();
            if (mRepCache.TryGetValue(key, out rep))
            {
                if (rep.Part != null && rep.Part.transform.parent == rb.transform && NetRegistry.TryGetId(rep.Part, out uint cur) && cur == rep.Id)
                {
                    return true;
                }
                mRepCache.Remove(key);
            }
            Transform t = rb.transform;
            int count = t.childCount;
            for (int i = 0; i < count; i++)
            {
                StructurePart part = t.GetChild(i).GetComponent<StructurePart>();
                if (part != null && NetRegistry.TryGetId(part, out uint id))
                {
                    rep = new Rep { Part = part, Id = id };
                    mRepCache[key] = rep;
                    return true;
                }
            }
            rep = default(Rep);
            return false;
        }

        private static void PartPoseFromBody(Rigidbody rb, Transform part, out Vector3 pos, out Quaternion rot)
        {
            Transform bt = rb.transform;
            Quaternion inv = Quaternion.Inverse(bt.rotation);
            Vector3 relPos = inv * (part.position - bt.position);
            Quaternion relRot = inv * part.rotation;
            rot = rb.rotation * relRot;
            pos = rb.position + rb.rotation * relPos;
        }

        private static Record MakeRecord(Rigidbody rb, Rep rep, byte flags)
        {
            PartPoseFromBody(rb, rep.Part.transform, out Vector3 pos, out Quaternion rot);
            return new Record
            {
                Id = rep.Id,
                Flags = flags,
                Mass = rb.mass,
                Pos = pos,
                Rot = rot,
                Vel = rb.isKinematic ? Vector3.zero : rb.velocity,
                AngVel = rb.isKinematic ? Vector3.zero : rb.angularVelocity
            };
        }

        private List<byte[]> Pack(List<Record> records, Msg type)
        {
            var packets = new List<byte[]>();
            int perPacket = (kMaxPacket - 7) / kRecordSize;
            for (int start = 0; start < records.Count; start += perPacket)
            {
                int n = Math.Min(perPacket, records.Count - start);
                BinaryWriter w = mW.Begin(type);
                w.Write(Time.unscaledTime);
                w.Write((ushort)n);
                for (int i = start; i < start + n; i++)
                {
                    Record rec = records[i];
                    w.Write(rec.Id);
                    w.Write(rec.Flags);
                    w.Write(rec.Mass);
                    w.Write(rec.Pos);
                    w.Write(rec.Rot);
                    w.Write(rec.Vel);
                    w.Write(rec.AngVel);
                }
                packets.Add(mW.ToArray());
            }
            return packets;
        }

        // ------------------------------------------------------------------ tick

        public void Tick()
        {
            if (!NetRegistry.Active)
            {
                return;
            }
            if (mMgr.IsHost)
            {
                HostTick();
            }
            else if (CoopManager.ClientSynced)
            {
                ClientTick();
            }
        }

        private void HostTick()
        {
            float now = Time.unscaledTime;
            if (now < mNextSend || !CoopManager.HostWithWorldPeers)
            {
                return;
            }
            mNextSend = now + 1f / Mathf.Max(5f, CoopPlugin.PoseSendRate.Value);
            HierarchyProcessor hp = HierarchyProcessor.Instance;
            if (hp == null)
            {
                return;
            }
            if (sParents == null)
            {
                sParents = AccessTools.FieldRefAccess<HierarchyProcessor, Dictionary<int, HierarchyParent>>("mHierarchyParents");
            }
            Dictionary<int, HierarchyParent> parents = sParents(hp);
            if (parents == null)
            {
                return;
            }
            mRecords.Clear();
            mRestRecords.Clear();
            mSleepers.Clear();
            foreach (HierarchyParent parent in parents.Values)
            {
                if (parent == null || !parent.TryGetRidigbody(out Rigidbody rb) || rb == null)
                {
                    continue;
                }
                int key = rb.GetInstanceID();
                if (mRemoteOwned.TryGetValue(key, out RemoteOwner owner))
                {
                    if (now - owner.Last < 0.6f)
                    {
                        mAwake[key] = true;
                        continue;
                    }
                    mRemoteOwned.Remove(key);
                }
                bool awake = !rb.isKinematic && !rb.IsSleeping();
                mAwake.TryGetValue(key, out bool wasAwake);
                if (awake)
                {
                    if (TryRep(rb, out Rep rep))
                    {
                        mRecords.Add(MakeRecord(rb, rep, 0));
                    }
                    mAwake[key] = true;
                }
                else
                {
                    if (wasAwake)
                    {
                        if (TryRep(rb, out Rep rep))
                        {
                            mRestRecords.Add(MakeRecord(rb, rep, kFlagRest));
                        }
                        mAwake[key] = false;
                    }
                    else if (!rb.isKinematic)
                    {
                        mSleepers.Add(rb);
                    }
                }
            }
            // Slowly cycle through everything that is at rest so pieces that drifted on a client get put back.
            mKeyRecords.Clear();
            if (mSleepers.Count > 0)
            {
                int n = Math.Min(kKeyframesPerSend, mSleepers.Count);
                for (int k = 0; k < n; k++)
                {
                    Rigidbody rb = mSleepers[(mKeyframeCursor + k) % mSleepers.Count];
                    if (TryRep(rb, out Rep rep))
                    {
                        mKeyRecords.Add(MakeRecord(rb, rep, (byte)(kFlagRest | kFlagKeyframe)));
                    }
                }
                mKeyframeCursor = (mKeyframeCursor + n) % Math.Max(1, mSleepers.Count);
                foreach (byte[] packet in Pack(mKeyRecords, Msg.Poses))
                {
                    mMgr.BroadcastWorld(packet, false);
                }
            }
            if (mRecords.Count > 0)
            {
                foreach (byte[] packet in Pack(mRecords, Msg.Poses))
                {
                    mMgr.BroadcastWorld(packet, false);
                }
            }
            if (mRestRecords.Count > 0)
            {
                foreach (byte[] packet in Pack(mRestRecords, Msg.PoseRest))
                {
                    mMgr.BroadcastWorld(packet, true);
                }
            }
            if (now > mNextAwakeCleanup)
            {
                mNextAwakeCleanup = now + 20f;
                if (mAwake.Count > parents.Count * 2 + 256)
                {
                    mAwake.Clear();
                }
                if (mRepCache.Count > parents.Count * 2 + 256)
                {
                    mRepCache.Clear();
                }
            }
        }

        private void ClientTick()
        {
            float now = Time.unscaledTime;
            if (now >= mNextFind)
            {
                mNextFind = now + 2f;
                if (mHook == null)
                {
                    mHook = UnityEngine.Object.FindObjectOfType<GrapplingHook>();
                }
                if (mTethers == null)
                {
                    mTethers = UnityEngine.Object.FindObjectOfType<TetherController>();
                }
            }
            if (mHook != null && mHook.GrappledRigidbody != null)
            {
                Claim(mHook.GrappledRigidbody, 0.75f);
            }
            if (mTethers != null)
            {
                if (sActiveTethers == null)
                {
                    sActiveTethers = AccessTools.FieldRefAccess<TetherController, List<Tether>>("mActiveTethers");
                }
                List<Tether> tethers = sActiveTethers(mTethers);
                if (tethers != null)
                {
                    foreach (Tether t in tethers)
                    {
                        if (t == null)
                        {
                            continue;
                        }
                        Claim(t.StartAnchor, 0.75f);
                        Claim(t.EndAnchor, 0.75f);
                    }
                }
            }

            mReleased.Clear();
            foreach (KeyValuePair<Rigidbody, float> kv in mOwnedUntil)
            {
                if (kv.Key == null || now > kv.Value)
                {
                    mReleased.Add(kv.Key);
                }
            }
            if (mReleased.Count > 0)
            {
                mRestRecords.Clear();
                foreach (Rigidbody rb in mReleased)
                {
                    mOwnedUntil.Remove(rb);
                    if (rb != null && TryRep(rb, out Rep rep))
                    {
                        mRestRecords.Add(MakeRecord(rb, rep, kFlagRelease));
                    }
                }
                foreach (byte[] packet in Pack(mRestRecords, Msg.PoseRest))
                {
                    mMgr.SendToHost(packet, true);
                }
            }

            if (mOwnedUntil.Count > 0 && now >= mNextOwnedSend)
            {
                mNextOwnedSend = now + 0.05f;
                mRecords.Clear();
                foreach (KeyValuePair<Rigidbody, float> kv in mOwnedUntil)
                {
                    if (kv.Key != null && TryRep(kv.Key, out Rep rep))
                    {
                        mRecords.Add(MakeRecord(kv.Key, rep, 0));
                    }
                }
                foreach (byte[] packet in Pack(mRecords, Msg.Poses))
                {
                    mMgr.SendToHost(packet, false);
                }
                SyncStats.Add("ownedPosesOut", mRecords.Count);
            }
        }

        /// <summary>Client: take temporary authority over a body we are interacting with.</summary>
        public void Claim(Rigidbody rb, float seconds)
        {
            if (rb == null || rb.isKinematic || !CoopManager.ClientSynced)
            {
                return;
            }
            if (!TryRep(rb, out _))
            {
                return;
            }
            float until = Time.unscaledTime + seconds;
            if (!mOwnedUntil.TryGetValue(rb, out float cur) || cur < until)
            {
                mOwnedUntil[rb] = until;
            }
        }

        // ------------------------------------------------------------------ receiving

        public void OnPoses(Peer from, bool rest, BinaryReader r, byte[] buffer, int length)
        {
            if (!NetRegistry.Active)
            {
                return;
            }
            if (mMgr.IsClient && !CoopManager.ClientSynced)
            {
                return;
            }
            if (mMgr.IsHost && !from.InWorldStream)
            {
                return;
            }
            r.ReadSingle(); // sender time (unused for now)
            int n = r.ReadUInt16();
            float now = Time.unscaledTime;
            for (int i = 0; i < n; i++)
            {
                uint id = r.ReadUInt32();
                byte flags = r.ReadByte();
                float mass = r.ReadSingle();
                Vector3 pos = r.ReadVector3();
                Quaternion rot = r.ReadQuaternion();
                Vector3 vel = r.ReadVector3();
                Vector3 ang = r.ReadVector3();
                if (mMgr.IsHost && NetRegistry.TryGetPart(id, out StructurePart part))
                {
                    Rigidbody rb = GameInfo.BodyOf(part);
                    if (rb != null)
                    {
                        int key = rb.GetInstanceID();
                        if ((flags & kFlagRelease) != 0)
                        {
                            mRemoteOwned.Remove(key);
                        }
                        else
                        {
                            if (!mRemoteOwned.TryGetValue(key, out RemoteOwner o))
                            {
                                o = new RemoteOwner();
                                mRemoteOwned[key] = o;
                            }
                            o.Peer = from;
                            o.Last = now;
                        }
                    }
                }
                if (!mTargets.TryGetValue(id, out Target t))
                {
                    t = new Target();
                    mTargets[id] = t;
                }
                t.Mass = mass;
                t.Pos = pos;
                t.Rot = rot;
                t.Vel = vel;
                t.AngVel = ang;
                t.Time = now;
                t.Rest = (flags & kFlagRest) != 0;
                t.Keyframe = (flags & kFlagKeyframe) != 0;
            }
            if (mMgr.IsHost)
            {
                // Relay a client's owned bodies to everyone else as-is.
                var copy = new byte[length];
                Buffer.BlockCopy(buffer, 0, copy, 0, length);
                if (rest)
                {
                    copy[0] = (byte)Msg.PoseRest;
                }
                mMgr.BroadcastWorld(copy, rest, from);
            }
        }

        // ------------------------------------------------------------------ applying (FixedUpdate)

        public void FixedTick()
        {
            if (mTargets.Count == 0 || !NetRegistry.Active)
            {
                return;
            }
            if (mMgr.IsClient && !CoopManager.ClientSynced)
            {
                return;
            }
            float now = Time.unscaledTime;
            float dt = Time.fixedDeltaTime;
            mAppliedThisStep.Clear();
            mRemoveTargets.Clear();
            foreach (KeyValuePair<uint, Target> kv in mTargets)
            {
                Target t = kv.Value;
                float age = now - t.Time;
                if (!NetRegistry.TryGetPart(kv.Key, out StructurePart part))
                {
                    // The piece may not exist yet (its split runs next physics step); keep it a little while.
                    if (age > (t.Rest ? 3f : kUnknownHold))
                    {
                        mRemoveTargets.Add(kv.Key);
                        SyncStats.Add("poseUnknownPart");
                    }
                    continue;
                }
                if (!t.Rest && age > kMaxLead)
                {
                    // No newer update, and we don't predict further ahead than this. Stop steering and let
                    // our own physics carry the body on at the speed it has. Steering on toward the old
                    // spot pulled it back: whatever a friend threw or let go of braked to a crawl on the
                    // host within half a second of them releasing it, for everyone.
                    mRemoveTargets.Add(kv.Key);
                    SyncStats.Add("poseCoast");
                    continue;
                }
                Rigidbody rb = GameInfo.BodyOf(part);
                if (rb == null)
                {
                    mRemoveTargets.Add(kv.Key);
                    continue;
                }
                int key = rb.GetInstanceID();
                if (mMgr.IsClient && mOwnedUntil.ContainsKey(rb))
                {
                    continue; // we are driving this one
                }
                if (!mAppliedThisStep.Add(key))
                {
                    continue;
                }
                if (Apply(kv.Key, rb, part.transform, t, age, dt))
                {
                    mRemoveTargets.Add(kv.Key);
                }
            }
            foreach (uint id in mRemoveTargets)
            {
                mTargets.Remove(id);
            }
        }

        /// <summary>Steer one body toward a target. Returns true when the target is finished.</summary>
        private bool Apply(uint id, Rigidbody rb, Transform part, Target t, float age, float dt)
        {
            // Never drag a kinematic body (that is the main hull); and if our body is a very different mass,
            // the pieces are joined differently here, so moving it would move the wrong things.
            if (rb.isKinematic)
            {
                // Here the piece is still part of the fixed hull, so the sender has it loose and we don't.
                SyncStats.Add(t.Keyframe ? "keyframeOnFixedHull" : "poseOnFixedHull");
                if (mMgr.IsClient)
                {
                    mMgr.Groups.Report(id, true, t.Rest || t.Keyframe);
                }
                return true;
            }
            if (t.Mass > 0f && rb.mass > 0f)
            {
                float ratio = rb.mass / t.Mass;
                if (ratio > 2.5f || ratio < 0.4f)
                {
                    SyncStats.Add("poseMassMismatch");
                    if (mMgr.IsClient)
                    {
                        mMgr.Groups.Report(id, false, t.Rest || t.Keyframe);
                    }
                    return t.Rest;
                }
            }
            float lead = t.Rest ? 0f : Mathf.Min(age, kMaxLead);
            Vector3 partPos = t.Pos + t.Vel * lead;
            Quaternion partRot = t.Rot;
            float angSpeed = t.AngVel.magnitude;
            if (lead > 0f && angSpeed > 1e-4f)
            {
                partRot = Quaternion.AngleAxis(angSpeed * lead * Mathf.Rad2Deg, t.AngVel / angSpeed) * partRot;
            }

            Transform bt = rb.transform;
            Quaternion inv = Quaternion.Inverse(bt.rotation);
            Vector3 relPos = inv * (part.position - bt.position);
            Quaternion relRot = inv * part.rotation;
            Quaternion bodyRot = partRot * Quaternion.Inverse(relRot);
            Vector3 bodyPos = partPos - bodyRot * relPos;

            Vector3 err = bodyPos - rb.position;
            Quaternion dq = bodyRot * Quaternion.Inverse(rb.rotation);
            dq.ToAngleAxis(out float angle, out Vector3 axis);
            if (angle > 180f)
            {
                angle -= 360f;
            }
            if (float.IsNaN(axis.x) || float.IsInfinity(axis.x))
            {
                axis = Vector3.up;
                angle = 0f;
            }

            if (t.Keyframe && err.magnitude < 0.1f && Mathf.Abs(angle) < 3f)
            {
                return true; // close enough; leave it alone
            }
            if (t.Keyframe)
            {
                SyncStats.Add("keyframeCorrections");
            }
            if (err.magnitude > kSnapDistance || Mathf.Abs(angle) > kSnapAngle || (t.Rest && age > 2f))
            {
                SyncStats.Add("poseSnaps");
                rb.position = bodyPos;
                rb.rotation = bodyRot;
                rb.velocity = t.Rest ? Vector3.zero : t.Vel;
                rb.angularVelocity = t.Rest ? Vector3.zero : t.AngVel;
                if (t.Rest)
                {
                    rb.Sleep();
                    return true;
                }
                return false;
            }

            if (t.Rest)
            {
                if (err.magnitude < 0.02f && Mathf.Abs(angle) < 1f)
                {
                    rb.position = bodyPos;
                    rb.rotation = bodyRot;
                    rb.velocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                    rb.Sleep();
                    return true;
                }
                rb.velocity = err * kPosGain;
                rb.angularVelocity = axis * (angle * Mathf.Deg2Rad * kRotGain);
                return false;
            }

            rb.velocity = t.Vel + err * kPosGain;
            rb.angularVelocity = t.AngVel + axis * (angle * Mathf.Deg2Rad * kRotGain);
            return false;
        }
    }
}
