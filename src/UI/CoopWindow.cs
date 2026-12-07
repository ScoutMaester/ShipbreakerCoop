using System;
using System.Collections.Generic;
using BBI.Unity.Game;
using BepInEx.Configuration;
using UnityEngine;

namespace ShipbreakerCoop
{
    /// <summary>The co-op window, status line and notifications (IMGUI so it needs no game assets).</summary>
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
        private readonly List<KeyValuePair<string, Action>> mPadControls = new List<KeyValuePair<string, Action>>();
        private string mPadFocus;
        private int mPadHeld;
        private const int kPadChord = 1, kPadA = 2, kPadB = 4, kPadUp = 8, kPadDown = 16;
        private static readonly Color kPadFocusColor = new Color(1f, 0.75f, 0.3f);

        public CoopWindow(CoopManager mgr)
        {
            mMgr = mgr;
        }

        public bool Visible => mVisible;

        public void Update()
        {
            int pressed = ReadPad();
            if (Input.GetKeyDown(CoopPlugin.MenuKey.Value) || (pressed & kPadChord) != 0)
            {
                SetVisible(!mVisible);
            }
            else if (mVisible && PadNavigates)
            {
                UpdatePad(pressed);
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

        /// <summary>The pad controls that went down since the last frame, on any attached pad. Edges are taken per frame here rather than
        /// from InControl's WasPressed, which holds for an input tick and so can repeat across frames. Every pad is read, not
        /// InputManager.ActiveDevice, because that switches to a pad only on the frame of its first input, which would swallow a first chord.</summary>
        private int ReadPad()
        {
            if (!InControl.InputManager.IsSetup)
            {
                return 0;
            }
            int held = 0;
            var pads = InControl.InputManager.ActiveDevices;
            for (int i = 0; i < pads.Count; i++)
            {
                InControl.InputDevice pad = pads[i];
                held |= (pad.LeftStickButton.IsPressed && pad.RightStickButton.IsPressed ? kPadChord : 0)
                    | (pad.Action1.IsPressed ? kPadA : 0)
                    | (pad.Action2.IsPressed ? kPadB : 0)
                    | (pad.DPadUp.IsPressed ? kPadUp : 0)
                    | (pad.DPadDown.IsPressed ? kPadDown : 0);
            }
            int pressed = held & ~mPadHeld;
            mPadHeld = held;
            return pressed;
        }

        /// <summary>Only in a bay: at the title screen the game's own menu takes the same A, B and d-pad presses.</summary>
        private static bool PadNavigates => GameSession.CurrentGameState == GameSession.GameState.Gameplay;

        /// <summary>Runs the focused control's action here, outside OnGUI, so the layout never changes between its Layout and Repaint passes.
        /// Focus is a label, not a position, because an action or the session can swap the layout under it; a focused control that
        /// left the window leaves nothing focused rather than moving the highlight onto a control the player did not choose.</summary>
        private void UpdatePad(int pressed)
        {
            int at = mPadControls.FindIndex(c => c.Key == mPadFocus);
            if (at < 0)
            {
                mPadFocus = null;
            }
            if ((pressed & kPadB) != 0)
            {
                SetVisible(false);
            }
            else if ((pressed & kPadDown) != 0)
            {
                MovePadFocus(true, at);
            }
            else if ((pressed & kPadUp) != 0)
            {
                MovePadFocus(false, at);
            }
            else if ((pressed & kPadA) != 0 && at >= 0)
            {
                mPadControls[at].Value?.Invoke();
            }
        }

        private void MovePadFocus(bool down, int from)
        {
            int count = mPadControls.Count;
            int step = down ? 1 : count - 1;
            int at = from < 0 ? (down ? count - 1 : 0) : from;
            for (int i = 0; i < count; i++)
            {
                at = (at + step) % count;
                if (mPadControls[at].Value != null)
                {
                    mPadFocus = mPadControls[at].Key;
                    return;
                }
            }
        }

        private bool PadFocus(string label, Action act)
        {
            if (Event.current.type == EventType.Repaint)
            {
                mPadControls.Add(new KeyValuePair<string, Action>(label, GUI.enabled ? act : null));
            }
            return label == mPadFocus;
        }

        private void Button(string label, Action act, params GUILayoutOption[] options)
        {
            Color prev = GUI.color;
            if (PadFocus(label, act))
            {
                GUI.color = kPadFocusColor;
            }
            bool clicked = GUILayout.Button(label, options);
            GUI.color = prev;
            if (clicked)
            {
                act();
            }
        }

        private void Toggle(ConfigEntry<bool> entry, string label)
        {
            Color prev = GUI.color;
            if (PadFocus(label, () => entry.Value = !entry.Value))
            {
                GUI.color = kPadFocusColor;
            }
            entry.Value = GUILayout.Toggle(entry.Value, label);
            GUI.color = prev;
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
                mPadFocus = null;
                mPadControls.Clear();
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
            string text = "CO-OP  " + mMgr.Status + "   [" + CoopPlugin.MenuKey.Value + " / L3+R3]";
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
            if (Event.current.type == EventType.Repaint)
            {
                mPadControls.Clear();
            }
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
            Button("Host co-op session", mMgr.StartHosting, GUILayout.Height(32f));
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
            Button("Invite friends", mMgr.Net.OpenInviteDialog, GUILayout.Height(28f));
            Button("Re-send ship", mMgr.Ship.HostResyncAll, GUILayout.Height(28f));
            GUI.enabled = true;
            Button("Stop hosting", () => mMgr.Leave("Host stopped"), GUILayout.Height(28f));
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
                Button(mMgr.MyWorld == WorldState.Failed ? "Retry loading ship" : "Reload host's ship", mMgr.Ship.ClientRequestReload, GUILayout.Height(28f));
            }
            Button("Leave session", () => mMgr.Leave("Player left"), GUILayout.Height(28f));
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
            Toggle(CoopPlugin.ShowNameTags, " Show name tags");
            Toggle(CoopPlugin.ShowHud, " Show status line");
            Toggle(CoopPlugin.KeepWorldRunningWhenPaused, " Keep the world running when I pause (co-op only)");
            Toggle(CoopPlugin.CareerRulesForFriends, " Shared career (friends use the host's upgrades and money)");
            GUILayout.Label("    " + mMgr.Career.Status, mSmall);
            if (CareerSync.ClientDead)
            {
                Button("Respawn (use this if the death screen doesn't let you continue)", CareerSync.ForceRespawn);
            }
            Toggle(CoopPlugin.UseAstronautModel, " Show players as astronauts (off: simple figures)");
            Toggle(CoopPlugin.BackupSaves, " Back up my saves automatically");
            GUILayout.BeginHorizontal();
            GUILayout.Label("    Last backup: " + Saves.SaveBackup.LastResult, mSmall);
            Button("Open backups folder", Saves.SaveBackup.OpenFolder, GUILayout.Width(170f));
            GUILayout.EndHorizontal();
            Toggle(CoopPlugin.VerboseLogging, " Detailed logging (for bug reports)");
        }

        private void DrawFooter()
        {
            GUILayout.Space(6f);
            string keys = PadNavigates ? "D-pad: choose   A: select   B, L3+R3" : "L3+R3";
            GUILayout.Label($"{keys} or {CoopPlugin.MenuKey.Value}: close   Log: BepInEx/LogOutput.log", mSmall);
            GUI.DragWindow();
        }
    }
}
