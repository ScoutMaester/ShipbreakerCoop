using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using BBI.Unity.Game;
using BepInEx;
using UnityEngine;

namespace ShipbreakerCoop
{
    /// <summary>
    /// Gets the host's ship onto clients. The host writes its ship with the game's own save format
    /// (the same data "Continue" uses), streams it over, and the client spawns it with the game's
    /// load-from-save path. Ids are then matched using a table of (netId, ShipMemberID, position).
    /// </summary>
    internal sealed class ShipSync
    {
        private const int kChunkSize = 192 * 1024;

        // Upper limits for data received from the host, far above any real ship.
        private const int kMaxTransferBytes = 256 * 1024 * 1024;
        private const int kMaxRawBytes = 512 * 1024 * 1024;
        private const int kMaxTableEntries = 2000000;
        private const int kTableBatch = 7000;

        private readonly CoopManager mMgr;

        private sealed class PendingSnapshot
        {
            public int Transfer;
            public bool Full;
            public int RawLength;
            public List<TableEntry> Table;
            public List<Peer> Peers;
            public Task<byte[]> Packing;
        }

        // Host state
        private readonly List<PendingSnapshot> mPending = new List<PendingSnapshot>();
        private bool mHostShipAvailable;
        private float mHostShipAvailableSince;
        private ShipPreview mHostPreview;
        private int mTransferCounter;
        private bool mShiftOpen;
        private bool mShiftKnown;

        // Client state
        private int mRxTransfer = -1;
        private byte[] mRxData;
        private int mRxRaw;
        private int mRxChunks;
        private int mRxChunksGot;
        private bool[] mRxChunkSeen;
        private bool mRxFull;
        private List<TableEntry> mRxTable;
        private bool mSentReady;
        private float mReadySentAt;
        private Coroutine mLoadRoutine;
        private float mShipGoneSince = -1f;

        /// <summary>While the mod itself is loading a ship, the game's "ship failed to load" reward flow is blocked
        /// (it would otherwise pay the host's ship value into the client's career).</summary>
        internal static int SyncGuard;
        internal static readonly List<Task> InFlight = new List<Task>();
        public static bool ModLoadInFlight
        {
            get
            {
                InFlight.RemoveAll(t => t == null || t.IsCompleted);
                return SyncGuard > 0 || InFlight.Count > 0;
            }
        }

        private static bool InFreePlayBay => GameInfo.InBay && GameInfo.IsFreePlay;
        private bool mLoadAbort;

        public ShipSync(CoopManager mgr)
        {
            mMgr = mgr;
        }

        public void Reset()
        {
            mHostShipAvailable = false;
            mHostPreview = null;
            mShiftKnown = false;
            mPending.Clear();
            mRxTransfer = -1;
            mRxData = null;
            mRxTable = null;
            mSentReady = false;
            mLoadAbort = true;
            if (mLoadRoutine != null)
            {
                mMgr.StopCoroutine(mLoadRoutine);
                mLoadRoutine = null;
            }
        }

        public void Tick()
        {
            if (mMgr.IsHost)
            {
                HostTick();
            }
            else if (mMgr.IsClient && mMgr.HostPeer != null && mMgr.HostPeer.Handshaken)
            {
                ClientTick();
            }
        }

        // ================================================================== host

        public static bool HostSessionAllowed(out string why)
        {
            why = null;
            switch (GameSession.CurrentSessionType)
            {
                case GameSession.SessionType.WeeklyShip:
                    why = "Co-op is disabled in the weekly ship challenge (leaderboards).";
                    return false;
                case GameSession.SessionType.Challenge:
                    why = "Co-op is disabled in timed challenges (leaderboards).";
                    return false;
            }
            return true;
        }

        private void HostTick()
        {
            ProcessPendingSnapshots();
            bool available = HostInShift() && GameInfo.ShipReady && HostSessionAllowed(out _);
            ShipPreview preview = ModuleService.Instance?.CurrentShipPreview;
            if (available && mHostShipAvailable && preview != mHostPreview)
            {
                // Ship swapped without us noticing a gap.
                available = false;
            }
            if (!available)
            {
                if (mHostShipAvailable)
                {
                    mHostShipAvailable = false;
                    mHostPreview = null;
                    HostShipLost();
                }
                return;
            }
            if (!mHostShipAvailable)
            {
                mHostShipAvailable = true;
                mHostShipAvailableSince = Time.unscaledTime;
                mHostPreview = preview;
                CoopPlugin.Log.LogInfo("Host ship is ready: " + SafeShipName(preview));
            }
            if (Time.unscaledTime - mHostShipAvailableSince < 1.5f)
            {
                return; // let the bay settle after spawning
            }
            List<Peer> batch = null;
            foreach (Peer p in mMgr.Peers)
            {
                if (p.Handshaken && p.Ready && !p.InWorldStream && !p.Holding && p.World != WorldState.Failed)
                {
                    batch = batch ?? new List<Peer>();
                    batch.Add(p);
                }
            }
            if (batch != null)
            {
                SendSnapshot(batch, full: true);
            }
        }

        /// <summary>
        /// True while the host is actually working a shift. In the hab, on the shift summary and while loading,
        /// the last ship can still be loaded in the background; friends wait for the next shift instead of being
        /// kept on (or sent) that one. Pausing, cutscenes and the death screen don't change the answer.
        /// </summary>
        private bool HostInShift()
        {
            switch (GameSession.CurrentGameState)
            {
                case GameSession.GameState.Gameplay:
                    mShiftOpen = true;
                    break;
                case GameSession.GameState.None:
                case GameSession.GameState.LoadingInProgress:
                case GameSession.GameState.LoadingComplete:
                case GameSession.GameState.GameComplete:
                case GameSession.GameState.Hab:
                    mShiftOpen = false;
                    break;
                default:
                    if (!mShiftKnown)
                    {
                        // Started hosting from a pause menu. In a bay that counts as in a shift; the pause
                        // menu of the hab does not (the bay stays loaded behind the hab, so InBay is true there).
                        mShiftOpen = GameInfo.InBay && GameSession.PrevGameState != GameSession.GameState.Hab;
                    }
                    break;
            }
            mShiftKnown = true;
            return mShiftOpen;
        }

        private static string SafeShipName(ShipPreview p)
        {
            try
            {
                return p == null ? "<none>" : (p.ShipName + " (seed " + p.Seed + ")");
            }
            catch (Exception)
            {
                return "<ship>";
            }
        }

        private void HostShipLost()
        {
            CoopPlugin.Log.LogInfo("Host ship despawned; telling clients.");
            mPending.Clear();
            var w = mMgr.Writer.Begin(Msg.ShipCleared);
            byte[] data = mMgr.Writer.ToArray();
            foreach (Peer p in mMgr.Peers)
            {
                bool wasStreaming = p.InWorldStream;
                mMgr.StopWorldStream(p);
                if (wasStreaming)
                {
                    mMgr.SendReliable(p, data);
                }
                if (p.World != WorldState.NotReady)
                {
                    p.World = WorldState.WaitingForShip;
                }
                p.TriedLite = false;
            }
            NetRegistry.Clear();
            mMgr.Poses.Reset();
            mMgr.Events.Reset();
        }

        /// <summary>Host: force everyone to reload the current ship (e.g. after a desync).</summary>
        public void HostResyncAll()
        {
            foreach (Peer p in mMgr.Peers)
            {
                mMgr.StopWorldStream(p);
                p.TriedLite = false;
                if (p.Ready)
                {
                    p.World = WorldState.WaitingForShip;
                }
            }
            mHostShipAvailableSince = Time.unscaledTime - 10f;
            mMgr.Notify("Re-sending the ship to everyone...");
        }

        public void HostOnMessage(Msg type, Peer peer, BinaryReader r)
        {
            switch (type)
            {
                case Msg.ClientReady:
                {
                    bool ready = r.ReadBoolean();
                    peer.Ready = ready;
                    mMgr.StopWorldStream(peer);
                    peer.TriedLite = false;
                    peer.World = ready ? WorldState.WaitingForShip : WorldState.NotReady;
                    CoopPlugin.Log.LogInfo($"{peer.Name} is {(ready ? "ready for the ship" : "not in a Free Play bay")}.");
                    break;
                }
                case Msg.ShipLoaded:
                {
                    int transfer = r.ReadInt32();
                    bool ok = r.ReadBoolean();
                    string info = r.ReadStr();
                    if (transfer != peer.LastTransfer || !peer.InWorldStream)
                    {
                        CoopPlugin.Verbose($"Ignoring stale load result from {peer.Name} (transfer {transfer}, current {peer.LastTransfer}).");
                        break;
                    }
                    if (ok)
                    {
                        peer.World = WorldState.Synced;
                        mMgr.Notify($"{peer.Name} is aboard ({info}).");
                        mMgr.Poses.HostSendFullState(peer);
                        mMgr.Career.HostOnPeerAboard(peer);
                    }
                    else
                    {
                        mMgr.StopWorldStream(peer);
                        peer.World = WorldState.Failed;
                        mMgr.Notify($"{peer.Name} could not load the ship: {info}");
                    }
                    break;
                }
                case Msg.ShipRequestLite:
                {
                    int transfer = r.ReadInt32();
                    if (transfer != peer.LastTransfer)
                    {
                        break;
                    }
                    if (!peer.TriedLite && mHostShipAvailable)
                    {
                        peer.TriedLite = true;
                        CoopPlugin.Log.LogWarning($"{peer.Name} could not load the full ship snapshot; sending the basic ship layout instead.");
                        SendSnapshot(new List<Peer> { peer }, full: false);
                    }
                    else
                    {
                        mMgr.StopWorldStream(peer);
                        peer.World = WorldState.Failed;
                        var w = mMgr.Writer.Begin(Msg.ShipFailed);
                        w.Write(transfer);
                        w.WriteStr("the host could not provide a ship copy that loads on your PC");
                        mMgr.SendReliable(peer, mMgr.Writer.ToArray());
                    }
                    break;
                }
            }
        }

        private void SendSnapshot(List<Peer> peers, bool full)
        {
            ShipPreview preview = ModuleService.Instance?.CurrentShipPreview;
            if (preview == null)
            {
                return;
            }
            float t0 = Time.realtimeSinceStartup;
            List<TableEntry> table = NetRegistry.RegisterAllAndBuildTable();
            byte[] raw = WriteShip(preview, full);
            if (raw == null)
            {
                if (full)
                {
                    CoopPlugin.Log.LogError("Writing the ship snapshot failed; falling back to the basic ship layout.");
                    raw = WriteShip(preview, false);
                    full = false;
                }
                if (raw == null)
                {
                    mMgr.Notify("Could not package the ship for your friends (see log).");
                    foreach (Peer p in peers)
                    {
                        mMgr.StopWorldStream(p);
                        p.World = WorldState.Failed;
                    }
                    return;
                }
            }
            int transfer = ++mTransferCounter;
            CoopPlugin.Log.LogInfo($"Ship snapshot #{transfer}: {raw.Length / 1024} KB, {table.Count} parts, full={full}, written in {(Time.realtimeSinceStartup - t0) * 1000f:0} ms. Compressing...");
            var job = new PendingSnapshot
            {
                Transfer = transfer,
                Full = full,
                RawLength = raw.Length,
                Table = table,
                Peers = new List<Peer>(peers)
            };
            byte[] rawCopy = raw;
            job.Packing = Task.Run(() => Compress(rawCopy));
            foreach (Peer p in peers)
            {
                // From this moment the peer receives every world event; they are held until the ship data is queued.
                p.InWorldStream = true;
                p.Holding = true;
                p.Held.Clear();
                p.PendingTransfer = transfer;
                p.LastTransfer = transfer;
                p.World = WorldState.Receiving;
            }
            mPending.Add(job);
            mMgr.Poses.HostOnSnapshot(peers);
        }

        private void ProcessPendingSnapshots()
        {
            for (int j = mPending.Count - 1; j >= 0; j--)
            {
                PendingSnapshot job = mPending[j];
                if (!job.Packing.IsCompleted)
                {
                    continue;
                }
                mPending.RemoveAt(j);
                if (job.Packing.Status != TaskStatus.RanToCompletion || job.Packing.Result == null)
                {
                    CoopPlugin.Log.LogError("Compressing the ship failed: " + job.Packing.Exception);
                    foreach (Peer p in job.Peers)
                    {
                        if (p.PendingTransfer == job.Transfer)
                        {
                            mMgr.StopWorldStream(p);
                            p.World = WorldState.Failed;
                        }
                    }
                    mMgr.Notify("Could not package the ship (see log).");
                    continue;
                }
                List<byte[]> messages = BuildShipMessages(job.Transfer, job.Packing.Result, job.RawLength, job.Full, job.Table);
                int packedLen = job.Packing.Result.Length;
                foreach (Peer p in job.Peers)
                {
                    if (p.PendingTransfer != job.Transfer || !mMgr.Peers.Contains(p))
                    {
                        continue; // superseded or cancelled
                    }
                    p.PendingTransfer = 0;
                    foreach (byte[] m in messages)
                    {
                        mMgr.SendReliable(p, m);
                    }
                    mMgr.ReleaseHeld(p);
                    mMgr.Notify($"Sending the ship to {p.Name} ({packedLen / 1024} KB)...");
                }
            }
        }

        private List<byte[]> BuildShipMessages(int transfer, byte[] packed, int rawLength, bool full, List<TableEntry> table)
        {
            int chunks = (packed.Length + kChunkSize - 1) / kChunkSize;
            var messages = new List<byte[]>();
            var w = mMgr.Writer.Begin(Msg.ShipBegin);
            w.Write(transfer);
            w.Write(packed.Length);
            w.Write(rawLength);
            w.Write(chunks);
            w.Write(full);
            messages.Add(mMgr.Writer.ToArray());
            for (int i = 0; i < chunks; i++)
            {
                int off = i * kChunkSize;
                int len = Math.Min(kChunkSize, packed.Length - off);
                w = mMgr.Writer.Begin(Msg.ShipChunk);
                w.Write(transfer);
                w.Write(i);
                w.Write(len);
                w.Write(packed, off, len);
                messages.Add(mMgr.Writer.ToArray());
            }
            for (int start = 0; start < table.Count; start += kTableBatch)
            {
                int n = Math.Min(kTableBatch, table.Count - start);
                w = mMgr.Writer.Begin(Msg.ShipTable);
                w.Write(transfer);
                w.Write(n);
                for (int i = start; i < start + n; i++)
                {
                    TableEntry e = table[i];
                    w.Write(e.NetId);
                    w.Write(e.ShipMemberId);
                    w.Write(e.Position);
                }
                messages.Add(mMgr.Writer.ToArray());
            }
            w = mMgr.Writer.Begin(Msg.ShipEnd);
            w.Write(transfer);
            messages.Add(mMgr.Writer.ToArray());
            return messages;
        }

        private static byte[] WriteShip(ShipPreview preview, bool full)
        {
            try
            {
                using (var ms = new MemoryStream(1024 * 1024))
                using (var writer = new LynxBinaryWriter(ms))
                {
                    long start = writer.BaseStream.Position;
                    ((BinaryWriter)writer).Write(0L);
                    ((BinaryWriter)writer).Write(5);
                    bool ok = preview.WriteGeneratedData(writer);
                    if (full)
                    {
                        ok &= preview.WriteSpawnedData(writer);
                    }
                    long end = writer.BaseStream.Position;
                    writer.BaseStream.Seek(start, SeekOrigin.Begin);
                    ((BinaryWriter)writer).Write(end);
                    writer.BaseStream.Seek(end, SeekOrigin.Begin);
                    writer.Flush();
                    if (!ok)
                    {
                        CoopPlugin.Log.LogError("The game reported a failure while writing the ship (full=" + full + ").");
                        return null;
                    }
                    return ms.ToArray();
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("Exception writing ship: " + ex);
                return null;
            }
        }

        private static byte[] Compress(byte[] raw)
        {
            using (var outMs = new MemoryStream(raw.Length / 3 + 1024))
            {
                using (var gz = new GZipStream(outMs, CompressionMode.Compress, true))
                {
                    gz.Write(raw, 0, raw.Length);
                }
                return outMs.ToArray();
            }
        }

        private static byte[] Decompress(byte[] packed, int rawLength)
        {
            var result = new byte[rawLength];
            using (var inMs = new MemoryStream(packed))
            using (var gz = new GZipStream(inMs, CompressionMode.Decompress))
            {
                int read = 0;
                while (read < rawLength)
                {
                    int n = gz.Read(result, read, rawLength - read);
                    if (n <= 0)
                    {
                        break;
                    }
                    read += n;
                }
                if (read != rawLength)
                {
                    throw new IOException($"Ship data truncated ({read}/{rawLength} bytes).");
                }
            }
            return result;
        }

        // ================================================================== client

        public void ClientOnConnected()
        {
            mSentReady = false;
            mReadySentAt = -100f;
        }

        /// <summary>Client: throw away our copy and ask the host for a fresh one.</summary>
        public void ClientRequestReload()
        {
            mLoadAbort = true;
            if (mLoadRoutine != null)
            {
                mMgr.StopCoroutine(mLoadRoutine);
                mLoadRoutine = null;
            }
            mRxTransfer = -1;
            mRxData = null;
            NetRegistry.Clear();
            mMgr.Events.Reset();
            mMgr.Poses.Reset();
            mMgr.MyWorld = WorldState.WaitingForShip;
            var w = mMgr.Writer.Begin(Msg.ClientReady);
            w.Write(true);
            mMgr.SendToHost(mMgr.Writer.ToArray(), true);
            mSentReady = true;
            mReadySentAt = Time.unscaledTime;
            mMgr.Notify("Asking the host for their ship again...");
        }

        private void ClientTick()
        {
            InFlight.RemoveAll(t => t == null || t.IsCompleted);
            bool ready = GameInfo.InBay && GameInfo.IsFreePlay;
            if (ready != mSentReady || (ready && mMgr.MyWorld == WorldState.NotReady))
            {
                if (Time.unscaledTime - mReadySentAt > 1f)
                {
                    var w = mMgr.Writer.Begin(Msg.ClientReady);
                    w.Write(ready);
                    mMgr.SendToHost(mMgr.Writer.ToArray(), true);
                    mSentReady = ready;
                    mReadySentAt = Time.unscaledTime;
                    if (ready)
                    {
                        if (mMgr.MyWorld == WorldState.NotReady || mMgr.MyWorld == WorldState.Failed)
                        {
                            mMgr.MyWorld = WorldState.WaitingForShip;
                        }
                    }
                    else
                    {
                        ClientLeftWorld();
                    }
                }
            }
            if (!ready && mMgr.MyWorld != WorldState.NotReady)
            {
                mLoadAbort = true;
                ClientLeftWorld();
            }
            // If our copy of the ship vanished (e.g. the Free Play ship was sold), fetch it again.
            if (mMgr.MyWorld == WorldState.Synced && ready && !GameInfo.ShipBusy && ModuleService.Instance?.CurrentShipPreview == null)
            {
                if (mShipGoneSince < 0f)
                {
                    mShipGoneSince = Time.unscaledTime;
                }
                else if (Time.unscaledTime - mShipGoneSince > 2f)
                {
                    mShipGoneSince = -1f;
                    ClientRequestReload();
                }
            }
            else
            {
                mShipGoneSince = -1f;
            }
        }

        private void ClientLeftWorld()
        {
            if (mMgr.MyWorld == WorldState.Synced || mMgr.MyWorld == WorldState.Receiving)
            {
                CoopPlugin.Log.LogInfo("Left the shared world (not in a Free Play bay).");
            }
            mMgr.MyWorld = WorldState.NotReady;
            mRxTransfer = -1;
            mRxData = null;
            NetRegistry.Clear();
            mMgr.Events.Reset();
            mMgr.Poses.Reset();
        }

        public void ClientOnMessage(Msg type, BinaryReader r)
        {
            switch (type)
            {
                case Msg.ShipBegin:
                {
                    int transferId = r.ReadInt32();
                    int total = r.ReadInt32();
                    int rawLen = r.ReadInt32();
                    int chunkCount = r.ReadInt32();
                    bool full = r.ReadBoolean();
                    if (total <= 0 || total > kMaxTransferBytes || rawLen <= 0 || rawLen > kMaxRawBytes ||
                        chunkCount != (total + kChunkSize - 1) / kChunkSize)
                    {
                        CoopPlugin.Log.LogWarning($"Ignoring a ship transfer with invalid sizes ({total} / {rawLen} bytes, {chunkCount} chunks).");
                        return;
                    }
                    if (!InFreePlayBay)
                    {
                        // We left Free Play after asking; never load the host's ship anywhere else.
                        mRxTransfer = -1;
                        mRxData = null;
                        return;
                    }
                    mRxTransfer = transferId;
                    mRxRaw = rawLen;
                    mRxChunks = chunkCount;
                    mRxFull = full;
                    mRxData = new byte[total];
                    mRxChunksGot = 0;
                    mRxChunkSeen = new bool[chunkCount];
                    mRxTable = new List<TableEntry>();
                    mLoadAbort = true;
                    if (mLoadRoutine != null)
                    {
                        mMgr.StopCoroutine(mLoadRoutine);
                        mLoadRoutine = null;
                    }
                    NetRegistry.Clear();
                    mMgr.Events.Reset();
                    mMgr.Poses.Reset();
                    mMgr.MyWorld = WorldState.Receiving;
                    mMgr.Notify($"Receiving the host's ship ({total / 1024} KB)...");
                    break;
                }
                case Msg.ShipChunk:
                {
                    int id = r.ReadInt32();
                    int index = r.ReadInt32();
                    int len = r.ReadInt32();
                    if (id != mRxTransfer || mRxData == null)
                    {
                        return;
                    }
                    if (index < 0 || index >= mRxChunks || len < 0 || (long)index * kChunkSize + len > mRxData.Length)
                    {
                        CoopPlugin.Log.LogWarning("Ignoring an invalid ship chunk.");
                        return;
                    }
                    int off = index * kChunkSize;
                    int got = r.Read(mRxData, off, len);
                    if (got == len && mRxChunkSeen != null && !mRxChunkSeen[index])
                    {
                        mRxChunkSeen[index] = true;
                        mRxChunksGot++;
                    }
                    break;
                }
                case Msg.ShipTable:
                {
                    int id = r.ReadInt32();
                    if (id != mRxTransfer || mRxTable == null)
                    {
                        return;
                    }
                    int n = r.ReadInt32();
                    if (n < 0 || n > 100000 || mRxTable.Count + n > kMaxTableEntries)
                    {
                        CoopPlugin.Log.LogWarning("Ignoring an invalid ship table.");
                        return;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        mRxTable.Add(new TableEntry
                        {
                            NetId = r.ReadUInt32(),
                            ShipMemberId = r.ReadUInt64(),
                            Position = r.ReadVector3()
                        });
                    }
                    break;
                }
                case Msg.ShipEnd:
                {
                    int id = r.ReadInt32();
                    if (id != mRxTransfer || mRxData == null)
                    {
                        return;
                    }
                    if (!InFreePlayBay)
                    {
                        mRxTransfer = -1;
                        mRxData = null;
                        return;
                    }
                    if (mRxChunksGot != mRxChunks)
                    {
                        ClientFail($"ship download incomplete ({mRxChunksGot}/{mRxChunks} chunks)", requestLite: false);
                        return;
                    }
                    byte[] packed = mRxData;
                    int rawLen = mRxRaw;
                    mRxData = null;
                    mLoadAbort = false;
                    mMgr.MyWorld = WorldState.Loading;
                    Task<byte[]> unpack = Task.Run(() => Decompress(packed, rawLen));
                    List<TableEntry> table = mRxTable;
                    mRxTable = null; // the load owns it now; late table messages are ignored
                    mRxChunkSeen = null;
                    mLoadRoutine = mMgr.StartCoroutine(LoadShipRoutine(unpack, table, mRxFull, mRxTransfer));
                    break;
                }
                case Msg.ShipFailed:
                {
                    int id = r.ReadInt32();
                    string why = r.ReadStr();
                    mLoadAbort = true;
                    mRxTransfer = -1;
                    mRxData = null;
                    mMgr.MyWorld = WorldState.Failed;
                    mMgr.Notify("Could not join the host's ship: " + why);
                    break;
                }
                case Msg.ShipCleared:
                {
                    CoopPlugin.Log.LogInfo("Host cleared their ship.");
                    mMgr.Career.OnHostShipCleared();
                    mRxTransfer = -1;
                    mRxData = null;
                    if (mMgr.MyWorld != WorldState.NotReady)
                    {
                        mMgr.MyWorld = WorldState.WaitingForShip;
                    }
                    mLoadAbort = true;
                    NetRegistry.Clear();
                    mMgr.Events.Reset();
                    mMgr.Poses.Reset();
                    mMgr.Notify("The host's ship is gone. Waiting for their next ship...");
                    break;
                }
            }
        }

        private void ClientFail(string why, bool requestLite)
        {
            int transfer = mRxTransfer;
            CoopPlugin.Log.LogError("Ship load failed: " + why);
            NetRegistry.Clear();
            mMgr.Events.Reset();
            mMgr.Poses.Reset();
            if (requestLite)
            {
                mMgr.Notify("The full ship copy failed to load; asking the host for a basic copy...");
                mMgr.MyWorld = WorldState.WaitingForShip;
                var w = mMgr.Writer.Begin(Msg.ShipRequestLite);
                w.Write(transfer);
                mMgr.SendToHost(mMgr.Writer.ToArray(), true);
                return;
            }
            mMgr.MyWorld = WorldState.Failed;
            mMgr.Notify("Could not load the host's ship: " + why);
            var w2 = mMgr.Writer.Begin(Msg.ShipLoaded);
            w2.Write(transfer);
            w2.Write(false);
            w2.WriteStr(why);
            mMgr.SendToHost(mMgr.Writer.ToArray(), true);
        }

        /// <summary>
        /// The host's deployed demo charges come along in the save data, but they belong to the host's detonator.
        /// Remove our copies so our detonate button can't set them off; the host's detonation reaches us as splits.
        /// </summary>
        private static void RemoveLoadedDemoCharges()
        {
            try
            {
                if (!GameInfo.HasWorld)
                {
                    return;
                }
                Unity.Entities.EntityManager em = GameInfo.EM;
                using (Unity.Entities.EntityQuery q = em.CreateEntityQuery(Unity.Entities.ComponentType.ReadOnly<DemoCharge>()))
                using (Unity.Collections.NativeArray<Unity.Entities.Entity> charges = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                {
                    int n = 0;
                    foreach (Unity.Entities.Entity e in charges)
                    {
                        if (DestroyObjectsSystem.TryMarkForDestruction(em, e))
                        {
                            n++;
                        }
                    }
                    if (n > 0)
                    {
                        CoopPlugin.Log.LogInfo($"Removed {n} demo charge(s) that belong to the host.");
                    }
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogWarning("Could not clean up demo charges: " + ex.Message);
            }
        }

        private static void UnloadIfLoaded(Task<ShipPreview> createTask)
        {
            try
            {
                if (createTask != null && createTask.Status == TaskStatus.RanToCompletion && createTask.Result != null)
                {
                    createTask.Result.UnloadModuleAssets();
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogWarning("Could not unload an abandoned ship preview: " + ex.Message);
            }
        }

        private static IEnumerator WaitTask(Task task, float timeout)
        {
            float t0 = Time.unscaledTime;
            while (!task.IsCompleted && Time.unscaledTime - t0 < timeout)
            {
                yield return null;
            }
        }

        private IEnumerator LoadShipRoutine(Task<byte[]> unpack, List<TableEntry> table, bool full, int transfer)
        {
            yield return WaitTask(unpack, 120f);
            if (mLoadAbort || transfer != mRxTransfer)
            {
                yield break;
            }
            if (unpack.Status != TaskStatus.RanToCompletion || unpack.Result == null)
            {
                CoopPlugin.Log.LogError("Ship decompress failed: " + unpack.Exception);
                ClientFail("ship data was corrupted", requestLite: false);
                yield break;
            }
            byte[] raw = unpack.Result;

            // Wait until we are in a bay and nothing else is spawning.
            float waitStart = Time.unscaledTime;
            while (!(InFreePlayBay && !GameInfo.ShipBusy))
            {
                if (mLoadAbort || transfer != mRxTransfer || (GameInfo.InBay && !GameInfo.IsFreePlay))
                {
                    yield break;
                }
                if (Time.unscaledTime - waitStart > 120f)
                {
                    ClientFail("timed out waiting to be in a bay", false);
                    yield break;
                }
                yield return null;
            }

            ShipPreview preview = null;
            string path = Path.Combine(Paths.CachePath, $"ShipbreakerCoop_ship_{transfer}.bin");
            Task<ShipPreview> createTask;
            try
            {
                if (full)
                {
                    Directory.CreateDirectory(Paths.CachePath);
                    foreach (string f in Directory.GetFiles(Paths.CachePath, "ShipbreakerCoop_ship_*.bin"))
                    {
                        if (f == path)
                        {
                            continue;
                        }
                        try
                        {
                            File.Delete(f);
                        }
                        catch (IOException)
                        {
                        }
                        catch (UnauthorizedAccessException)
                        {
                        }
                    }
                    File.WriteAllBytes(path, raw);
                    SyncGuard++;
                    try
                    {
                        createTask = ShipPreview.CreateFromFileAsync(path, false);
                    }
                    finally
                    {
                        SyncGuard--;
                    }
                }
                else
                {
                    // A memory stream makes the game spawn a fresh copy instead of reading saved entities.
                    var reader = new LynxBinaryReader(new MemoryStream(raw, false));
                    SyncGuard++;
                    try
                    {
                        createTask = ShipPreview.CreateFromStreamAsync(reader);
                    }
                    finally
                    {
                        SyncGuard--;
                    }
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("Could not start reading the ship: " + ex);
                ClientFail("could not read the ship data", requestLite: full);
                yield break;
            }
            InFlight.RemoveAll(t => t == null || t.IsCompleted);
            InFlight.Add(createTask);
            yield return WaitTask(createTask, 120f);
            if (mLoadAbort || transfer != mRxTransfer)
            {
                UnloadIfLoaded(createTask);
                yield break;
            }
            if (createTask.Status == TaskStatus.RanToCompletion)
            {
                preview = createTask.Result;
            }
            else if (createTask.Exception != null)
            {
                CoopPlugin.Log.LogError("Reading the ship threw: " + createTask.Exception);
            }
            if (preview == null)
            {
                ClientFail("the game could not read the host's ship", requestLite: full);
                yield break;
            }

            while (GameInfo.ShipBusy && InFreePlayBay && !mLoadAbort && transfer == mRxTransfer)
            {
                yield return null;
            }
            if (mLoadAbort || transfer != mRxTransfer || !InFreePlayBay)
            {
                UnloadIfLoaded(createTask);
                yield break;
            }
            mMgr.Notify("Loading the host's ship...");
            ShipPreview current = ModuleService.Instance?.CurrentShipPreview;
            if (current != null)
            {
                Task<bool> despawn = null;
                try
                {
                    despawn = current.DespawnModuleAsync(true);
                }
                catch (Exception ex)
                {
                    CoopPlugin.Log.LogError("Despawning the local ship threw: " + ex);
                }
                if (despawn != null)
                {
                    yield return WaitTask(despawn, 60f);
                }
                yield return null;
                yield return null;
            }
            if (mLoadAbort || transfer != mRxTransfer)
            {
                UnloadIfLoaded(createTask);
                yield break;
            }
            if (!InFreePlayBay)
            {
                UnloadIfLoaded(createTask);
                ClientFail("left Free Play before the ship could load", false);
                yield break;
            }
            ModuleSpawnPoint spawnPoint = ModuleService.Instance?.CurrentSpawnPoint;
            if (spawnPoint == null)
            {
                ClientFail("no ship spawn point in this bay", false);
                yield break;
            }
            Task<bool> spawn = null;
            try
            {
                SyncGuard++;
                try
                {
                    spawn = preview.SpawnModuleAsync(spawnPoint.ToRigidTransform(), null, null, false);
                }
                finally
                {
                    SyncGuard--;
                }
                InFlight.RemoveAll(t => t == null || t.IsCompleted);
                InFlight.Add(spawn);
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("Spawning the host ship threw: " + ex);
            }
            if (spawn == null)
            {
                ClientFail("the ship could not be spawned", requestLite: full);
                yield break;
            }
            yield return WaitTask(spawn, 180f);
            if (mLoadAbort || transfer != mRxTransfer)
            {
                yield break;
            }
            bool spawned = spawn.Status == TaskStatus.RanToCompletion && spawn.Result;
            if (!spawned)
            {
                if (spawn.Exception != null)
                {
                    CoopPlugin.Log.LogError("Spawn task failed: " + spawn.Exception);
                }
                ClientFail("the ship could not be spawned", requestLite: full);
                yield break;
            }
            float t0 = Time.unscaledTime;
            while (!GameInfo.ShipReady && Time.unscaledTime - t0 < 60f)
            {
                yield return null;
            }
            // Give the hierarchy system a few frames to build its rigid bodies.
            for (int i = 0; i < 20; i++)
            {
                yield return null;
            }
            if (mLoadAbort || transfer != mRxTransfer)
            {
                yield break;
            }

            RemoveLoadedDemoCharges();
            NetRegistry.MatchFromTable(table, out int matched, out int localTotal, out float worst);
            string info = $"{matched}/{table.Count} parts matched";
            CoopPlugin.Log.LogInfo($"Ship loaded (full={full}). Matched {matched} of {table.Count} host parts; {localTotal} local parts; worst position error {worst:0.000} m.");
            if (table.Count > 0 && matched < table.Count * 0.5f)
            {
                CoopPlugin.Log.LogWarning("Less than half of the ship's parts could be matched; syncing will be partial.");
            }
            mMgr.MyWorld = WorldState.Synced;
            var w = mMgr.Writer.Begin(Msg.ShipLoaded);
            w.Write(transfer);
            w.Write(true);
            w.WriteStr(info);
            mMgr.SendToHost(mMgr.Writer.ToArray(), true);
            mMgr.Notify("You're aboard the host's ship!");
            mLoadRoutine = null;
            try
            {
                if (full && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
