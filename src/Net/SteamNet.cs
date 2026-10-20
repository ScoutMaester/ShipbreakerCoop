using System;
using System.Collections.Generic;
using BBI.Unity.Game;
using Steamworks;
using UnityEngine;

namespace ShipbreakerCoop
{
    /// <summary>
    /// Steam lobby + classic Steam P2P transport. Steam relays traffic, so nobody needs to open ports.
    /// Callbacks are dispatched by the game's own SteamManager (it calls SteamAPI.RunCallbacks every frame).
    /// </summary>
    internal sealed class SteamNet
    {
        private const string kLobbyKey = "sbcoop";

        public bool Initialized { get; private set; }
        public CSteamID LobbyId { get; private set; } = CSteamID.Nil;
        public CSteamID LobbyOwner => LobbyId.IsValid() ? SteamMatchmaking.GetLobbyOwner(LobbyId) : CSteamID.Nil;
        public CSteamID Me => Initialized ? SteamUser.GetSteamID() : CSteamID.Nil;
        public string MyName => Initialized ? SteamFriends.GetPersonaName() : "Player";

        public event Action<bool, string> LobbyCreated;
        public event Action<CSteamID> LobbyEntered;
        public event Action<CSteamID> MemberLeft;
        public event Action<CSteamID, byte[], int, int> PacketReceived;

        /// <summary>Who we accept P2P sessions from. Set by CoopManager.</summary>
        public Func<CSteamID, bool> AcceptSessionFrom;

        private Callback<LobbyEnter_t> mLobbyEnter;
        private Callback<GameLobbyJoinRequested_t> mJoinRequested;
        private Callback<GameRichPresenceJoinRequested_t> mRichPresenceJoin;
        private Callback<LobbyChatUpdate_t> mChatUpdate;
        private Callback<P2PSessionRequest_t> mSessionRequest;
        private Callback<P2PSessionConnectFail_t> mSessionFail;
        private CallResult<LobbyCreated_t> mLobbyCreatedResult;

        private byte[] mRecvBuffer = new byte[64 * 1024];
        private bool mCheckedCommandLine;
        private float mNextInitCheck;
        private static System.Reflection.FieldInfo sInstanceField;

        public void TryInit()
        {
            if (Initialized)
            {
                return;
            }
            if (Time.unscaledTime < mNextInitCheck)
            {
                return;
            }
            mNextInitCheck = Time.unscaledTime + 1f;
            bool steamReady;
            try
            {
                // Don't be the one to create the game's SteamManager; wait until the game has done it.
                if (sInstanceField == null)
                {
                    sInstanceField = HarmonyLib.AccessTools.Field(typeof(SteamManager), "s_instance");
                }
                bool exists = sInstanceField == null || sInstanceField.GetValue(null) != null;
                steamReady = (exists || Time.unscaledTime > 60f) && SteamManager.Initialized;
            }
            catch (Exception)
            {
                steamReady = false;
            }
            if (!steamReady)
            {
                return;
            }
            mLobbyEnter = Callback<LobbyEnter_t>.Create(OnLobbyEnter);
            mJoinRequested = Callback<GameLobbyJoinRequested_t>.Create(OnJoinRequested);
            mRichPresenceJoin = Callback<GameRichPresenceJoinRequested_t>.Create(OnRichPresenceJoin);
            mChatUpdate = Callback<LobbyChatUpdate_t>.Create(OnChatUpdate);
            mSessionRequest = Callback<P2PSessionRequest_t>.Create(OnSessionRequest);
            mSessionFail = Callback<P2PSessionConnectFail_t>.Create(OnSessionFail);
            mLobbyCreatedResult = CallResult<LobbyCreated_t>.Create(OnLobbyCreated);
            SteamNetworking.AllowP2PPacketRelay(true);
            Initialized = true;
            CoopPlugin.Log.LogInfo($"Steam ready. You are {MyName} ({Me.m_SteamID}).");
        }

        /// <summary>When Steam launches the game from a "Join Game" click, the lobby id is on the command line.</summary>
        public CSteamID TakeCommandLineLobby()
        {
            if (mCheckedCommandLine)
            {
                return CSteamID.Nil;
            }
            mCheckedCommandLine = true;
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "+connect_lobby" && ulong.TryParse(args[i + 1], out ulong id))
                {
                    return new CSteamID(id);
                }
            }
            return CSteamID.Nil;
        }

        public void CreateLobby(int maxMembers)
        {
            if (!Initialized)
            {
                LobbyCreated?.Invoke(false, "Steam is not running.");
                return;
            }
            LeaveLobby();
            SteamAPICall_t call = SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, maxMembers);
            mLobbyCreatedResult.Set(call);
        }

        public void JoinLobby(CSteamID lobby)
        {
            if (!Initialized || !lobby.IsValid())
            {
                return;
            }
            if (LobbyId == lobby)
            {
                return;
            }
            LeaveLobby();
            CoopPlugin.Log.LogInfo($"Joining lobby {lobby.m_SteamID}...");
            SteamMatchmaking.JoinLobby(lobby);
        }

        public void LeaveLobby()
        {
            if (!Initialized)
            {
                return;
            }
            if (LobbyId.IsValid())
            {
                SteamMatchmaking.LeaveLobby(LobbyId);
                CoopPlugin.Log.LogInfo("Left lobby.");
            }
            LobbyId = CSteamID.Nil;
            try
            {
                SteamFriends.ClearRichPresence();
            }
            catch (Exception)
            {
            }
        }

        public void OpenInviteDialog()
        {
            if (Initialized && LobbyId.IsValid())
            {
                SteamFriends.ActivateGameOverlayInviteDialog(LobbyId);
            }
        }

        public List<CSteamID> GetLobbyMembers()
        {
            var list = new List<CSteamID>();
            if (!Initialized || !LobbyId.IsValid())
            {
                return list;
            }
            int n = SteamMatchmaking.GetNumLobbyMembers(LobbyId);
            for (int i = 0; i < n; i++)
            {
                list.Add(SteamMatchmaking.GetLobbyMemberByIndex(LobbyId, i));
            }
            return list;
        }

        public bool IsLobbyMember(CSteamID id)
        {
            foreach (CSteamID m in GetLobbyMembers())
            {
                if (m == id)
                {
                    return true;
                }
            }
            return false;
        }

        public string NameOf(CSteamID id)
        {
            if (!Initialized)
            {
                return "?";
            }
            return id == Me ? MyName : SteamFriends.GetFriendPersonaName(id);
        }

        public bool Send(CSteamID to, byte[] data, int length, bool reliable)
        {
            if (!Initialized)
            {
                return false;
            }
            EP2PSend type = reliable ? EP2PSend.k_EP2PSendReliable : EP2PSend.k_EP2PSendUnreliableNoDelay;
            return SteamNetworking.SendP2PPacket(to, data, (uint)length, type, reliable ? Channels.Reliable : Channels.Unreliable);
        }

        public void CloseSession(CSteamID with)
        {
            if (Initialized)
            {
                SteamNetworking.CloseP2PSessionWithUser(with);
            }
        }

        public void Poll()
        {
            if (!Initialized)
            {
                return;
            }
            PollChannel(Channels.Reliable);
            PollChannel(Channels.Unreliable);
        }

        private void PollChannel(int channel)
        {
            int guard = 0;
            while (guard++ < 4096 && SteamNetworking.IsP2PPacketAvailable(out uint size, channel))
            {
                if (size > mRecvBuffer.Length)
                {
                    mRecvBuffer = new byte[Math.Max((int)size, mRecvBuffer.Length * 2)];
                }
                if (!SteamNetworking.ReadP2PPacket(mRecvBuffer, (uint)mRecvBuffer.Length, out uint read, out CSteamID from, channel))
                {
                    break;
                }
                if (read == 0)
                {
                    continue;
                }
                try
                {
                    PacketReceived?.Invoke(from, mRecvBuffer, (int)read, channel);
                }
                catch (Exception ex)
                {
                    CoopPlugin.Log.LogError($"Error handling packet {(Msg)mRecvBuffer[0]} from {from.m_SteamID}: {ex}");
                }
            }
        }

        private void OnLobbyCreated(LobbyCreated_t result, bool ioFailure)
        {
            if (ioFailure || result.m_eResult != EResult.k_EResultOK)
            {
                CoopPlugin.Log.LogError($"Lobby creation failed: {result.m_eResult} (ioFailure={ioFailure})");
                LobbyCreated?.Invoke(false, "Steam could not create a lobby (" + result.m_eResult + ").");
                return;
            }
            LobbyId = new CSteamID(result.m_ulSteamIDLobby);
            SteamMatchmaking.SetLobbyData(LobbyId, kLobbyKey, CoopPlugin.ProtocolVersion.ToString());
            SteamMatchmaking.SetLobbyData(LobbyId, "host", MyName);
            SetRichPresence();
            CoopPlugin.Log.LogInfo($"Lobby created: {LobbyId.m_SteamID}");
            LobbyCreated?.Invoke(true, null);
        }

        private void SetRichPresence()
        {
            try
            {
                SteamFriends.SetRichPresence("connect", "+connect_lobby " + LobbyId.m_SteamID);
                SteamFriends.SetRichPresence("status", "Shipbreaker co-op");
            }
            catch (Exception)
            {
            }
        }

        private void OnLobbyEnter(LobbyEnter_t ev)
        {
            var entered = new CSteamID(ev.m_ulSteamIDLobby);
            CoopManager mgr = CoopManager.Instance;
            // 1 == k_EChatRoomEnterResponseSuccess
            if (ev.m_EChatRoomEnterResponse != 1)
            {
                CoopPlugin.Log.LogWarning($"Could not enter lobby {ev.m_ulSteamIDLobby} (response {ev.m_EChatRoomEnterResponse}).");
                if (mgr != null && mgr.IsClient && mgr.HostPeer == null)
                {
                    mgr.Notify("Could not join that lobby. It may be full or closed.");
                    mgr.Leave("Lobby enter failed");
                }
                return;
            }
            if (mgr != null && mgr.IsHost && SteamMatchmaking.GetLobbyOwner(entered) != Me)
            {
                // A join we started earlier finished after we chose to host: leave it, keep our own lobby.
                SteamMatchmaking.LeaveLobby(entered);
                CoopPlugin.Log.LogWarning("Left a lobby whose join finished after we started hosting.");
                return;
            }
            LobbyId = entered;
            SetRichPresence();
            CoopPlugin.Log.LogInfo($"Entered lobby {LobbyId.m_SteamID}, owner {LobbyOwner.m_SteamID}");
            LobbyEntered?.Invoke(LobbyId);
        }

        private void OnJoinRequested(GameLobbyJoinRequested_t ev)
        {
            CoopPlugin.Log.LogInfo($"Steam join request for lobby {ev.m_steamIDLobby.m_SteamID} (from {ev.m_steamIDFriend.m_SteamID})");
            CoopManager.Instance?.RequestJoin(ev.m_steamIDLobby);
        }

        private void OnRichPresenceJoin(GameRichPresenceJoinRequested_t ev)
        {
            string connect = ev.m_rgchConnect ?? string.Empty;
            const string prefix = "+connect_lobby ";
            int idx = connect.IndexOf(prefix, StringComparison.Ordinal);
            if (idx >= 0 && ulong.TryParse(connect.Substring(idx + prefix.Length).Trim(), out ulong id))
            {
                CoopManager.Instance?.RequestJoin(new CSteamID(id));
            }
        }

        private void OnChatUpdate(LobbyChatUpdate_t ev)
        {
            if (ev.m_ulSteamIDLobby != LobbyId.m_SteamID)
            {
                return;
            }
            // 0x2 left, 0x4 disconnected, 0x8 kicked, 0x10 banned
            const uint leftMask = 0x2 | 0x4 | 0x8 | 0x10;
            if ((ev.m_rgfChatMemberStateChange & leftMask) != 0)
            {
                MemberLeft?.Invoke(new CSteamID(ev.m_ulSteamIDUserChanged));
            }
        }

        private void OnSessionRequest(P2PSessionRequest_t ev)
        {
            bool accept = AcceptSessionFrom != null && AcceptSessionFrom(ev.m_steamIDRemote);
            CoopPlugin.Verbose($"P2P session request from {ev.m_steamIDRemote.m_SteamID}: {(accept ? "accepted" : "ignored")}");
            if (accept)
            {
                SteamNetworking.AcceptP2PSessionWithUser(ev.m_steamIDRemote);
            }
        }

        private void OnSessionFail(P2PSessionConnectFail_t ev)
        {
            CoopPlugin.Log.LogWarning($"P2P connection to {ev.m_steamIDRemote.m_SteamID} failed (error {ev.m_eP2PSessionError}).");
            CoopManager.Instance?.OnPeerConnectionFailed(ev.m_steamIDRemote);
        }
    }
}
