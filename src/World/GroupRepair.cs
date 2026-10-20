using System;
using System.Collections.Generic;
using System.IO;
using BBI.Unity.Game;
using UnityEngine;

namespace ShipbreakerCoop
{
    /// <summary>
    /// Self-repair for pieces that are joined differently here than on the host.
    ///
    /// The host streams the movement of every loose piece. If a client keeps receiving movement for a piece
    /// that is still attached to the ship here (or is joined to a very different set of parts here), it asks
    /// the host which parts make up that piece. The answer goes through the same ordered queue as the host's
    /// splits and joint breaks, so it is applied against the same state the host described. The client then
    /// breaks the joints between those parts and everything else, so its copy matches the host again.
    /// </summary>
    internal sealed class GroupRepair
    {
        private const int kMaxMembers = 600;
        private const int kMaxIdsPerQuery = 32;
        private const int kMaxQueriesPerPart = 3;
        private const float kMinMismatchTime = 0.5f;
        private const float kMinStrongTime = 1.0f;
        private const int kMinReports = 4;
        private const float kRequeryDelay = 5f;
        private const int kMaxPostsPerState = 1500;
        private const int kMaxLoggedRepairs = 40;

        private const byte kFlagUnknown = 1;
        private const byte kFlagKinematic = 2;
        private const byte kFlagTooBig = 4;

        private sealed class Suspect
        {
            public float First;
            public float Last;
            public int Reports;
            public bool Strong;
            public bool OnFixedHull;
            public float NextQuery;
            public int Queries;
        }

        private readonly CoopManager mMgr;
        private readonly MsgWriter mW = new MsgWriter();
        private readonly Dictionary<uint, Suspect> mSuspects = new Dictionary<uint, Suspect>();
        private readonly List<uint> mToQuery = new List<uint>();
        private readonly List<uint> mDrop = new List<uint>();
        private float mNextSend;
        private int mLoggedRepairs;

        public GroupRepair(CoopManager mgr)
        {
            mMgr = mgr;
        }

        public void Reset()
        {
            mSuspects.Clear();
            mToQuery.Clear();
            mLoggedRepairs = 0;
        }

        // ------------------------------------------------------------------ client: detection

        /// <summary>
        /// Client: the host sent movement for this part, but here it's part of the fixed hull (onFixedHull) or
        /// its body has a very different mass. "strong" = a resting/keyframe record, which the host only sends
        /// for pieces that are loose and settled there, so one is enough evidence.
        /// </summary>
        public void Report(uint id, bool onFixedHull, bool strong)
        {
            if (!CoopManager.ClientSynced)
            {
                return;
            }
            float now = Time.unscaledTime;
            if (!mSuspects.TryGetValue(id, out Suspect s))
            {
                if (mSuspects.Count > 2000)
                {
                    return;
                }
                s = new Suspect { First = now };
                mSuspects[id] = s;
            }
            else if (!s.Strong && now - s.Last > 2f)
            {
                // A fresh episode of streamed movement.
                s.First = now;
                s.Reports = 0;
            }
            s.Last = now;
            s.Reports++;
            s.Strong |= strong;
            s.OnFixedHull |= onFixedHull;
        }

        public void Tick()
        {
            if (!CoopManager.ClientSynced || mSuspects.Count == 0)
            {
                return;
            }
            float now = Time.unscaledTime;
            if (now < mNextSend)
            {
                return;
            }
            mNextSend = now + 0.5f;
            mToQuery.Clear();
            mDrop.Clear();
            foreach (KeyValuePair<uint, Suspect> kv in mSuspects)
            {
                Suspect s = kv.Value;
                if (now - s.Last > 60f)
                {
                    mDrop.Add(kv.Key);
                    continue;
                }
                if (s.Queries >= kMaxQueriesPerPart || now < s.NextQuery)
                {
                    continue;
                }
                bool ready = s.Strong
                    ? now - s.First >= kMinStrongTime
                    : s.Reports >= kMinReports && now - s.First >= kMinMismatchTime && now - s.Last <= 1.5f;
                if (!ready)
                {
                    continue;
                }
                s.Queries++;
                s.NextQuery = now + kRequeryDelay;
                // Evidence has to build up again before the next query for this part.
                s.Reports = 0;
                s.Strong = false;
                s.First = now;
                mToQuery.Add(kv.Key);
                if (mToQuery.Count >= kMaxIdsPerQuery)
                {
                    break;
                }
            }
            foreach (uint id in mDrop)
            {
                mSuspects.Remove(id);
            }
            if (mToQuery.Count == 0)
            {
                return;
            }
            BinaryWriter w = mW.Begin(Msg.GroupQuery);
            w.Write((ushort)mToQuery.Count);
            foreach (uint id in mToQuery)
            {
                w.Write(id);
            }
            mMgr.SendToHost(mW.ToArray(), true);
            SyncStats.Add("groupQueries", mToQuery.Count);
        }

        // ------------------------------------------------------------------ host: answer

        public void HostOnQuery(Peer peer, BinaryReader r)
        {
            int n = Math.Min((int)r.ReadUInt16(), kMaxIdsPerQuery);
            BinaryWriter w = mW.Begin(Msg.GroupState);
            w.Write((ushort)n);
            var members = new List<uint>(64);
            for (int i = 0; i < n; i++)
            {
                uint id = r.ReadUInt32();
                byte flags = 0;
                members.Clear();
                if (!NetRegistry.TryGetPart(id, out StructurePart part))
                {
                    flags |= kFlagUnknown;
                }
                else
                {
                    Rigidbody rb = GameInfo.BodyOf(part);
                    if (rb == null || rb.isKinematic)
                    {
                        flags |= kFlagKinematic;
                    }
                    else if (!CollectMembers(rb, members))
                    {
                        flags |= kFlagTooBig;
                    }
                }
                w.Write(id);
                w.Write(flags);
                w.Write((ushort)members.Count);
                foreach (uint m in members)
                {
                    w.Write(m);
                }
            }
            byte[] answer = mW.ToArray();
            if (peer.Holding)
            {
                peer.Held.Add(answer); // keep it behind the world events held for this client's reload
            }
            else
            {
                mMgr.SendReliable(peer, answer);
            }
            SyncStats.Add("groupQueriesIn", n);
        }

        /// <summary>Every tracked part in this body, however deeply nested. False if there are too many to send.</summary>
        private static bool CollectMembers(Rigidbody rb, List<uint> into)
        {
            foreach (StructurePart p in rb.GetComponentsInChildren<StructurePart>(true))
            {
                if (p != null && GameInfo.BodyOf(p) == rb && NetRegistry.TryGetId(p, out uint id))
                {
                    if (into.Count >= kMaxMembers)
                    {
                        into.Clear();
                        return false;
                    }
                    into.Add(id);
                }
            }
            return true;
        }

        // ------------------------------------------------------------------ client: repair

        /// <summary>Called from the ordered world-message queue (EventSync), never directly from the network.</summary>
        public void ClientOnState(BinaryReader r)
        {
            if (!CoopManager.ClientSynced)
            {
                return;
            }
            int n = r.ReadUInt16();
            var members = new List<uint>(64);
            var handled = new HashSet<uint>();
            int budget = kMaxPostsPerState;
            for (int i = 0; i < n; i++)
            {
                uint id = r.ReadUInt32();
                byte flags = r.ReadByte();
                int count = r.ReadUInt16();
                members.Clear();
                for (int k = 0; k < count; k++)
                {
                    members.Add(r.ReadUInt32());
                }
                if (handled.Contains(id))
                {
                    continue; // same host piece as one already handled in this answer
                }
                foreach (uint m in members)
                {
                    handled.Add(m);
                }
                try
                {
                    budget -= Repair(id, flags, members, budget);
                }
                catch (Exception ex)
                {
                    CoopPlugin.Log.LogError($"Repair of #{id} failed: {ex.Message}");
                }
            }
        }

        /// <summary>Returns the number of joint-break events posted.</summary>
        private int Repair(uint id, byte flags, List<uint> members, int budget)
        {
            if ((flags & kFlagUnknown) != 0)
            {
                SyncStats.Add("groupUnknownOnHost");
                return 0;
            }
            if ((flags & (kFlagKinematic | kFlagTooBig)) != 0 || members.Count == 0)
            {
                SyncStats.Add("groupNoAction"); // attached on the host too, or a huge piece: leave it
                return 0;
            }
            var memberSet = new HashSet<uint>(members);
            var local = new List<StructurePart>(members.Count);
            int neverHere = 0;
            foreach (uint m in members)
            {
                if (NetRegistry.TryGetPart(m, out StructurePart p))
                {
                    local.Add(p);
                }
                else if (!NetRegistry.WasEverKnown(m))
                {
                    neverHere++;
                }
            }
            if (local.Count != members.Count || neverHere > 0)
            {
                // Pieces are cut differently here; detaching only some of them could make it worse.
                SyncStats.Add("groupDiffersHere");
                return 0;
            }

            // Which of these parts are attached to something the host doesn't have in this piece?
            var toPost = new List<StructurePart>();
            bool wasOnHull = false;
            int foreign = 0;
            var bodyNeedsFix = new Dictionary<Rigidbody, bool>();
            foreach (StructurePart p in local)
            {
                Rigidbody rb = GameInfo.BodyOf(p);
                if (rb == null)
                {
                    continue;
                }
                if (!bodyNeedsFix.TryGetValue(rb, out bool needs))
                {
                    if (rb.isKinematic)
                    {
                        needs = true;
                        wasOnHull = true;
                    }
                    else
                    {
                        foreach (StructurePart c in rb.GetComponentsInChildren<StructurePart>(true))
                        {
                            if (c != null && GameInfo.BodyOf(c) == rb && NetRegistry.TryGetId(c, out uint cid) && !memberSet.Contains(cid))
                            {
                                needs = true;
                                foreign++;
                            }
                        }
                    }
                    bodyNeedsFix[rb] = needs;
                }
                if (needs)
                {
                    toPost.Add(p);
                }
            }
            if (toPost.Count == 0)
            {
                SyncStats.Add(bodyNeedsFix.Count > 1 ? "groupSplitHere" : "groupAlreadyOk");
                return 0;
            }
            if (toPost.Count > budget)
            {
                SyncStats.Add("groupDeferredBudget");
                return 0; // too much for one frame; the next query will get it
            }

            EventSync.PostDejointBatch(toPost, members);
            SyncStats.Add("groupRepairs");
            SyncStats.Add("groupRepairParts", toPost.Count);
            if (mLoggedRepairs < kMaxLoggedRepairs)
            {
                mLoggedRepairs++;
                string where = wasOnHull ? "still attached to the ship" : $"joined to {foreign} part(s) the host has separate";
                CoopPlugin.Log.LogInfo($"Repaired piece #{id} ({toPost.Count} of {members.Count} parts): the host has it loose, but here it was {where}." +
                                       (mLoggedRepairs == kMaxLoggedRepairs ? " (Further repairs are only counted in the sync stats.)" : string.Empty));
            }
            return toPost.Count;
        }
    }
}
