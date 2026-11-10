using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BBI.Unity;
using BBI.Unity.Game;
using HarmonyLib;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;

namespace ShipbreakerCoop
{
    /// <summary>
    /// Replicates the things that change the ship's structure: splits (every cut, demo charge and
    /// shatter ends up as one), joint breaks, destruction, explosions and the stinger.
    /// The host is authoritative; clients forward their own actions and apply what the host sends,
    /// in order, from inside the game's own split-processing step.
    /// </summary>
    internal sealed class EventSync
    {
        private sealed class PendingSplit
        {
            public uint OldId;
            public StructurePart Part;
            public uint[] NewIds;
            public Vector3[] Centers;
            public float Time;
        }

        private const int kSplitsPerStep = 15; // HierarchyProcessor.HandleQueuedSplits processes at most this many per call

        private readonly CoopManager mMgr;
        private readonly MsgWriter mW = new MsgWriter();

        // Client
        private readonly Queue<byte[]> mInbox = new Queue<byte[]>();
        private readonly Dictionary<int, PendingSplit> mPendingByInstance = new Dictionary<int, PendingSplit>();
        private readonly Dictionary<uint, float> mStingerProgress = new Dictionary<uint, float>();
        private readonly Dictionary<uint, uint> mSentDejoints = new Dictionary<uint, uint>();
        private float mNextStingerSend;
        private int mInjectFrame = -1;


        // Host
        private sealed class RemoteStinger
        {
            public float Fraction;
            public float Until;
        }

        private readonly Dictionary<uint, RemoteStinger> mRemoteStingers = new Dictionary<uint, RemoteStinger>();
        private readonly Dictionary<uint, float> mHostOwnGlow = new Dictionary<uint, float>();
        private float mNextGlowSend;

        // Client: melt glow for other players' stingers
        private sealed class Glow
        {
            public float Fraction;
            public float Until;
        }

        private readonly Dictionary<uint, Glow> mGlow = new Dictionary<uint, Glow>();
        private readonly List<uint> mGlowKeys = new List<uint>();
        private uint mOwnStingerId;
        private float mOwnStingerTime = -10f;
        private readonly List<uint> mStingerKeys = new List<uint>();
        private readonly List<uint> mDestroyed = new List<uint>();
        private readonly HashSet<uint> mExplodedSent = new HashSet<uint>();
        private EntityQuery mExplodingQuery;
        private World mExplodingQueryWorld;
        private float mNextDestroyPoll;
        private float mNextClientPrune;

        // Reflection into HierarchyProcessor
        private static FieldInfo sQueuedSplitBuffer;
        private static FieldInfo sFollowThroughBuffer;
        private static FieldInfo sLastFrame;
        private static FieldInfo sNextIndex;
        private static ConstructorInfo sQueuedSplitCtor;
        private static bool sReflectionFailed;

        /// <summary>&gt;0 while the local player's own tool is producing a split (cutter, demo charge).</summary>
        public static int LocalActionDepth;

        /// <summary>True while the client is applying a joint break the host sent (so our gate lets it through).</summary>
        public static bool ApplyingNetworkDejoint;

        /// <summary>BreakableJointComponent.ForceAppliedBy while a joint force is being applied, else -1.</summary>
        public static int BreakSource = -1;

        public EventSync(CoopManager mgr)
        {
            mMgr = mgr;
        }

        public void RegisterGameHandlers()
        {
            Main.EventSystem.AddHandler(new Carbon.Core.Events.EventHandler<HierarchySplitCompleteEvent>(OnSplitComplete));
        }

        public void Reset()
        {
            mInbox.Clear();
            mPendingByInstance.Clear();
            mStingerProgress.Clear();
            mSentDejoints.Clear();
            mRemoteStingers.Clear();
            mHostOwnGlow.Clear();
            mGlow.Clear();
            mDestroyed.Clear();
            mExplodedSent.Clear();
        }

        public void Tick()
        {
            if (mMgr.IsHost && NetRegistry.Active)
            {
                HostTick();
            }
            else if (CoopManager.ClientSynced)
            {
                ClientTick();
            }
        }

        // ================================================================== shared: split completion

        private void OnSplitComplete(HierarchySplitCompleteEvent ev)
        {
            try
            {
                StructurePart old = ev.OldPart;
                if (old == null || ev.NewParts == null || ev.NewParts.Length == 0 || ev.SplitInfo.Planes == null)
                {
                    return;
                }
                if (mMgr.IsHost && NetRegistry.Active)
                {
                    HostOnSplitComplete(old, ev.NewParts, ev.SplitInfo);
                }
                else if (CoopManager.ClientSynced)
                {
                    ClientOnSplitComplete(old, ev.NewParts);
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("Split sync error: " + ex);
            }
        }

        private static Vector3 FragmentCenterIn(Transform frame, StructurePart part)
        {
            if (part == null)
            {
                return Vector3.zero;
            }
            Vector3 world = part.transform.position;
            MeshFilter mf = part.GetComponent<MeshFilter>();
            if (mf != null && mf.sharedMesh != null)
            {
                world = part.transform.TransformPoint(mf.sharedMesh.bounds.center);
            }
            else
            {
                Renderer rend = part.GetComponentInChildren<Renderer>();
                if (rend != null)
                {
                    world = rend.bounds.center;
                }
            }
            return frame.InverseTransformPoint(world);
        }

        // ================================================================== host

        private void HostOnSplitComplete(StructurePart old, StructurePart[] newParts, SplitInfo info)
        {
            if (!NetRegistry.TryGetId(old, out uint oldId))
            {
                return; // not a tracked ship part (e.g. a demo charge)
            }
            Transform frame = old.transform;
            SplitData data = SplitData.FromWorld(info, frame);
            var ids = new uint[newParts.Length];
            var centers = new Vector3[newParts.Length];
            for (int i = 0; i < newParts.Length; i++)
            {
                StructurePart np = newParts[i];
                if (np == null)
                {
                    continue;
                }
                ids[i] = NetRegistry.NewId();
                NetRegistry.Assign(np, ids[i]);
                centers[i] = FragmentCenterIn(frame, np);
            }
            NetRegistry.Retire(old);
            if (!CoopManager.HostWithWorldPeers)
            {
                return;
            }
            var w = mW.Begin(Msg.Split);
            w.Write(oldId);
            data.Write(w);
            w.Write((byte)ids.Length);
            for (int i = 0; i < ids.Length; i++)
            {
                w.Write(ids[i]);
                w.Write(centers[i]);
            }
            mMgr.BroadcastWorld(mW.ToArray(), true);
            CoopPlugin.Verbose($"Split #{oldId} -> {ids.Length} pieces");
        }

        /// <summary>Postfix on HierarchyProcessor.OnRemoveHierarchyJoints (host): tell clients a part came loose.</summary>
        public void HostOnJointsRemoved(RemoveHierarchyJointsEvent ev)
        {
            if (!mMgr.IsHost || !NetRegistry.Active || !CoopManager.HostWithWorldPeers || ev == null)
            {
                return;
            }
            if (!NetRegistry.TryGetId(ev.RemoveJointsFor, out uint id))
            {
                return;
            }
            if (!TryCollectKeepIds(ev.KeepJointsWith, out List<uint> keep))
            {
                SyncStats.Add("dejointUnsendable");
                CoopPlugin.Verbose($"Joint change on #{id} involves a part without a network id; not sent.");
                return;
            }
            // The game re-posts this every frame for a piece that's being pulled even after it is loose;
            // only send a change once.
            uint sig = KeepSignature(keep);
            if (mSentDejoints.TryGetValue(id, out uint prev) && prev == sig)
            {
                return;
            }
            mSentDejoints[id] = sig;
            var w = mW.Begin(Msg.Dejoint);
            w.Write(id);
            WriteKeepIds(w, keep);
            mMgr.BroadcastWorld(mW.ToArray(), true);
            SyncStats.Add("dejointSent");
            CoopPlugin.Verbose($"Joints removed on #{id}");
        }

        /// <summary>
        /// Converts a keep list to net ids (null = "remove every joint"). Returns false if a shared ship part in it has no id.
        /// </summary>
        private static bool TryCollectKeepIds(NativeList<Entity> keep, out List<uint> ids)
        {
            ids = null;
            if (!keep.IsCreated || keep.Length == 0)
            {
                return true;
            }
            EntityManager em = GameInfo.EM;
            ids = new List<uint>(keep.Length);
            for (int i = 0; i < keep.Length; i++)
            {
                StructurePart p = GameInfo.PartOfEntity(keep[i]);
                if (p == null)
                {
                    continue;
                }
                if (NetRegistry.TryGetId(p, out uint kid))
                {
                    ids.Add(kid);
                    continue;
                }
                if (NetRegistry.IsShipPart(em, p, out _))
                {
                    return false;
                }
            }
            ids.Sort();
            return true;
        }

        private static void WriteKeepIds(BinaryWriter w, List<uint> ids)
        {
            if (ids == null)
            {
                w.Write((short)-1);
                return;
            }
            w.Write((short)ids.Count);
            foreach (uint kid in ids)
            {
                w.Write(kid);
            }
        }

        private static uint KeepSignature(List<uint> ids)
        {
            if (ids == null)
            {
                return 0xFFFFFFFFu;
            }
            uint h = 2166136261u;
            foreach (uint id in ids)
            {
                h = (h ^ id) * 16777619u;
            }
            return h ^ (uint)ids.Count;
        }

        private void HostTick()
        {
            float now = Time.unscaledTime;
            if (CoopManager.HostWithWorldPeers)
            {
                PollExploding(); // before the destroy check, so a part's explosion goes out before its removal
            }
            if (now >= mNextDestroyPoll)
            {
                mNextDestroyPoll = now + 0.2f;
                mDestroyed.Clear();
                NetRegistry.CollectDestroyed(mDestroyed);
                if (mDestroyed.Count > 0 && CoopManager.HostWithWorldPeers)
                {
                    for (int start = 0; start < mDestroyed.Count; start += 250)
                    {
                        int n = Math.Min(250, mDestroyed.Count - start);
                        var w = mW.Begin(Msg.Destroy);
                        w.Write((ushort)n);
                        for (int i = start; i < start + n; i++)
                        {
                            w.Write(mDestroyed[i]);
                        }
                        mMgr.BroadcastWorld(mW.ToArray(), true);
                    }
                    CoopPlugin.Verbose($"Destroyed {mDestroyed.Count} parts");
                }
                if (mExplodedSent.Count > 512)
                {
                    mExplodedSent.Clear();
                }
            }
            if (mRemoteStingers.Count > 0)
            {
                HostApplyRemoteStingers();
            }
            if (now >= mNextGlowSend && (mRemoteStingers.Count > 0 || mHostOwnGlow.Count > 0) && CoopManager.HostWithWorldPeers)
            {
                mNextGlowSend = now + 0.1f;
                var w = mW.Begin(Msg.StingerGlow);
                int count = mRemoteStingers.Count + mHostOwnGlow.Count;
                w.Write((ushort)count);
                foreach (KeyValuePair<uint, RemoteStinger> kv in mRemoteStingers)
                {
                    w.Write(kv.Key);
                    w.Write(kv.Value.Fraction);
                }
                foreach (KeyValuePair<uint, float> kv in mHostOwnGlow)
                {
                    w.Write(kv.Key);
                    w.Write(kv.Value);
                }
                mHostOwnGlow.Clear();
                mMgr.BroadcastWorld(mW.ToArray(), false);
            }
        }

        /// <summary>Called from the patch on ElementalUtils.MarkGroupAsExploding, and from PollExploding.</summary>
        public bool HostOnExploding(Entity partEntity)
        {
            if (!mMgr.IsHost || !NetRegistry.Active || !CoopManager.HostWithWorldPeers)
            {
                return false;
            }
            StructurePart part = GameInfo.PartOfEntity(partEntity);
            if (part == null || !NetRegistry.TryGetId(part, out uint id) || !mExplodedSent.Add(id))
            {
                return false;
            }
            var w = mW.Begin(Msg.Explode);
            w.Write(id);
            mMgr.BroadcastWorld(mW.ToArray(), true);
            CoopPlugin.Verbose($"Explosion started on #{id}");
            return true;
        }

        /// <summary>
        /// Backstop for the hook on ElementalUtils.MarkGroupAsExploding, which some PCs can't apply: look for parts
        /// whose countdown has started and send them (HostOnExploding skips any already sent).
        /// </summary>
        private void PollExploding()
        {
            if (!GameInfo.HasWorld)
            {
                return;
            }
            try
            {
                World world = World.DefaultGameObjectInjectionWorld;
                if (mExplodingQueryWorld != world)
                {
                    mExplodingQuery = world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<ExplodingComponent>());
                    mExplodingQueryWorld = world; // owned by that world; it goes away with it
                }
                if (mExplodingQuery.CalculateEntityCount() == 0)
                {
                    return;
                }
                using (NativeArray<Entity> exploding = mExplodingQuery.ToEntityArray(Allocator.TempJob))
                {
                    for (int i = 0; i < exploding.Length && i < 256; i++)
                    {
                        if (HostOnExploding(exploding[i]))
                        {
                            SyncStats.Add("explodeFromPoll");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Verbose("PollExploding: " + ex.Message);
            }
        }

        public void HostOnClientAction(Msg type, Peer peer, BinaryReader r)
        {
            if (!NetRegistry.Active)
            {
                return;
            }
            switch (type)
            {
                case Msg.CutRequest:
                {
                    uint id = r.ReadUInt32();
                    SplitData data = SplitData.Read(r);
                    if (!NetRegistry.TryGetPart(id, out StructurePart part))
                    {
                        CoopPlugin.Verbose($"{peer.Name} cut #{id}, which no longer exists.");
                        return;
                    }
                    SplitInfo info = data.ToWorld(part.transform);
                    Main.EventSystem.Post(RequestHierarchySplitEvent.GetEvent(part, info));
                    CoopPlugin.Verbose($"{peer.Name} cut #{id}");
                    break;
                }
                case Msg.DejointRequest:
                {
                    uint id = r.ReadUInt32();
                    List<uint> keep = ReadKeepList(r);
                    if (NetRegistry.TryGetPart(id, out StructurePart part))
                    {
                        PostDejoint(part, keep);
                        CoopPlugin.Verbose($"{peer.Name} broke joints on #{id}");
                    }
                    break;
                }
                case Msg.StingerTick:
                {
                    uint id = r.ReadUInt32();
                    float fraction = Mathf.Clamp01(r.ReadSingle());
                    if (!mRemoteStingers.TryGetValue(id, out RemoteStinger rs))
                    {
                        rs = new RemoteStinger();
                        mRemoteStingers[id] = rs;
                    }
                    rs.Fraction = fraction;
                    rs.Until = Time.unscaledTime + 0.35f;
                    SyncStats.Add("stingerTicksIn");
                    break;
                }
            }
        }

        private void HostApplyRemoteStingers()
        {
            mStingerKeys.Clear();
            mStingerKeys.AddRange(mRemoteStingers.Keys);
            float now = Time.unscaledTime;
            foreach (uint id in mStingerKeys)
            {
                RemoteStinger rs = mRemoteStingers[id];
                if (now > rs.Until || !NetRegistry.TryGetPart(id, out StructurePart part))
                {
                    mRemoteStingers.Remove(id);
                    continue;
                }
                ApplyStingerProgress(part, rs.Fraction);
                if (rs.Fraction >= 1f)
                {
                    mRemoteStingers.Remove(id); // melted: the game finishes it from here
                    SyncStats.Add("stingerMelts");
                }
            }
        }

        private static bool TryGetStingerEntity(StructurePart part, out EntityManager em, out Entity entity)
        {
            em = default(EntityManager);
            entity = Entity.Null;
            if (part == null || part.CuttingTargetable == null || !GameInfo.TryGetEntity(part, out Entity partEntity))
            {
                return false;
            }
            em = GameInfo.EM;
            entity = partEntity;
            if (em.HasComponent<StructureGroupMember>(partEntity))
            {
                Entity group = em.GetComponentData<StructureGroupMember>(partEntity).GroupEntity;
                if (em.Exists(group))
                {
                    entity = group;
                }
            }
            return em.Exists(entity);
        }

        /// <summary>
        /// Host: hold a remote player's stinger on a part. Keeps the melt "touched" every frame (the game cools it
        /// otherwise) and never lets it fall behind the progress the player sees.
        /// </summary>
        private static void ApplyStingerProgress(StructurePart part, float fraction)
        {
            if (!TryGetStingerEntity(part, out EntityManager em, out Entity entity))
            {
                return;
            }
            float mass = 0f;
            if (em.HasComponent<MassComponent>(entity))
            {
                mass = em.GetComponentData<MassComponent>(entity).Mass;
            }
            float melting = part.CuttingTargetable.GetMeltingTime(mass);
            float target = fraction >= 1f ? melting : fraction * melting;
            if (em.HasComponent<VaporizationComponent>(entity))
            {
                VaporizationComponent v = em.GetComponentData<VaporizationComponent>(entity);
                if (v.IsDissolving)
                {
                    return;
                }
                v.ModifiedThisFrame = true;
                v.VaporizationAmount = Mathf.Max(v.VaporizationAmount, target);
                v.MaxVaporization = melting;
                v.Type = VaporizationType.Scalpel;
                em.SetComponentData(entity, v);
            }
            else
            {
                em.AddComponentData(entity, new VaporizationComponent
                {
                    ModifiedThisFrame = true,
                    VaporizationAmount = target,
                    MaxVaporization = melting,
                    Type = VaporizationType.Scalpel
                });
            }
        }

        // ================================================================== shared: joint removal

        private static List<uint> ReadKeepList(BinaryReader r)
        {
            short n = r.ReadInt16();
            if (n < 0)
            {
                return null;
            }
            var list = new List<uint>(n);
            for (int i = 0; i < n; i++)
            {
                list.Add(r.ReadUInt32());
            }
            return list;
        }

        /// <summary>Post the game's own joint-removal event, with a command buffer the other listeners can use.</summary>
        /// <summary>
        /// Breaks every joint between each of these parts and anything not in keepIds, with one keep list and
        /// one command buffer for the whole batch.
        /// </summary>
        internal static void PostDejointBatch(List<StructurePart> parts, List<uint> keepIds)
        {
            var ecb = new EntityCommandBuffer(Allocator.TempJob);
            var keep = new NativeList<Entity>(Math.Max(1, keepIds.Count), Allocator.TempJob);
            bool prev = ApplyingNetworkDejoint;
            ApplyingNetworkDejoint = true;
            try
            {
                foreach (uint kid in keepIds)
                {
                    if (NetRegistry.TryGetPart(kid, out StructurePart kp) && GameInfo.TryGetEntity(kp, out Entity ke))
                    {
                        keep.Add(in ke);
                    }
                }
                if (keep.Length == 0)
                {
                    return;
                }
                foreach (StructurePart p in parts)
                {
                    if (p != null)
                    {
                        Main.EventSystem.Post(RemoveHierarchyJointsEvent.GetEvent(p, keep, ecb));
                    }
                }
                ecb.Playback(GameInfo.EM);
            }
            finally
            {
                ApplyingNetworkDejoint = prev;
                ecb.Dispose();
                keep.Dispose();
            }
        }

        internal static void PostDejoint(StructurePart part, List<uint> keepIds)
        {
            var ecb = new EntityCommandBuffer(Allocator.TempJob);
            NativeList<Entity> keep = default(NativeList<Entity>);
            bool prev = ApplyingNetworkDejoint;
            ApplyingNetworkDejoint = true;
            try
            {
                if (keepIds != null && keepIds.Count > 0)
                {
                    keep = new NativeList<Entity>(keepIds.Count, Allocator.TempJob);
                    foreach (uint kid in keepIds)
                    {
                        if (NetRegistry.TryGetPart(kid, out StructurePart kp) && GameInfo.TryGetEntity(kp, out Entity ke))
                        {
                            keep.Add(in ke);
                        }
                    }
                }
                if (keep.IsCreated && keep.Length > 0)
                {
                    Main.EventSystem.Post(RemoveHierarchyJointsEvent.GetEvent(part, keep, ecb));
                }
                else if (keepIds != null && keepIds.Count > 0)
                {
                    // None of the parts it should stay joined to exist here: don't turn this into "break everything".
                    SyncStats.Add("dejointKeepUnresolved");
                    return;
                }
                else
                {
                    Main.EventSystem.Post(RemoveHierarchyJointsEvent.GetEvent(part, ecb));
                }
                ecb.Playback(GameInfo.EM);
            }
            finally
            {
                ApplyingNetworkDejoint = prev;
                ecb.Dispose();
                if (keep.IsCreated)
                {
                    keep.Dispose();
                }
            }
        }

        // ================================================================== client

        /// <summary>
        /// Prefix on HierarchyProcessor.OnRequestHierarchySplit. On a synced client the host decides every split:
        /// our own tool cuts are forwarded to the host, everything else (impacts, explosions, arcs) is ignored locally.
        /// </summary>
        public bool ClientOnLocalSplitRequest(RequestHierarchySplitEvent ev)
        {
            if (!CoopManager.ClientSynced)
            {
                return true;
            }
            StructurePart part = ev.Part;
            if (part == null || !NetRegistry.TryGetId(part, out uint id))
            {
                return true; // not part of the shared ship
            }
            if (LocalActionDepth == 0)
            {
                SyncStats.Add("localSplitSuppressed");
            }
            if (LocalActionDepth > 0 && ev.SplitInfo.Planes != null)
            {
                SyncStats.Add("cutsForwarded");
                var w = mW.Begin(Msg.CutRequest);
                w.Write(id);
                SplitData.FromWorld(ev.SplitInfo, part.transform).Write(w);
                mMgr.SendToHost(mW.ToArray(), true);
                CoopPlugin.Verbose($"Asked host to cut #{id}");
            }
            return false;
        }

        /// <summary>
        /// Prefix on HierarchyProcessor.OnRemoveHierarchyJoints. On a synced client, joint breaks on the shared ship
        /// (our grapple yanks, decompression, impacts) are sent to the host instead; the host's answer comes back as a Dejoint.
        /// </summary>
        public bool ClientOnLocalJointsRemoved(RemoveHierarchyJointsEvent ev)
        {
            if (!CoopManager.ClientSynced || ApplyingNetworkDejoint || ev == null)
            {
                return true;
            }
            if (!NetRegistry.TryGetId(ev.RemoveJointsFor, out uint id))
            {
                return true;
            }
            var src = (BreakableJointComponent.ForceAppliedBy)BreakSource;
            bool ours = BreakSource >= 0 && (src == BreakableJointComponent.ForceAppliedBy.Grapple
                || src == BreakableJointComponent.ForceAppliedBy.GrappleThrow
                || src == BreakableJointComponent.ForceAppliedBy.Tether);
            if (!ours)
            {
                return false; // vaporization / decompression / generic: the host simulates and broadcasts these
            }
            if (!TryCollectKeepIds(ev.KeepJointsWith, out List<uint> keep))
            {
                SyncStats.Add("dejointLocalOnly");
                CoopPlugin.Verbose($"Joint break on #{id} involves a part without a network id; applied here only.");
                return true; // can't describe it to the host; apply it locally rather than send it wrong
            }
            uint sig = KeepSignature(keep);
            if (mSentDejoints.TryGetValue(id, out uint prev) && prev == sig)
            {
                return false;
            }
            mSentDejoints[id] = sig;
            var w = mW.Begin(Msg.DejointRequest);
            w.Write(id);
            WriteKeepIds(w, keep);
            mMgr.SendToHost(mW.ToArray(), true);
            SyncStats.Add("dejointRequested");
            CoopPlugin.Verbose($"Asked host to break joints on #{id} ({src})");
            return false;
        }

        public void ClientOnWorldMessage(Msg type, byte[] buffer, int length)
        {
            WorldState s = mMgr.MyWorld;
            if (s != WorldState.Synced && s != WorldState.Receiving && s != WorldState.Loading)
            {
                return;
            }
            if (mInbox.Count >= 200000)
            {
                return;
            }
            var copy = new byte[length];
            Buffer.BlockCopy(buffer, 0, copy, 0, length);
            mInbox.Enqueue(copy);
        }

        /// <summary>
        /// Prefix on HierarchyProcessor.HandleQueuedSplits. Applies the host's events in order. Splits are queued so
        /// this very call processes them (using the part's pose right now); anything that refers to pieces a split
        /// in this call will create waits for the next call.
        /// </summary>
        public void ClientPump(HierarchyProcessor hp)
        {
            if (mInbox.Count == 0 || !CoopManager.ClientSynced || hp == null || !EnsureReflection())
            {
                return;
            }
            if ((int)sLastFrame.GetValue(hp) == Time.frameCount)
            {
                return; // this call won't process anything
            }
            var buffer = sQueuedSplitBuffer.GetValue(hp) as IList;
            if (buffer == null)
            {
                return;
            }
            int room = kSplitsPerStep - (buffer.Count - (int)sNextIndex.GetValue(hp));
            int guard = 0;
            while (mInbox.Count > 0 && guard++ < 5000)
            {
                byte[] m = mInbox.Peek();
                bool isSplit = (Msg)m[0] == Msg.Split;
                if (mPendingByInstance.Count > 0 && !ReferencedIdsKnown(m))
                {
                    break; // wait for the splits queued in this call
                }
                if (isSplit && room <= 0)
                {
                    break;
                }
                mInbox.Dequeue();
                try
                {
                    if (isSplit)
                    {
                        if (InjectSplit(buffer, m))
                        {
                            room--;
                        }
                    }
                    else
                    {
                        ApplyWorldMessage(m);
                    }
                }
                catch (Exception ex)
                {
                    CoopPlugin.Log.LogError($"Error applying {(Msg)m[0]} from host: {ex}");
                }
            }
        }

        /// <summary>Postfix on HandleQueuedSplits: every split we queued was processed; stop waiting on any that made no pieces.</summary>
        public void ClientAfterHandleQueuedSplits()
        {
            if (mInjectFrame == Time.frameCount)
            {
                mPendingByInstance.Clear();
            }
        }

        private bool InjectSplit(IList buffer, byte[] m)
        {
            using (var r = new BinaryReader(new MemoryStream(m, 1, m.Length - 1, false)))
            {
                uint oldId = r.ReadUInt32();
                SplitData data = SplitData.Read(r);
                int n = r.ReadByte();
                var ids = new uint[n];
                var centers = new Vector3[n];
                for (int i = 0; i < n; i++)
                {
                    ids[i] = r.ReadUInt32();
                    centers[i] = r.ReadVector3();
                }
                if (!NetRegistry.TryGetPart(oldId, out StructurePart part))
                {
                    SyncStats.Add("splitUnknownPart");
                    CoopPlugin.Verbose($"Split for unknown part #{oldId} ignored.");
                    return false;
                }
                SyncStats.Add("splitApplied");
                SplitInfo info = data.ToWorld(part.transform);
                buffer.Add(sQueuedSplitCtor.Invoke(new object[] { part, info }));
                mPendingByInstance[part.GetInstanceID()] = new PendingSplit
                {
                    OldId = oldId,
                    Part = part,
                    NewIds = ids,
                    Centers = centers,
                    Time = Time.unscaledTime
                };
                mInjectFrame = Time.frameCount;
                return true;
            }
        }

        private static bool ReferencedIdsKnown(byte[] m)
        {
            using (var r = new BinaryReader(new MemoryStream(m, 1, m.Length - 1, false)))
            {
                switch ((Msg)m[0])
                {
                    case Msg.Split:
                    case Msg.Explode:
                    case Msg.Interact:
                        return NetRegistry.TryGetPart(r.ReadUInt32(), out _);
                    case Msg.GroupState:
                        return false; // wait until the splits queued in this call have finished
                    case Msg.Dejoint:
                    {
                        if (!NetRegistry.TryGetPart(r.ReadUInt32(), out _))
                        {
                            return false;
                        }
                        short n = r.ReadInt16();
                        for (int i = 0; i < n; i++)
                        {
                            if (!NetRegistry.TryGetPart(r.ReadUInt32(), out _))
                            {
                                return false;
                            }
                        }
                        return true;
                    }
                    case Msg.Destroy:
                    {
                        int n = r.ReadUInt16();
                        for (int i = 0; i < n; i++)
                        {
                            if (!NetRegistry.TryGetPart(r.ReadUInt32(), out _))
                            {
                                return false;
                            }
                        }
                        return true;
                    }
                }
            }
            return true;
        }

        private void ApplyWorldMessage(byte[] m)
        {
            using (var r = new BinaryReader(new MemoryStream(m, 1, m.Length - 1, false)))
            {
                switch ((Msg)m[0])
                {
                    case Msg.Destroy:
                    {
                        int n = r.ReadUInt16();
                        for (int i = 0; i < n; i++)
                        {
                            ClientDestroy(r.ReadUInt32());
                        }
                        break;
                    }
                    case Msg.Explode:
                        ClientExplode(r.ReadUInt32());
                        break;
                    case Msg.Dejoint:
                    {
                        uint id = r.ReadUInt32();
                        List<uint> keep = ReadKeepList(r);
                        ApplyDejoint(id, keep);
                        break;
                    }
                    case Msg.Interact:
                        mMgr.Interactions.ClientOnInteract(r);
                        break;
                    case Msg.GroupState:
                        // Comes through this queue so it is applied only after every split and joint break the
                        // host sent before it, i.e. against the same state the host described.
                        mMgr.Groups.ClientOnState(r);
                        break;
                }
            }
        }

        /// <summary>Applies a joint break from the host, counting the cases where pieces differ here.</summary>
        private static void ApplyDejoint(uint id, List<uint> keep)
        {
            if (!NetRegistry.TryGetPart(id, out StructurePart part))
            {
                SyncStats.Add(NetRegistry.WasEverKnown(id) ? "dejointGone" : "dejointUnknownPart");
                return;
            }
            if (keep != null && keep.Count > 0)
            {
                int present = 0;
                int neverHere = 0;
                foreach (uint kid in keep)
                {
                    if (NetRegistry.TryGetPart(kid, out _))
                    {
                        present++;
                    }
                    else if (!NetRegistry.WasEverKnown(kid))
                    {
                        neverHere++;
                    }
                }
                if (neverHere > 0)
                {
                    // It should stay joined to pieces that don't exist here (they were cut differently), so any
                    // break we make would differ from the host's. The repair check sorts it out if it matters.
                    SyncStats.Add("dejointKeepNeverHere");
                    return;
                }
                if (present == 0)
                {
                    keep = null; // everything it should stay joined to is already gone here
                }
            }
            PostDejoint(part, keep);
            SyncStats.Add("dejointApplied");
        }

        /// <summary>Postfix on TryProcessQueuedSplit: the host sends follow-through splits itself, so drop ours.</summary>
        public void ClientAfterProcessSplit(HierarchyProcessor hp)
        {
            if (!CoopManager.ClientSynced || hp == null || !EnsureReflection())
            {
                return;
            }
            if (sFollowThroughBuffer.GetValue(hp) is HashSet<StructurePart> set)
            {
                set.Clear();
            }
        }

        private static bool EnsureReflection()
        {
            if (sQueuedSplitCtor != null)
            {
                return true;
            }
            if (sReflectionFailed)
            {
                return false;
            }
            try
            {
                Type hp = typeof(HierarchyProcessor);
                sQueuedSplitBuffer = AccessTools.Field(hp, "mQueuedSplitBuffer");
                sFollowThroughBuffer = AccessTools.Field(hp, "mFollowThroughSplitPartBuffer");
                sLastFrame = AccessTools.Field(hp, "mLastFrameHandleQueuedSplits");
                sNextIndex = AccessTools.Field(hp, "mQueuedSplitProcessNextIndex");
                Type qs = AccessTools.Inner(hp, "QueuedSplit");
                ConstructorInfo ctor = qs?.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(StructurePart), typeof(SplitInfo) }, null);
                if (sQueuedSplitBuffer == null || sFollowThroughBuffer == null || sLastFrame == null || sNextIndex == null || ctor == null)
                {
                    CoopPlugin.Log.LogError("Could not find HierarchyProcessor internals; cuts will not sync. The game may have been updated.");
                    sReflectionFailed = true;
                    return false;
                }
                sQueuedSplitCtor = ctor;
                return true;
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("Reflection setup failed: " + ex);
                sReflectionFailed = true;
                return false;
            }
        }

        private void ClientOnSplitComplete(StructurePart old, StructurePart[] newParts)
        {
            int inst = old.GetInstanceID();
            if (!mPendingByInstance.TryGetValue(inst, out PendingSplit ps))
            {
                if (NetRegistry.TryGetId(old, out uint strayId))
                {
                    SyncStats.Add("splitLocalStray");
                    CoopPlugin.Verbose($"Local split of #{strayId} that the host did not send; its pieces will not sync.");
                    NetRegistry.Retire(old);
                }
                return;
            }
            mPendingByInstance.Remove(inst);
            NetRegistry.Retire(old);
            Transform frame = old.transform;
            int n = newParts.Length;
            int m = ps.NewIds.Length;
            if (n != m)
            {
                SyncStats.Add("splitPieceCountMismatch");
                CoopPlugin.Log.LogWarning($"Split of #{ps.OldId} made {n} pieces here but {m} on the host; matching by position.");
            }
            var localCenters = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                localCenters[i] = FragmentCenterIn(frame, newParts[i]);
            }
            var usedLocal = new bool[n];
            var usedHost = new bool[m];
            int pairs = Math.Min(n, m);
            float worst = 0f;
            for (int p = 0; p < pairs; p++)
            {
                float best = float.MaxValue;
                int bi = -1;
                int bj = -1;
                for (int i = 0; i < n; i++)
                {
                    if (usedLocal[i] || newParts[i] == null)
                    {
                        continue;
                    }
                    for (int j = 0; j < m; j++)
                    {
                        if (usedHost[j] || ps.NewIds[j] == 0)
                        {
                            continue;
                        }
                        float d = (localCenters[i] - ps.Centers[j]).sqrMagnitude;
                        if (d < best)
                        {
                            best = d;
                            bi = i;
                            bj = j;
                        }
                    }
                }
                if (bi < 0)
                {
                    break;
                }
                usedLocal[bi] = true;
                usedHost[bj] = true;
                NetRegistry.Assign(newParts[bi], ps.NewIds[bj]);
                worst = Mathf.Max(worst, Mathf.Sqrt(best));
            }
            if (worst > 0.25f)
            {
                CoopPlugin.Log.LogWarning($"Split of #{ps.OldId}: pieces differ from the host's by up to {worst:0.00} m.");
            }
        }

        /// <summary>Remove a part the host destroyed, the same way the game removes a part it has just split.</summary>
        private void ClientDestroy(uint id)
        {
            if (!NetRegistry.TryGetPart(id, out StructurePart part))
            {
                SyncStats.Add(NetRegistry.WasEverKnown(id) ? "destroyAlreadyGone" : "destroyUnknownPart");
                return;
            }
            SyncStats.Add("destroyApplied");
            NetRegistry.RemoveId(id);
            if (!GameInfo.TryGetEntity(part, out Entity e))
            {
                DestroyObjectsSystem.TryMarkObjectForDestruction(part.gameObject);
                return;
            }
            EntityManager em = GameInfo.EM;
            if (em.HasComponent<ExplodingComponent>(e) && !em.HasComponent<ExplodedComponent>(e))
            {
                return; // counting down from the host's Explode; it removes itself when it goes off
            }
            DestroyObjectsSystem.TryMarkForDestruction(em, e);
        }

        private void ClientExplode(uint id)
        {
            if (!NetRegistry.TryGetPart(id, out StructurePart part) || !GameInfo.TryGetEntity(part, out Entity entity))
            {
                return;
            }
            EntityManager em = GameInfo.EM;
            if (!em.HasComponent<ExplosiveComponent>(entity))
            {
                return;
            }
            if (em.HasComponent<ExplodingComponent>(entity) || em.HasComponent<ExplodedComponent>(entity) || em.HasComponent<GroupExplodingComponent>(entity))
            {
                return;
            }
            float explodingTime = em.GetComponentData<ExplosiveComponent>(entity).ExplodingTime;
            var ecb = new EntityCommandBuffer(Allocator.TempJob);
            try
            {
                if (em.HasComponent<FlammableComponent>(entity))
                {
                    ecb.RemoveComponent<FlammableComponent>(entity);
                }
                ecb.AddComponent(entity, new ExplodingComponent { RemainingTime = explodingTime });
                ElementalUtils.MarkGroupAsExploding(ecb, em, entity);
                ecb.Playback(em);
            }
            finally
            {
                ecb.Dispose();
            }
            CoopPlugin.Verbose($"Host says #{id} is exploding");
        }

        private void ClientTick()
        {
            ClientApplyGlow();
            if (Time.unscaledTime >= mNextClientPrune)
            {
                mNextClientPrune = Time.unscaledTime + 2f;
                mDestroyed.Clear();
                NetRegistry.CollectDestroyed(mDestroyed); // just forget parts that no longer exist here
                mDestroyed.Clear();
            }
            if (mPendingByInstance.Count > 0)
            {
                List<int> stale = null;
                foreach (KeyValuePair<int, PendingSplit> kv in mPendingByInstance)
                {
                    if (kv.Value.Part == null || Time.unscaledTime - kv.Value.Time > 10f)
                    {
                        stale = stale ?? new List<int>();
                        stale.Add(kv.Key);
                    }
                }
                if (stale != null)
                {
                    foreach (int k in stale)
                    {
                        mPendingByInstance.Remove(k);
                    }
                }
            }
            if (mStingerProgress.Count > 0 && Time.unscaledTime >= mNextStingerSend)
            {
                mNextStingerSend = Time.unscaledTime + 0.1f;
                foreach (KeyValuePair<uint, float> kv in mStingerProgress)
                {
                    var w = mW.Begin(Msg.StingerTick);
                    w.Write(kv.Key);
                    w.Write(kv.Value);
                    mMgr.SendToHost(mW.ToArray(), true);
                }
                SyncStats.Add("stingerTicksOut", mStingerProgress.Count);
                mStingerProgress.Clear();
            }
        }

        /// <summary>Postfix on ScalpelController.HandleCuttingState (host): let clients see our melt glow.</summary>
        public void HostOnOwnStinger(ScalpelController scalpel)
        {
            if (scalpel == null || !NetRegistry.Active)
            {
                return;
            }
            ScalpelTarget target = scalpel.Target;
            if (target == null || !target.IsValid || target.Part == null || !NetRegistry.TryGetId(target.Part, out uint id))
            {
                return;
            }
            if (LynxControls.Instance == null || !LynxControls.Instance.GetInputIsPressed(GameplayActions.GameplayActionSet.CutterFire))
            {
                return;
            }
            if (!TryGetStingerEntity(target.Part, out EntityManager em, out Entity entity) || !em.HasComponent<VaporizationComponent>(entity))
            {
                return;
            }
            VaporizationComponent v = em.GetComponentData<VaporizationComponent>(entity);
            if (v.MaxVaporization > 0f)
            {
                mHostOwnGlow[id] = Mathf.Clamp01(v.VaporizationAmount / v.MaxVaporization);
            }
        }

        /// <summary>Client: the host says these parts are being melted by someone.</summary>
        public void ClientOnStingerGlow(BinaryReader r)
        {
            if (!CoopManager.ClientSynced)
            {
                return;
            }
            int n = r.ReadUInt16();
            float until = Time.unscaledTime + 0.3f;
            for (int i = 0; i < n; i++)
            {
                uint id = r.ReadUInt32();
                float fraction = r.ReadSingle();
                if (!mGlow.TryGetValue(id, out Glow g))
                {
                    g = new Glow();
                    mGlow[id] = g;
                }
                g.Fraction = fraction;
                g.Until = until;
            }
        }

        /// <summary>Client, every frame: show the melt glow (held below the point where the game would finish it).</summary>
        private void ClientApplyGlow()
        {
            if (mGlow.Count == 0)
            {
                return;
            }
            float now = Time.unscaledTime;
            mGlowKeys.Clear();
            mGlowKeys.AddRange(mGlow.Keys);
            foreach (uint id in mGlowKeys)
            {
                Glow g = mGlow[id];
                if (now > g.Until || !NetRegistry.TryGetPart(id, out StructurePart part))
                {
                    mGlow.Remove(id);
                    continue;
                }
                if (id == mOwnStingerId && now - mOwnStingerTime < 0.2f)
                {
                    continue; // our own stinger is already driving this one
                }
                if (!TryGetStingerEntity(part, out EntityManager em, out Entity entity))
                {
                    continue;
                }
                float mass = 0f;
                if (em.HasComponent<MassComponent>(entity))
                {
                    mass = em.GetComponentData<MassComponent>(entity).Mass;
                }
                float melting = part.CuttingTargetable.GetMeltingTime(mass);
                float target = Mathf.Min(g.Fraction, 0.95f) * melting;
                if (em.HasComponent<VaporizationComponent>(entity))
                {
                    VaporizationComponent v = em.GetComponentData<VaporizationComponent>(entity);
                    if (v.IsDissolving)
                    {
                        continue;
                    }
                    v.ModifiedThisFrame = true;
                    v.MaxVaporization = melting;
                    v.VaporizationAmount = Mathf.Min(Mathf.Max(v.VaporizationAmount, target), melting * 0.95f);
                    v.Type = VaporizationType.Scalpel;
                    em.SetComponentData(entity, v);
                }
                else
                {
                    em.AddComponentData(entity, new VaporizationComponent
                    {
                        ModifiedThisFrame = true,
                        VaporizationAmount = target,
                        MaxVaporization = melting,
                        Type = VaporizationType.Scalpel
                    });
                }
            }
        }

        /// <summary>
        /// Postfix on ScalpelController.HandleCuttingState (client). Our own melt is only for show: it is held just
        /// short of finishing, and the host melts the real thing from the progress we report.
        /// </summary>
        public void ClientOnStinger(ScalpelController scalpel)
        {
            if (!CoopManager.ClientSynced || scalpel == null)
            {
                return;
            }
            ScalpelTarget target = scalpel.Target;
            if (target == null || !target.IsValid || target.Part == null)
            {
                return;
            }
            if (LynxControls.Instance == null || !LynxControls.Instance.GetInputIsPressed(GameplayActions.GameplayActionSet.CutterFire))
            {
                return;
            }
            if (!NetRegistry.TryGetId(target.Part, out uint id))
            {
                return;
            }
            if (!TryGetStingerEntity(target.Part, out EntityManager em, out Entity entity) || !em.HasComponent<VaporizationComponent>(entity))
            {
                return;
            }
            VaporizationComponent v = em.GetComponentData<VaporizationComponent>(entity);
            if (v.MaxVaporization <= 0f || v.IsDissolving)
            {
                return;
            }
            const float kHold = 0.97f;
            float fraction = v.VaporizationAmount / v.MaxVaporization;
            if (fraction >= kHold)
            {
                v.VaporizationAmount = v.MaxVaporization * kHold;
                em.SetComponentData(entity, v);
                fraction = 1f;
            }
            mStingerProgress.TryGetValue(id, out float prev);
            mStingerProgress[id] = Mathf.Max(prev, fraction);
            mOwnStingerId = id;
            mOwnStingerTime = Time.unscaledTime;
        }
    }
}
