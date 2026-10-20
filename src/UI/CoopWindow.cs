using System;
using System.Collections.Generic;
using BBI.Unity.Game;
using UnityEngine;

namespace ShipbreakerCoop
{
    /// <summary>The F7 window, status line and notifications (IMGUI so it needs no game assets).</summary>
    internal sealed class CoopWindow
    {
        private const int kWindowId = 0x5B0C0;

        private readonly CoopManager mMgr;
        private bool mVisible;
        private Rect mRect = new Rect(60f, 80f, 440f, 10f);
        private bool mBlockedInput;
        private CursorLockMode mPrevLock;
        private bool mPrevVisible;
        private GUIStyle mHud;
        private GUIStyle mToast;
        private GUIStyle mSmall;

        public CoopWindow(CoopManager mgr)
        {
            mMgr = mgr;
        }

        public bool Visible => mVisible;

        public void Update()
        {
            if (Input.GetKeyDown(CoopPlugin.MenuKey.Value))
            {
                SetVisible(!mVisible);
            }
            if (mVisible)
            {
                if (Cursor.lockState != CursorLockMode.None)
                {
                    Cursor.lockState = CursorLockMode.None;
                }
                Cursor.visible = true;
                if (!mBlockedInput && ActionBlockerService.Instance != null)
                {
                    ActionBlockerService.Instance.BlockAnyAndAllActions();
                    mBlockedInput = true;
                }
            }
        }

        private void SetVisible(bool visible)
        {
            if (visible == mVisible)
            {
                return;
            }
            mVisible = visible;
            if (visible)
            {
                mPrevLock = Cursor.lockState;
                mPrevVisible = Cursor.visible;
            }
            else
            {
                if (mBlockedInput)
                {
                    try
                    {
                        ActionBlockerService.Instance?.UnBlockAnyAndAllActions();
                    }
                    catch (Exception)
                    {
                    }
                    mBlockedInput = false;
                }
                if (GameSession.CurrentGameState == GameSession.GameState.Gameplay)
                {
                    Cursor.lockState = CursorLockMode.Locked;
                    Cursor.visible = false;
                }
                else
                {
                    Cursor.lockState = mPrevLock;
                    Cursor.visible = mPrevVisible;
                }
            }
        }

        private void EnsureStyles()
        {
            if (mHud != null)
            {
                return;
            }
            mHud = new GUIStyle(GUI.skin.label) { fontSize = 13, fontStyle = FontStyle.Bold };
            mHud.normal.textColor = new Color(1f, 0.75f, 0.3f);
            mToast = new GUIStyle(GUI.skin.box) { fontSize = 14, alignment = TextAnchor.MiddleLeft, wordWrap = true };
            mToast.normal.textColor = Color.white;
            mToast.padding = new RectOffset(10, 10, 6, 6);
            mSmall = new GUIStyle(GUI.skin.label) { fontSize = 11, wordWrap = true };
            mSmall.normal.textColor = new Color(0.8f, 0.8f, 0.8f);
        }

        public void Draw()
        {
            EnsureStyles();
            DrawHud();
            DrawToasts();
            if (mVisible)
            {
                mRect = GUILayout.Window(kWindowId, mRect, DrawWindow, CoopPlugin.Name + " " + CoopPlugin.Version, GUILayout.Width(440f));
            }
        }

        private void DrawHud()
        {
            if (!CoopPlugin.ShowHud.Value || mMgr.Role == Role.None)
            {
                return;
            }
            string text = "CO-OP  " + mMgr.Status + "   [" + CoopPlugin.MenuKey.Value + "]";
            if (CareerSync.ClientActive && !string.IsNullOrEmpty(mMgr.Career.HostMoneyText))
            {
                text += "     Host's account - " + mMgr.Career.HostMoneyText;
            }
            GUI.Label(new Rect(12f, 8f, 900f, 22f), text, mHud);
        }

        private void DrawToasts()
        {
            IReadOnlyList<KeyValuePair<float, string>> toasts = mMgr.Toasts;
            float y = Screen.height * 0.18f;
            for (int i = 0; i < toasts.Count; i++)
            {
                float age = Time.unscaledTime - toasts[i].Key;
                float alpha = Mathf.Clamp01(8f - age);
                Color prev = GUI.color;
                GUI.color = new Color(1f, 1f, 1f, alpha);
                GUI.Box(new Rect(Screen.width - 430f, y, 410f, 34f), toasts[i].Value, mToast);
                GUI.color = prev;
                y += 38f;
            }
        }

        private void DrawWindow(int id)
        {
            SteamNet net = mMgr.Net;
            GUILayout.Label("Status: " + mMgr.Status);
            GUILayout.Space(4f);

            if (!net.Initialized)
            {
                GUILayout.Label("Steam is not running or not ready yet. Co-op needs the Steam version of the game.");
                DrawFooter();
                return;
            }

            switch (mMgr.Role)
            {
                case Role.None:
                    DrawIdle();
                    break;
                case Role.Host:
                    DrawHost();
                    break;
                case Role.Client:
                    DrawClient();
                    break;
            }
            DrawOptions();
            DrawFooter();
        }

        private void DrawIdle()
        {
            GUILayout.Label("Host a session, then invite friends through Steam. Friends accept the invite (or right-click you in Steam and choose \"Join Game\").", mSmall);
            GUILayout.Space(4f);
            bool allowed = ShipSync.HostSessionAllowed(out string why);
            GUI.enabled = allowed;
            if (GUILayout.Button("Host co-op session", GUILayout.Height(32f)))
            {
                mMgr.StartHosting();
            }
            GUI.enabled = true;
            if (!allowed)
            {
                GUILayout.Label(why, mSmall);
            }
            GUILayout.Space(6f);
            GUILayout.Label("Joining: start Free Play first (any ship), then accept your friend's Steam invite. The host's ship replaces yours automatically.", mSmall);
        }

        private void DrawHost()
        {
            GUILayout.BeginHorizontal();
            GUI.enabled = mMgr.Net.LobbyId.IsValid();
            if (GUILayout.Button("Invite friends", GUILayout.Height(28f)))
            {
                mMgr.Net.OpenInviteDialog();
            }
            if (GUILayout.Button("Re-send ship", GUILayout.Height(28f)))
            {
                mMgr.Ship.HostResyncAll();
            }
            GUI.enabled = true;
            if (GUILayout.Button("Stop hosting", GUILayout.Height(28f)))
            {
                mMgr.Leave("Host stopped");
            }
            GUILayout.EndHorizontal();
            GUILayout.Space(6f);
            GUILayout.Label("Players", GUI.skin.box);
            GUILayout.Label("  " + mMgr.Net.MyName + " (you, host)");
            if (mMgr.Peers.Count == 0)
            {
                GUILayout.Label("  Nobody else yet.", mSmall);
            }
            foreach (Peer p in mMgr.Peers)
            {
                string state = CoopManager.DescribeWorld(p.World);
                if (p.OutboxBytes > 64 * 1024)
                {
                    state += $" ({p.OutboxBytes / 1024} KB queued)";
                }
                GUILayout.Label("  " + p.Name + " - " + state);
            }
            if (!GameInfo.ShipReady)
            {
                GUILayout.Label("Load into a bay with a ship and it will be shared automatically.", mSmall);
            }
            else if (!ShipSync.HostSessionAllowed(out string why))
            {
                GUILayout.Label(why, mSmall);
            }
        }

        private void DrawClient()
        {
            GUILayout.BeginHorizontal();
            if (mMgr.MyWorld == WorldState.Failed || mMgr.MyWorld == WorldState.Synced)
            {
                if (GUILayout.Button(mMgr.MyWorld == WorldState.Failed ? "Retry loading ship" : "Reload host's ship", GUILayout.Height(28f)))
                {
                    mMgr.Ship.ClientRequestReload();
                }
            }
            if (GUILayout.Button("Leave session", GUILayout.Height(28f)))
            {
                mMgr.Leave("Player left");
            }
            GUILayout.EndHorizontal();
            if (!GameInfo.IsFreePlay || !GameInfo.InBay)
            {
                GUILayout.Label("To join the host's ship, load into Free Play (any ship). Your career save is never touched.", mSmall);
            }
        }

        private void DrawOptions()
        {
            GUILayout.Space(8f);
            GUILayout.Label("Options", GUI.skin.box);
            CoopPlugin.ShowNameTags.Value = GUILayout.Toggle(CoopPlugin.ShowNameTags.Value, " Show name tags");
            CoopPlugin.ShowHud.Value = GUILayout.Toggle(CoopPlugin.ShowHud.Value, " Show status line");
            CoopPlugin.KeepWorldRunningWhenPaused.Value = GUILayout.Toggle(CoopPlugin.KeepWorldRunningWhenPaused.Value, " Keep the world running when I pause (co-op only)");
            CoopPlugin.CareerRulesForFriends.Value = GUILayout.Toggle(CoopPlugin.CareerRulesForFriends.Value, " Shared career (friends use the host's upgrades and money)");
            GUILayout.Label("    " + mMgr.Career.Status, mSmall);
            if (CareerSync.ClientDead && GUILayout.Button("Respawn (use this if the death screen doesn't let you continue)"))
            {
                CareerSync.ForceRespawn();
            }
            CoopPlugin.UseAstronautModel.Value = GUILayout.Toggle(CoopPlugin.UseAstronautModel.Value, " Show players as astronauts (off: simple figures)");
            CoopPlugin.BackupSaves.Value = GUILayout.Toggle(CoopPlugin.BackupSaves.Value, " Back up my saves automatically");
            GUILayout.BeginHorizontal();
            GUILayout.Label("    Last backup: " + Saves.SaveBackup.LastResult, mSmall);
            if (GUILayout.Button("Open backups folder", GUILayout.Width(170f)))
            {
                Saves.SaveBackup.OpenFolder();
            }
            GUILayout.EndHorizontal();
            CoopPlugin.VerboseLogging.Value = GUILayout.Toggle(CoopPlugin.VerboseLogging.Value, " Detailed logging (for bug reports)");
        }

        private void DrawFooter()
        {
            GUILayout.Space(6f);
            GUILayout.Label($"Press {CoopPlugin.MenuKey.Value} to close. Log: BepInEx/LogOutput.log", mSmall);
            GUI.DragWindow();
        }
    }
}
