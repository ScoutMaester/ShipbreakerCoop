using System;
using System.Collections.Generic;
using System.IO;
using Steamworks;
using UnityEngine;

namespace ShipbreakerCoop
{
    internal enum Role
    {
        None,
        Host,
        Client
    }

    /// <summary>Where a client is in getting the host's ship.</summary>
    internal enum WorldState
    {
        NotReady,       // not in a Free Play bay
        WaitingForShip, // ready, host has no ship to share yet
        Receiving,      // downloading the ship
        Loading,        // spawning the ship
        Synced,         // in the shared world
        Failed
    }

    internal sealed class Peer
    {
        public CSteamID Id;
        public byte Index;
        public string Name = "?";
        public bool Handshaken;
        public float LastHeard;
        public bool Ready;
        public bool InWorldStream;
        public WorldState World = WorldState.NotReady;
        public bool TriedLite;
        public readonly Queue<byte[]> Outbox = new Queue<byte[]>();
        public int OutboxBytes;

        /// <summary>While the ship snapshot is being compressed, world events for this peer wait here so they arrive after it.</summary>
        public bool Holding;
        public readonly List<byte[]> Held = new List<byte[]>();

        /// <summary>Snapshot transfer this peer is waiting on (0 = none) and the last one sent.</summary>
        public int PendingTransfer;
        public int LastTransfer;
    }

    /// <summary>Owns the session: roles, peers, message routing and the per-frame tick of every subsystem.</summary>
    internal sealed class CoopManager : MonoBehaviour
    {
        public static CoopManager Instance { get; private set; }

        public SteamNet Net { get; private set; }
        public Role Role { get; private set; } = Role.None;
        public readonly List<Peer> Peers = new List<Peer>();
        public Peer HostPeer { get; private set; }
        public byte MyIndex { get; private set; }
        public WorldState MyWorld { get; set; } = WorldState.NotReady;
        public string Status { get; private set; } = "Not connected";

        public ShipSync Ship { get; private set; }
        public EventSync Events { get; private set; }
        public PoseSync Poses { get; private set; }
        public GroupRepair Groups { get; private set; }
        public CareerSync Career { get; private set; }
        public InteractSync Interactions { get; private set; }
        public RemotePlayers Players { get; private set; }
        public CoopWindow Window { get; private set; }

        private readonly Dictionary<byte, string> mNames = new Dictionary<byte, string>();
        private readonly MsgWriter mW = new MsgWriter();
        private readonly List<KeyValuePair<float, string>> mToasts = new List<KeyValuePair<float, string>>();
        private CSteamID mPendingJoin = CSteamID.Nil;
        private bool mHelloSent;
        private float mHelloTime;
        private float mLastHeardHost;
        private float mJoinStarted;

        public bool IsConnected => Role == Role.Host ? Peers.Count > 0 : (Role == Role.Client && HostPeer != null && HostPeer.Handshaken);
        public bool IsHost => Role == Role.Host;
        public bool IsClient => Role == Role.Client;
        public static bool ClientSynced => Instance != null && Instance.Role == Role.Client && Instance.MyWorld == WorldState.Synced;
        public static bool HostWithWorldPeers => Instance != null && Instance.Role == Role.Host && Instance.AnyWorldPeers();

        public IReadOnlyList<KeyValuePair<float, string>> Toasts => mToasts;

        private void Awake()
        {
            Instance = this;
            Net = new SteamNet();
            Net.LobbyCreated += OnLobbyCreated;
            Net.LobbyEntered += OnLobbyEntered;
            Net.MemberLeft += OnMemberLeft;
            Net.PacketReceived += OnPacket;
            Net.AcceptSessionFrom = AcceptSession;
            Ship = new ShipSync(this);
            Events = new EventSync(this);
            Poses = new PoseSync(this);
            Groups = new GroupRepair(this);
            Career = new CareerSync(this);
            Interactions = new InteractSync(this);
            Players = new RemotePlayers(this);
            Window = new CoopWindow(this);
        }

        private void Start()
        {
            Events.RegisterGameHandlers();
            Interactions.RegisterGameHandlers();
            Players.RegisterGameHandlers();
        }

        private void OnDestroy()
        {
            try
            {
                Leave("Game closing");
            }
            catch (Exception)
            {
            }
        }

        private void OnApplicationQuit()
        {
            try
            {
                Leave("Game closing");
            }
            catch (Exception)
            {
            }
        }

        public string NameOf(byte index)
        {
            return mNames.TryGetValue(index, out string n) ? n : ("Player " + (index + 1));
        }

        public void Notify(string text)
        {
            CoopPlugin.Log.LogInfo("[notice] " + text);
            mToasts.Add(new KeyValuePair<float, string>(Time.unscaledTime, text));
            if (mToasts.Count > 6)
            {
                mToasts.RemoveAt(0);
            }
        }

        private bool AnyWorldPeers()
        {
            foreach (Peer p in Peers)
            {
                if (p.InWorldStream)
                {
                    return true;
                }
            }
            return false;
        }

        // ------------------------------------------------------------------ lifecycle

        private void Update()
        {
            Safe(Window.Update, "window");
            Net.TryInit();
            if (!Net.Initialized)
            {
                Status = "Waiting for Steam...";
                return;
            }
            CSteamID cmdLobby = Net.TakeCommandLineLobby();
            if (cmdLobby.IsValid())
            {
                RequestJoin(cmdLobby);
            }
            if (mPendingJoin.IsValid())
            {
                CSteamID lobby = mPendingJoin;
                mPendingJoin = CSteamID.Nil;
                DoJoin(lobby);
            }

            Net.Poll();
            Safe(TickSession, "session");
            Safe(Ship.Tick, "ship");
            Safe(Events.Tick, "events");
            Safe(Poses.Tick, "poses");
            Safe(Groups.Tick, "groups");
            Safe(Interactions.Tick, "interactions");
            Safe(TickCareer, "career");
            Safe(Players.Tick, "players");
            FlushOutboxes();
            SyncStats.Tick(Role == Role.Host ? NetRegistry.Active && AnyWorldPeers() : ClientSynced);
            mToasts.RemoveAll(t => Time.unscaledTime - t.Key > 8f);
        }

        private void TickCareer()
        {
            if (Role == Role.Host)
            {
                Career.HostTick();
            }
            else if (Role == Role.Client)
            {
                Career.ClientTick();
            }
            else if (CareerSync.ClientActive)
            {
                Career.Deactivate("not connected");
            }
        }

        private void FixedUpdate()
        {
            Safe(Poses.FixedTick, "poses-fixed");
        }

        private void OnGUI()
        {
            Safe(Players.DrawNameTags, "nametags");
            Safe(Window.Draw, "window-gui");
        }

        private static void Safe(Action a, string what)
        {
            try
            {
                a();
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError($"Error in {what}: {ex}");
            }
        }

        private void TickSession()
        {
            float now = Time.unscaledTime;
            if (Role == Role.Host)
            {
                Status = $"Hosting - {Peers.Count + 1} player(s)";
                for (int i = Peers.Count - 1; i >= 0; i--)
                {
                    if (now - Peers[i].LastHeard > 30f)
                    {
                        Notify($"{Peers[i].Name} timed out.");
                        RemovePeer(Peers[i]);
                    }
                }
            }
            else if (Role == Role.Client)
            {
                if (HostPeer == null)
                {
                    Status = "Joining lobby...";
                    if (now - mJoinStarted > 30f)
                    {
                        Notify("Could not join the lobby.");
                        Leave("Lobby join timed out");
                    }
                    return;
                }
                if (!HostPeer.Handshaken)
                {
                    Status = "Connecting to " + HostPeer.Name + "...";
                    if (!mHelloSent || now - mHelloTime > 3f)
                    {
                        SendHello();
                    }
                    if (now - mJoinStarted > 30f)
                    {
                        Notify("Could not reach the host. Check that you both have the mod installed.");
                        Leave("Connection timed out");
                    }
                    return;
                }
                if (now - mLastHeardHost > 30f)
                {
                    Notify("Lost connection to the host.");
                    Leave("Host timed out");
                    return;
                }
                Status = "Connected to " + HostPeer.Name + " - " + DescribeWorld(MyWorld);
            }
            else
            {
                Status = "Not connected";
            }
        }

        public static string DescribeWorld(WorldState s)
        {
            switch (s)
            {
                case WorldState.NotReady: return "load into Free Play to join the host's ship";
                case WorldState.WaitingForShip: return "waiting for the host's ship";
                case WorldState.Receiving: return "downloading ship";
                case WorldState.Loading: return "loading ship";
                case WorldState.Synced: return "in game";
                case WorldState.Failed: return "ship failed to load (see log)";
                default: return s.ToString();
            }
        }

        // ------------------------------------------------------------------ host / join / leave

        public void StartHosting()
        {
            if (!Net.Initialized)
            {
                Notify("Steam is not available.");
                return;
            }
            if (Role != Role.None)
            {
                Leave("Starting a new session");
            }
            Saves.SaveBackup.BeforeSession("hosting co-op");
            Ship.Reset(); // start from a clean slate even if an earlier attempt to host failed half way
            Role = Role.Host;
            MyIndex = 0;
            mNames.Clear();
            mNames[0] = Net.MyName;
            Status = "Creating lobby...";
            Net.CreateLobby(CoopPlugin.MaxPlayers.Value);
        }

        public void RequestJoin(CSteamID lobby)
        {
            mPendingJoin = lobby;
        }

        private void DoJoin(CSteamID lobby)
        {
            if (Role == Role.Host && Net.LobbyId == lobby)
            {
                return;
            }
            if (Role != Role.None)
            {
                Leave("Joining another session");
            }
            Saves.SaveBackup.BeforeSession("joining co-op");
            Role = Role.Client;
            MyWorld = WorldState.NotReady;
            HostPeer = null;
            mHelloSent = false;
            mJoinStarted = Time.unscaledTime;
            Status = "Joining lobby...";
            Net.JoinLobby(lobby);
        }

        public void Leave(string reason)
        {
            if (Role == Role.None && !Net.LobbyId.IsValid())
            {
                return;
            }
            CoopPlugin.Log.LogInfo("Leaving co-op session: " + reason);
            byte[] bye = new byte[] { (byte)Msg.Bye };
            foreach (Peer p in Peers)
            {
                Net.Send(p.Id, bye, bye.Length, true);
            }
            if (HostPeer != null && !Peers.Contains(HostPeer))
            {
                Net.Send(HostPeer.Id, bye, bye.Length, true);
            }
            foreach (Peer p in Peers)
            {
                Net.CloseSession(p.Id);
            }
            if (HostPeer != null)
            {
                Net.CloseSession(HostPeer.Id);
            }
            Net.LeaveLobby();
            Peers.Clear();
            HostPeer = null;
            Role = Role.None;
            MyWorld = WorldState.NotReady;
            mNames.Clear();
            Ship.Reset();
            Events.Reset();
            Poses.Reset();
            Career.Deactivate("left the co-op session");
            Career.Reset();
            Interactions.Reset();
            Players.Clear();
            NetRegistry.Clear();
            Status = "Not connected";
        }

        private void OnLobbyCreated(bool ok, string error)
        {
            if (!ok)
            {
                Notify(error ?? "Could not create a lobby.");
                Role = Role.None;
                return;
            }
            Notify("Lobby ready. Use \"Invite friends\" to bring people in.");
        }

        private void OnLobbyEntered(CSteamID lobby)
        {
            CSteamID owner = Net.LobbyOwner;
            if (owner == Net.Me)
            {
                if (Role != Role.Host)
                {
                    // We were the only one left in a lobby we joined; treat it as closed.
                    Leave("Lobby has no host");
                }
                return;
            }
            if (Role != Role.Client)
            {
                Saves.SaveBackup.BeforeSession("joining co-op");
                Role = Role.Client;
            }
            HostPeer = new Peer { Id = owner, Name = Net.NameOf(owner), LastHeard = Time.unscaledTime };
            mLastHeardHost = Time.unscaledTime;
            mJoinStarted = Time.unscaledTime;
            mNames.Clear();
            mNames[0] = HostPeer.Name;
            Notify("Joined " + HostPeer.Name + "'s lobby. Connecting...");
            SendHello();
        }

        private void SendHello()
        {
            if (HostPeer == null)
            {
                return;
            }
            var w = mW.Begin(Msg.Hello);
            w.Write(CoopPlugin.ProtocolVersion);
            w.WriteStr(Application.version);
            w.WriteStr(Net.MyName);
            byte[] data = mW.ToArray();
            Net.Send(HostPeer.Id, data, data.Length, true);
            mHelloSent = true;
            mHelloTime = Time.unscaledTime;
        }

        private void OnMemberLeft(CSteamID who)
        {
            if (Role == Role.Host)
            {
                Peer p = FindPeer(who);
                if (p != null)
                {
                    Notify(p.Name + " left.");
                    RemovePeer(p);
                }
            }
            else if (Role == Role.Client && HostPeer != null && who == HostPeer.Id)
            {
                Notify("The host closed the session.");
                Leave("Host left");
            }
        }

        public void OnPeerConnectionFailed(CSteamID who)
        {
            if (Role == Role.Client && HostPeer != null && who == HostPeer.Id && !HostPeer.Handshaken)
            {
                Notify("Could not connect to the host through Steam.");
            }
        }

        private bool AcceptSession(CSteamID from)
        {
            if (Role == Role.Host)
            {
                return Net.IsLobbyMember(from);
            }
            if (Role == Role.Client)
            {
                return HostPeer != null && from == HostPeer.Id;
            }
            return false;
        }

        private Peer FindPeer(CSteamID id)
        {
            foreach (Peer p in Peers)
            {
                if (p.Id == id)
                {
                    return p;
                }
            }
            return null;
        }

        private void RemovePeer(Peer p)
        {
            Peers.Remove(p);
            Net.CloseSession(p.Id);
            Players.Remove(p.Index);
            Poses.OnPeerRemoved(p);
            mNames.Remove(p.Index);
            BroadcastPeerList();
        }

        /// <summary>Host: stop sending world events to this peer and cancel any snapshot being prepared for it.</summary>
        public void StopWorldStream(Peer p)
        {
            p.InWorldStream = false;
            p.Holding = false;
            p.Held.Clear();
            p.PendingTransfer = 0;
        }

        // ------------------------------------------------------------------ sending

        public void SendReliable(Peer p, byte[] data)
        {
            if (p == null || data == null)
            {
                return;
            }
            p.Outbox.Enqueue(data);
            p.OutboxBytes += data.Length;
        }

        public void SendUnreliable(Peer p, byte[] data, int length)
        {
            if (p == null)
            {
                return;
            }
            Net.Send(p.Id, data, length, false);
        }

        public void SendToHost(byte[] data, bool reliable)
        {
            if (HostPeer == null || !HostPeer.Handshaken)
            {
                return;
            }
            if (reliable)
            {
                SendReliable(HostPeer, data);
            }
            else
            {
                Net.Send(HostPeer.Id, data, data.Length, false);
            }
        }

        /// <summary>Host: send to every client that is in (or joining) the shared world.</summary>
        public void BroadcastWorld(byte[] data, bool reliable, Peer except = null)
        {
            foreach (Peer p in Peers)
            {
                if (!p.InWorldStream || p == except)
                {
                    continue;
                }
                if (p.Holding)
                {
                    if (reliable)
                    {
                        p.Held.Add(data);
                    }
                    continue;
                }
                if (reliable)
                {
                    SendReliable(p, data);
                }
                else
                {
                    Net.Send(p.Id, data, data.Length, false);
                }
            }
        }

        /// <summary>Host: the snapshot for this peer is queued; release the events that happened meanwhile.</summary>
        public void ReleaseHeld(Peer p)
        {
            p.Holding = false;
            foreach (byte[] m in p.Held)
            {
                SendReliable(p, m);
            }
            p.Held.Clear();
        }

        /// <summary>Host: send to every handshaken client regardless of world state.</summary>
        public void BroadcastAll(byte[] data, bool reliable, Peer except = null)
        {
            foreach (Peer p in Peers)
            {
                if (!p.Handshaken || p == except)
                {
                    continue;
                }
                if (reliable)
                {
                    SendReliable(p, data);
                }
                else
                {
                    Net.Send(p.Id, data, data.Length, false);
                }
            }
        }

        private void FlushOutboxes()
        {
            int budget = 2 * 1024 * 1024;
            FlushPeer(HostPeer, ref budget);
            foreach (Peer p in Peers)
            {
                FlushPeer(p, ref budget);
            }
        }

        private void FlushPeer(Peer p, ref int budget)
        {
            if (p == null)
            {
                return;
            }
            while (p.Outbox.Count > 0 && budget > 0)
            {
                byte[] data = p.Outbox.Peek();
                if (!Net.Send(p.Id, data, data.Length, true))
                {
                    return; // Steam's buffer is full, try again next frame
                }
                p.Outbox.Dequeue();
                p.OutboxBytes -= data.Length;
                budget -= data.Length;
            }
        }

        public MsgWriter Writer => mW;

        // ------------------------------------------------------------------ receiving

        private void OnPacket(CSteamID from, byte[] buffer, int length, int channel)
        {
            Msg type = (Msg)buffer[0];
            Peer peer;
            if (Role == Role.Host)
            {
                peer = FindPeer(from);
                if (peer == null)
                {
                    if (type != Msg.Hello)
                    {
                        return;
                    }
                    if (!Net.IsLobbyMember(from))
                    {
                        CoopPlugin.Log.LogWarning($"Ignoring Hello from {from.m_SteamID}, not in our lobby.");
                        return;
                    }
                    peer = new Peer { Id = from, Name = Net.NameOf(from) };
                }
            }
            else if (Role == Role.Client)
            {
                if (HostPeer == null || from != HostPeer.Id)
                {
                    return;
                }
                peer = HostPeer;
                mLastHeardHost = Time.unscaledTime;
            }
            else
            {
                return;
            }
            peer.LastHeard = Time.unscaledTime;

            using (var ms = new MemoryStream(buffer, 1, length - 1, false))
            using (var r = new BinaryReader(ms))
            {
                switch (type)
                {
                    case Msg.Hello:
                        HostOnHello(peer, r);
                        break;
                    case Msg.Welcome:
                        ClientOnWelcome(r);
                        break;
                    case Msg.Reject:
                        string reason = r.ReadStr();
                        Notify("The host refused the connection: " + reason);
                        Leave("Rejected: " + reason);
                        break;
                    case Msg.PeerList:
                        ClientOnPeerList(r);
                        break;
                    case Msg.Bye:
                        if (Role == Role.Host)
                        {
                            Notify(peer.Name + " left.");
                            RemovePeer(peer);
                        }
                        else
                        {
                            Notify("The host ended the session.");
                            Leave("Host said bye");
                        }
                        break;
                    case Msg.Toast:
                        Notify(r.ReadStr());
                        break;
                    case Msg.PlayerState:
                        if (peer.Handshaken || Role == Role.Client)
                        {
                            Players.OnPlayerState(peer, buffer, length, r);
                        }
                        break;
                    default:
                        if (Role == Role.Host && !peer.Handshaken)
                        {
                            return;
                        }
                        RouteWorld(type, peer, r, buffer, length);
                        break;
                }
            }
        }

        private void RouteWorld(Msg type, Peer peer, BinaryReader r, byte[] buffer, int length)
        {
            switch (type)
            {
                case Msg.ClientReady:
                case Msg.ShipLoaded:
                case Msg.ShipRequestLite:
                    if (Role == Role.Host)
                    {
                        Ship.HostOnMessage(type, peer, r);
                    }
                    break;
                case Msg.ShipBegin:
                case Msg.ShipChunk:
                case Msg.ShipTable:
                case Msg.ShipEnd:
                case Msg.ShipCleared:
                case Msg.ShipFailed:
                    if (Role == Role.Client)
                    {
                        Ship.ClientOnMessage(type, r);
                    }
                    break;
                case Msg.Split:
                case Msg.Destroy:
                case Msg.Explode:
                case Msg.Dejoint:
                    if (Role == Role.Client)
                    {
                        Events.ClientOnWorldMessage(type, buffer, length);
                    }
                    break;
                case Msg.CutRequest:
                case Msg.StingerTick:
                case Msg.DejointRequest:
                    if (Role == Role.Host && peer.InWorldStream)
                    {
                        Events.HostOnClientAction(type, peer, r);
                    }
                    break;
                case Msg.StingerGlow:
                    if (Role == Role.Client)
                    {
                        Events.ClientOnStingerGlow(r);
                    }
                    break;
                case Msg.CareerState:
                    if (Role == Role.Client)
                    {
                        Career.ClientOnState(r);
                    }
                    break;
                case Msg.CareerSpend:
                    if (Role == Role.Host && peer.InWorldStream)
                    {
                        Career.HostOnSpend(peer, r);
                    }
                    break;
                case Msg.CareerDeath:
                    if (Role == Role.Host && peer.InWorldStream)
                    {
                        Career.HostOnDeath(peer);
                    }
                    break;
                case Msg.GroupQuery:
                    if (Role == Role.Host && peer.InWorldStream && NetRegistry.Active)
                    {
                        Groups.HostOnQuery(peer, r);
                    }
                    break;
                case Msg.GroupState:
                    if (Role == Role.Client)
                    {
                        Events.ClientOnWorldMessage(type, buffer, length); // in order with splits and joint breaks
                    }
                    break;
                case Msg.Interact:
                    if (Role == Role.Host && peer.InWorldStream && NetRegistry.Active)
                    {
                        Interactions.HostOnInteract(peer, r, buffer, length);
                    }
                    else if (Role == Role.Client)
                    {
                        Events.ClientOnWorldMessage(type, buffer, length); // after any cut the host made before it
                    }
                    break;
                case Msg.Poses:
                case Msg.PoseRest:
                    Poses.OnPoses(peer, type == Msg.PoseRest, r, buffer, length);
                    break;
            }
        }

        private void HostOnHello(Peer peer, BinaryReader r)
        {
            int protocol = r.ReadInt32();
            string build = r.ReadStr();
            string name = r.ReadStr();
            if (peer.Handshaken)
            {
                return;
            }
            string reject = null;
            if (protocol != CoopPlugin.ProtocolVersion)
            {
                reject = $"mod version mismatch (host protocol {CoopPlugin.ProtocolVersion}, yours {protocol}). Everyone needs the same mod version.";
            }
            else if (build != Application.version)
            {
                reject = $"game version mismatch (host {Application.version}, yours {build}). Update the game on both PCs.";
            }
            else if (Peers.Count + 1 >= CoopPlugin.MaxPlayers.Value)
            {
                reject = "the session is full.";
            }
            if (reject != null)
            {
                var wr = mW.Begin(Msg.Reject);
                wr.WriteStr(reject);
                byte[] data = mW.ToArray();
                Net.Send(peer.Id, data, data.Length, true);
                CoopPlugin.Log.LogWarning($"Rejected {name}: {reject}");
                return;
            }
            peer.Name = string.IsNullOrEmpty(name) ? Net.NameOf(peer.Id) : name;
            peer.Index = NextFreeIndex();
            peer.Handshaken = true;
            peer.LastHeard = Time.unscaledTime;
            Peers.Add(peer);
            mNames[peer.Index] = peer.Name;

            var w = mW.Begin(Msg.Welcome);
            w.Write(peer.Index);
            w.WriteStr(Net.MyName);
            SendReliable(peer, mW.ToArray());
            BroadcastPeerList();
            Notify(peer.Name + " joined.");
        }

        private byte NextFreeIndex()
        {
            for (byte i = 1; i < 255; i++)
            {
                bool used = false;
                foreach (Peer p in Peers)
                {
                    if (p.Index == i)
                    {
                        used = true;
                        break;
                    }
                }
                if (!used)
                {
                    return i;
                }
            }
            return 254;
        }

        private void BroadcastPeerList()
        {
            if (Role != Role.Host)
            {
                return;
            }
            var w = mW.Begin(Msg.PeerList);
            w.Write((byte)(Peers.Count + 1));
            w.Write(Net.Me.m_SteamID);
            w.Write((byte)0);
            w.WriteStr(Net.MyName);
            foreach (Peer p in Peers)
            {
                w.Write(p.Id.m_SteamID);
                w.Write(p.Index);
                w.WriteStr(p.Name);
            }
            BroadcastAll(mW.ToArray(), true);
        }

        private void ClientOnWelcome(BinaryReader r)
        {
            MyIndex = r.ReadByte();
            string hostName = r.ReadStr();
            HostPeer.Handshaken = true;
            HostPeer.Name = hostName;
            mNames[0] = hostName;
            mNames[MyIndex] = Net.MyName;
            Notify("Connected to " + hostName + ".");
            Ship.ClientOnConnected();
        }

        private void ClientOnPeerList(BinaryReader r)
        {
            int n = r.ReadByte();
            var present = new HashSet<byte>();
            mNames.Clear();
            for (int i = 0; i < n; i++)
            {
                r.ReadUInt64();
                byte idx = r.ReadByte();
                string name = r.ReadStr();
                mNames[idx] = name;
                present.Add(idx);
            }
            Players.RemoveAllExcept(present);
        }
    }
}
