using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace ShipbreakerCoop
{
    [BepInPlugin(Guid, Name, Version)]
    public class CoopPlugin : BaseUnityPlugin
    {
        public const string Guid = "com.shipbreakercoop.mod";
        public const string Name = "Shipbreaker Co-op";
        public const string Version = "0.5.4";

        /// <summary>Bumped whenever the wire format changes. Host and clients must match.</summary>
        public const int ProtocolVersion = 6;

        internal static CoopPlugin Instance;
        internal static ManualLogSource Log;

        internal static ConfigEntry<KeyCode> MenuKey;
        internal static ConfigEntry<bool> ShowNameTags;
        internal static ConfigEntry<bool> ShowHud;
        internal static ConfigEntry<bool> KeepWorldRunningWhenPaused;
        internal static ConfigEntry<int> MaxPlayers;
        internal static ConfigEntry<bool> VerboseLogging;
        internal static ConfigEntry<float> PoseSendRate;
        internal static ConfigEntry<bool> UseAstronautModel;
        internal static ConfigEntry<bool> CareerRulesForFriends;
        internal static ConfigEntry<bool> BackupSaves;
        internal static ConfigEntry<int> BackupsToKeep;

        private Harmony mHarmony;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            MenuKey = Config.Bind("General", "MenuKey", KeyCode.F7, "Key that opens the co-op window.");
            ShowNameTags = Config.Bind("General", "ShowNameTags", true, "Draw player names above other players.");
            ShowHud = Config.Bind("General", "ShowHud", true, "Show a small co-op status line in the corner while connected.");
            KeepWorldRunningWhenPaused = Config.Bind("General", "KeepWorldRunningWhenPaused", true,
                "While in a co-op session, opening the pause menu does not freeze the world (other players keep playing).");
            MaxPlayers = Config.Bind("Network", "MaxPlayers", 4, new ConfigDescription("Maximum players in a lobby, including the host.", new AcceptableValueRange<int>(2, 8)));
            PoseSendRate = Config.Bind("Network", "PhysicsSendRate", 15f, new ConfigDescription("How many times per second the host sends moving-object updates.", new AcceptableValueRange<float>(5f, 30f)));
            CareerRulesForFriends = Config.Bind("Co-op", "SharedCareer", true,
                "When the host is in a Career shift, friends play by Career rules on the host's account: they use the host's " +
                "upgrades, the host pays for what they buy and for their clone fees, and oxygen, fuel, tethers, demo charges and " +
                "tool wear work as in Career. The host's setting decides whether it's offered; a friend can turn it off for themselves.");
            UseAstronautModel = Config.Bind("Players", "UseAstronautModel", true,
                "Show other players as an astronaut. Turn off to use the simple figure instead.");
            BackupSaves = Config.Bind("Saves", "BackupSaves", true,
                "Back up your saves (career, free play, ships) when the game starts and before every co-op session. " +
                "Backups are skipped when nothing changed. The first backup ever made is never deleted automatically.");
            BackupsToKeep = Config.Bind("Saves", "BackupsToKeep", 10, new ConfigDescription(
                "How many recent backups to keep (the very first backup is always kept as well).", new AcceptableValueRange<int>(3, 100)));
            VerboseLogging = Config.Bind("Debug", "VerboseLogging", false, "Write detailed per-event network logs.");

            // Before anything else, and before the game opens any save.
            Saves.SaveBackup.AtGameStart();

            mHarmony = new Harmony(Guid);
            Patches.ApplyAll(mHarmony);

            var go = new GameObject("ShipbreakerCoop");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<CoopManager>();

            Log.LogInfo($"{Name} {Version} loaded (protocol {ProtocolVersion}). Press {MenuKey.Value}, or click both sticks on a gamepad, in game to open the co-op window.");
        }

        internal static void Verbose(string msg)
        {
            if (VerboseLogging != null && VerboseLogging.Value)
            {
                Log.LogInfo("[v] " + msg);
            }
        }
    }
}
