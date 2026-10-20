using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using BBI.Unity.Game;
using HarmonyLib;
using Unity.Entities;
using UnityEngine;

namespace ShipbreakerCoop
{
    /// <summary>
    /// "Shared career": when the host plays a Career shift, friends (who join from Free Play) play by Career
    /// rules on the host's account.
    ///
    /// - Friends use the host's tool upgrades.
    /// - Friends see the host's money; anything they buy (fuel, oxygen, tethers...) is paid by the host.
    ///   Salvage earnings are only counted on the host (the friend's copy of the furnace etc. doesn't pay).
    /// - Friends can die (no god mode) and respawn; each death adds a clone fee to the host's shift costs.
    /// - Oxygen, thruster fuel, tethers and demo charges are limited, and tools wear, as in Career.
    ///
    /// All of this only changes the friend's in-memory Free Play profile, which the game never saves.
    /// It never touches a career profile on the friend's PC.
    /// </summary>
    internal sealed class CareerSync
    {
        private const float kStateInterval = 0.5f;
        private const float kStateKeepAlive = 5f;

        private readonly CoopManager mMgr;
        private readonly MsgWriter mW = new MsgWriter();

        // Host
        private string mLastSignature = string.Empty;
        private const float kMaxSpend = 100000f;
        private const float kMaxSpendPerMinute = 250000f;
        private const int kMaxSpendsPerMinute = 40;
        private const float kMinSecondsBetweenDeaths = 8f;

        private sealed class PeerLimits
        {
            public float WindowStart;
            public int Spends;
            public float Total;
            public float LastDeath = -100f;
        }

        private readonly Dictionary<ulong, PeerLimits> mLimits = new Dictionary<ulong, PeerLimits>();

        private PeerLimits LimitsFor(Peer peer)
        {
            if (!mLimits.TryGetValue(peer.Id.m_SteamID, out PeerLimits l))
            {
                l = new PeerLimits();
                mLimits[peer.Id.m_SteamID] = l;
            }
            return l;
        }
        private float mNextStateCheck;
        private float mLastStateSent = -100f;
        private static PropertyInfo sNumDeaths;

        // Client: latest state from the host
        private bool mHostCareer;
        private readonly List<uint> mHostUpgrades = new List<uint>();
        private readonly List<WalletEntry> mHostWallet = new List<WalletEntry>();
        private string mHostMainCurrency = string.Empty;
        private int mStateVersion;
        private int mAppliedUpgradesVersion = -1;
        private int mAppliedWalletVersion = -1;
        private float mLastStateTime = -100f;
        private readonly Dictionary<Entity, float> mOriginalDurability = new Dictionary<Entity, float>();
        private float mNextActivateTry;
        private bool mRepairTools = true;

        // Client: what we changed, so it can be put back
        private PlayerProfile mProfile;
        private HashSet<UpgradeAsset> mOriginalUpgrades;
        private bool mOriginalTutorialCompleted;
        private readonly Dictionary<AssetTypeID<CurrencyAsset>, CurrencyInstance> mOriginalCurrencies = new Dictionary<AssetTypeID<CurrencyAsset>, CurrencyInstance>();

        private struct WalletEntry
        {
            public string Guid;
            public string Name;
            public float Value;
            public float Spent;
        }

        public CareerSync(CoopManager mgr)
        {
            mMgr = mgr;
        }

        /// <summary>True while this PC (a friend) is playing by Career rules on the host's account.</summary>
        public static bool ClientActive => CareerRules.Active;

        public string HostMoneyText { get; private set; } = string.Empty;

        public string Status
        {
            get
            {
                if (CoopPlugin.CareerRulesForFriends != null && !CoopPlugin.CareerRulesForFriends.Value)
                {
                    return "off";
                }
                if (mMgr.IsHost)
                {
                    return GameSession.CurrentSessionType == GameSession.SessionType.Career
                        ? "on - friends use your upgrades and money"
                        : "only during a Career shift (you're not in one)";
                }
                if (CareerRules.Active)
                {
                    return "on - you're using the host's upgrades and money";
                }
                return mHostCareer ? "waiting to join the host's ship" : "the host isn't in a Career shift";
            }
        }

        public void Reset()
        {
            mLastSignature = string.Empty;
            mLimits.Clear();
            mRepairTools = true;
            mHostCareer = false;
            mHostUpgrades.Clear();
            mHostWallet.Clear();
            HostMoneyText = string.Empty;
            mStateVersion++;
        }

        // ================================================================== host

        public void HostTick()
        {
            if (!mMgr.IsHost || mMgr.Peers.Count == 0)
            {
                return;
            }
            float now = Time.unscaledTime;
            if (now < mNextStateCheck)
            {
                return;
            }
            mNextStateCheck = now + kStateInterval;
            byte[] packet = BuildState(out string signature);
            if (packet == null)
            {
                return;
            }
            if (signature != mLastSignature || now - mLastStateSent > kStateKeepAlive)
            {
                mLastSignature = signature;
                mLastStateSent = now;
                // Everyone connected, not just those aboard, so friends hear when the host leaves the shift.
                mMgr.BroadcastAll(packet, true);
            }
        }

        /// <summary>Host: a friend has just joined the ship; send the state right away.</summary>
        public void HostOnPeerAboard(Peer peer)
        {
            byte[] packet = BuildState(out _);
            if (packet != null)
            {
                mMgr.SendReliable(peer, packet);
            }
        }

        private byte[] BuildState(out string signature)
        {
            signature = string.Empty;
            PlayerProfile profile = PlayerProfileService.Instance?.Profile;
            if (profile == null)
            {
                return null;
            }
            bool career = CoopPlugin.CareerRulesForFriends.Value
                          && GameSession.CurrentSessionType == GameSession.SessionType.Career
                          && profile.PlayerProfileType != PlayerProfileType.FreeMode;
            var sig = new StringBuilder();
            BinaryWriter w = mW.Begin(Msg.CareerState);
            w.Write(career);
            sig.Append(career ? '1' : '0');

            var keys = new List<uint>();
            if (career && AssetSaveKeyMapService.Instance != null)
            {
                foreach (UpgradeAsset u in profile.Upgrades)
                {
                    if (u != null && AssetSaveKeyMapService.Instance.TryGetHashedAssetKeyFromAsset(u, out uint key))
                    {
                        keys.Add(key);
                    }
                }
                keys.Sort();
            }
            w.Write((ushort)keys.Count);
            foreach (uint k in keys)
            {
                w.Write(k);
                sig.Append(k).Append(',');
            }

            var wallet = new List<WalletEntry>();
            string main = string.Empty;
            if (career)
            {
                foreach (KeyValuePair<AssetTypeID<CurrencyAsset>, CurrencyInstance> kv in profile.CurrencyController.Currencies)
                {
                    CurrencyAsset asset = profile.CurrencyController.GetCurrencyAsset(kv.Key);
                    if (asset == null || string.IsNullOrEmpty(asset.AssetGUID) || kv.Value == null)
                    {
                        continue;
                    }
                    wallet.Add(new WalletEntry { Guid = asset.AssetGUID, Name = asset.Data.Name ?? asset.name, Value = kv.Value.Amount, Spent = kv.Value.SpentAmount });
                }
                try
                {
                    CurrencyAsset debt = profile.DifficultyMode?.DebtInterestAsset?.Data.Currency;
                    main = debt != null ? debt.AssetGUID : string.Empty;
                }
                catch (Exception)
                {
                    main = string.Empty;
                }
            }
            w.Write((ushort)wallet.Count);
            foreach (WalletEntry e in wallet)
            {
                w.WriteStr(e.Guid);
                w.WriteStr(e.Name ?? string.Empty);
                w.Write(e.Value);
                w.Write(e.Spent);
                sig.Append(e.Guid).Append('=').Append(Mathf.Round(e.Value)).Append(';');
            }
            w.WriteStr(main ?? string.Empty);
            signature = sig.ToString();
            return mW.ToArray();
        }

        public void HostOnSpend(Peer peer, BinaryReader r)
        {
            string guid = r.ReadStr();
            float amount = r.ReadSingle();
            string detail = r.ReadStr();
            if (GameSession.CurrentSessionType != GameSession.SessionType.Career || !CoopPlugin.CareerRulesForFriends.Value)
            {
                return;
            }
            if (peer.World != WorldState.Synced || float.IsNaN(amount) || amount <= 0f || amount > kMaxSpend)
            {
                SyncStats.Add("careerSpendRejected");
                return;
            }
            PeerLimits limits = LimitsFor(peer);
            float now = Time.unscaledTime;
            if (now - limits.WindowStart > 60f)
            {
                limits.WindowStart = now;
                limits.Spends = 0;
                limits.Total = 0f;
            }
            limits.Total += amount;
            if (++limits.Spends > kMaxSpendsPerMinute || limits.Total > kMaxSpendPerMinute)
            {
                SyncStats.Add("careerSpendRejected");
                CoopPlugin.Log.LogWarning($"Ignored a purchase from {peer.Name}: too many in one minute.");
                return;
            }
            PlayerProfile profile = PlayerProfileService.Instance?.Profile;
            CurrencyAsset asset = FindCurrency(profile, guid);
            if (asset == null || !IsSpendableCurrency(profile, asset))
            {
                SyncStats.Add("careerSpendRejected");
                CoopPlugin.Log.LogWarning($"Ignored a purchase from {peer.Name} in a currency friends can't spend.");
                return;
            }
            Main.EventSystem.Post(CurrencyChangedEvent.Subtract(asset.ID, amount));
            SyncStats.Add("careerSpendsIn");
            string what = string.IsNullOrEmpty(detail) ? string.Empty : " (" + detail + ")";
            CoopPlugin.Log.LogInfo($"{peer.Name} spent {amount:N0} {asset.Data.Name}{what} from your account.");
            mMgr.Notify($"{peer.Name} spent {amount:N0} {asset.Data.Name}{what}");
            mNextStateCheck = 0f; // tell everyone the new balance soon
        }

        public void HostOnDeath(Peer peer)
        {
            if (GameSession.CurrentSessionType != GameSession.SessionType.Career || !CoopPlugin.CareerRulesForFriends.Value || peer.World != WorldState.Synced)
            {
                return;
            }
            PeerLimits limits = LimitsFor(peer);
            if (Time.unscaledTime - limits.LastDeath < kMinSecondsBetweenDeaths)
            {
                return; // one death at a time
            }
            limits.LastDeath = Time.unscaledTime;
            try
            {
                if (sNumDeaths == null)
                {
                    sNumDeaths = AccessTools.Property(typeof(GameSession), "NumDeaths");
                }
                int n = (int)sNumDeaths.GetValue(null, null);
                sNumDeaths.SetValue(null, n + 1, null);
                SyncStats.Add("careerDeathsIn");
                CoopPlugin.Log.LogInfo($"{peer.Name} died; a clone fee is added to this shift's costs (deaths this shift: {n + 1}).");
                mMgr.Notify($"{peer.Name} died - a clone fee is added to your shift costs.");
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogWarning("Couldn't record a friend's death: " + ex.Message);
            }
        }

        /// <summary>Friends may only spend the host's money (the main currency and credits), not items like repair kits.</summary>
        private static bool IsSpendableCurrency(PlayerProfile profile, CurrencyAsset asset)
        {
            CurrencyAsset credits = profile.CurrencyController.CreditsAsset;
            if (credits != null && credits.AssetGUID == asset.AssetGUID)
            {
                return true;
            }
            try
            {
                CurrencyAsset main = profile.DifficultyMode?.DebtInterestAsset?.Data.Currency;
                return main != null && main.AssetGUID == asset.AssetGUID;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static CurrencyAsset FindCurrency(PlayerProfile profile, string guid)
        {
            if (profile == null || string.IsNullOrEmpty(guid))
            {
                return null;
            }
            foreach (KeyValuePair<AssetTypeID<CurrencyAsset>, CurrencyAsset> kv in profile.CurrencyController.CurrencyAssets)
            {
                if (kv.Value != null && kv.Value.AssetGUID == guid)
                {
                    return kv.Value;
                }
            }
            return null;
        }

        // ================================================================== client

        public void ClientOnState(BinaryReader r)
        {
            bool career = r.ReadBoolean();
            int nu = r.ReadUInt16();
            var upgrades = new List<uint>(nu);
            for (int i = 0; i < nu; i++)
            {
                upgrades.Add(r.ReadUInt32());
            }
            int nc = r.ReadUInt16();
            var wallet = new List<WalletEntry>(nc);
            for (int i = 0; i < nc; i++)
            {
                wallet.Add(new WalletEntry { Guid = r.ReadStr(), Name = r.ReadStr(), Value = r.ReadSingle(), Spent = r.ReadSingle() });
            }
            string main = r.ReadStr();

            bool upgradesChanged = !SameList(upgrades, mHostUpgrades);
            mHostCareer = career;
            mHostUpgrades.Clear();
            mHostUpgrades.AddRange(upgrades);
            mHostWallet.Clear();
            mHostWallet.AddRange(wallet);
            mHostMainCurrency = main ?? string.Empty;
            mLastStateTime = Time.unscaledTime;
            mStateVersion++;
            if (upgradesChanged)
            {
                mAppliedUpgradesVersion = -1;
            }
            HostMoneyText = BuildMoneyText();
        }

        private string BuildMoneyText()
        {
            if (!mHostCareer || mHostWallet.Count == 0)
            {
                return string.Empty;
            }
            var sb = new StringBuilder();
            foreach (WalletEntry e in mHostWallet)
            {
                bool main = e.Guid == mHostMainCurrency;
                if (!main && mHostWallet.Count > 2)
                {
                    continue;
                }
                if (sb.Length > 0)
                {
                    sb.Append("   ");
                }
                sb.Append(e.Name).Append(": ").Append(e.Value.ToString("N0"));
            }
            return sb.ToString();
        }

        private static bool SameList(List<uint> a, List<uint> b)
        {
            if (a.Count != b.Count)
            {
                return false;
            }
            for (int i = 0; i < a.Count; i++)
            {
                if (a[i] != b[i])
                {
                    return false;
                }
            }
            return true;
        }

        public void ClientTick()
        {
            bool want = WantClientRules(out PlayerProfile profile);
            if (want && !CareerRules.Active && Time.unscaledTime >= mNextActivateTry)
            {
                try
                {
                    Activate(profile);
                }
                catch (Exception ex)
                {
                    CoopPlugin.Log.LogError("Couldn't switch to Career rules: " + ex);
                    Deactivate("error while switching");
                    mNextActivateTry = Time.unscaledTime + 10f;
                }
            }
            else if (!want && CareerRules.Active)
            {
                Deactivate("left the host's Career session");
            }
            if (!CareerRules.Active)
            {
                return;
            }
            if (mAppliedUpgradesVersion < 0)
            {
                ApplyHostUpgrades();
                mAppliedUpgradesVersion = mStateVersion;
            }
            if (mAppliedWalletVersion != mStateVersion)
            {
                ApplyHostWallet();
                mAppliedWalletVersion = mStateVersion;
            }
        }

        private bool WantClientRules(out PlayerProfile profile)
        {
            profile = PlayerProfileService.Instance?.Profile;
            if (!mMgr.IsClient || !mHostCareer || CoopPlugin.CareerRulesForFriends == null || !CoopPlugin.CareerRulesForFriends.Value)
            {
                return false;
            }
            if (Time.unscaledTime - mLastStateTime > 15f)
            {
                return false; // haven't heard from the host about it for a while
            }
            if (profile == null || profile.PlayerProfileType != PlayerProfileType.FreeMode)
            {
                return false; // never on a career profile
            }
            if (GameSession.CurrentSessionType != GameSession.SessionType.FreeMode)
            {
                return false;
            }
            if (mMgr.MyWorld != WorldState.Synced && mMgr.MyWorld != WorldState.Loading && mMgr.MyWorld != WorldState.Receiving)
            {
                return false; // between ships (or not aboard): back to Free Play's safety
            }
            ModuleService ms = ModuleService.Instance;
            if (ms == null || ms.CurrentSpawnPoint == null)
            {
                return false; // not in a bay
            }
            return profile.PlayerEntity != Entity.Null;
        }

        private void Activate(PlayerProfile profile)
        {
            if (mProfile != profile)
            {
                // A fresh Free Play profile: remember its own state so it can be put back.
                mProfile = profile;
                mOriginalUpgrades = new HashSet<UpgradeAsset>(profile.Upgrades);
                mOriginalTutorialCompleted = profile.TutorialCompleted;
                mOriginalCurrencies.Clear();
                foreach (KeyValuePair<AssetTypeID<CurrencyAsset>, CurrencyInstance> kv in profile.CurrencyController.Currencies)
                {
                    mOriginalCurrencies[kv.Key] = kv.Value;
                }
                RecordDurability();
            }
            CareerRules.Active = true;
            profile.TutorialCompleted = true;
            // Friends can't visit the host's hab to repair, so tools start each new ship freshly repaired.
            if (mRepairTools)
            {
                SetDurability(null);
                mRepairTools = false;
            }
            mAppliedUpgradesVersion = -1;
            mAppliedWalletVersion = -1;
            ApplyHostUpgrades();
            mAppliedUpgradesVersion = mStateVersion;
            ApplyHostWallet();
            mAppliedWalletVersion = mStateVersion;
            SetRulesForPlayer(true);
            CoopPlugin.Log.LogInfo("Career rules on: using the host's upgrades and money; you can run out of oxygen and fuel, and die.");
            mMgr.Notify("Career rules: you're using the host's upgrades and money. Watch your oxygen!");
        }

        /// <summary>Client: the host finished (or abandoned) their ship; the next one starts with repaired tools.</summary>
        public void OnHostShipCleared()
        {
            mRepairTools = true;
        }

        public void Deactivate(string why)
        {
            if (!CareerRules.Active)
            {
                return;
            }
            CareerRules.Active = false;
            PlayerProfile profile = PlayerProfileService.Instance?.Profile;
            if (profile != null && profile == mProfile && profile.PlayerProfileType == PlayerProfileType.FreeMode)
            {
                try
                {
                    profile.RemoveUpgrades();
                    profile.Upgrades.Clear();
                    if (mOriginalUpgrades != null)
                    {
                        foreach (UpgradeAsset u in mOriginalUpgrades)
                        {
                            profile.Upgrades.Add(u);
                        }
                    }
                    if (profile.PlayerEntity != Entity.Null)
                    {
                        profile.ApplyUpgrades();
                    }
                    profile.TutorialCompleted = mOriginalTutorialCompleted;
                    Dictionary<AssetTypeID<CurrencyAsset>, CurrencyInstance> live = profile.CurrencyController.Currencies;
                    foreach (KeyValuePair<AssetTypeID<CurrencyAsset>, CurrencyInstance> kv in mOriginalCurrencies)
                    {
                        live[kv.Key] = kv.Value;
                    }
                    RefreshCurrencyHud(profile);
                    SetRulesForPlayer(false);
                    SetDurability(mOriginalDurability);
                }
                catch (Exception ex)
                {
                    CoopPlugin.Log.LogWarning("Couldn't fully switch back to Free Play rules: " + ex.Message);
                }
            }
            mProfile = null;
            mOriginalUpgrades = null;
            mOriginalCurrencies.Clear();
            mOriginalDurability.Clear();
            CoopPlugin.Log.LogInfo("Career rules off (" + why + ").");
        }

        private void ApplyHostUpgrades()
        {
            PlayerProfile profile = mProfile;
            if (profile == null || AssetSaveKeyMapService.Instance == null)
            {
                return;
            }
            var wanted = new HashSet<UpgradeAsset>();
            int missing = 0;
            foreach (uint key in mHostUpgrades)
            {
                if (AssetSaveKeyMapService.Instance.TryGetAssetFromHashedAssetKey(key, out ScriptableObject so) && so is UpgradeAsset u)
                {
                    wanted.Add(u);
                }
                else
                {
                    missing++;
                }
            }
            profile.RemoveUpgrades();
            profile.Upgrades.Clear();
            foreach (UpgradeAsset u in wanted)
            {
                profile.Upgrades.Add(u);
            }
            if (profile.PlayerEntity != Entity.Null)
            {
                profile.ApplyUpgrades();
            }
            ResetConsumables();
            CoopPlugin.Log.LogInfo($"Using the host's {wanted.Count} upgrade(s)" + (missing > 0 ? $" ({missing} not found in this game version)." : "."));
        }

        private void ApplyHostWallet()
        {
            PlayerProfile profile = mProfile;
            if (profile == null)
            {
                return;
            }
            Dictionary<AssetTypeID<CurrencyAsset>, CurrencyInstance> live = profile.CurrencyController.Currencies;
            foreach (WalletEntry e in mHostWallet)
            {
                CurrencyAsset asset = FindCurrency(profile, e.Guid);
                if (asset == null)
                {
                    continue;
                }
                live[asset.ID] = new CurrencyInstance(asset, e.Value, e.Spent);
            }
            RefreshCurrencyHud(profile);
        }

        private static void RefreshCurrencyHud(PlayerProfile profile)
        {
            try
            {
                foreach (KeyValuePair<AssetTypeID<CurrencyAsset>, CurrencyAsset> kv in profile.CurrencyController.CurrencyAssets)
                {
                    if (kv.Value != null)
                    {
                        // CurrencyUIController's only other trigger; refreshes the display without a +/- popup.
                        Main.EventSystem.Post(new CurrencyActionFailedEvent(kv.Value));
                    }
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Verbose("Currency display refresh failed: " + ex.Message);
            }
        }

        private void RecordDurability()
        {
            mOriginalDurability.Clear();
            if (!GameInfo.HasWorld)
            {
                return;
            }
            EntityManager em = GameInfo.EM;
            using (EntityQuery q = em.CreateEntityQuery(ComponentType.ReadOnly<DurabilityComponent>()))
            using (Unity.Collections.NativeArray<Entity> ents = q.ToEntityArray(Unity.Collections.Allocator.Temp))
            {
                foreach (Entity e in ents)
                {
                    mOriginalDurability[e] = em.GetComponentData<DurabilityComponent>(e).CurrentDurability;
                }
            }
        }

        /// <summary>Sets every tool's durability: to the recorded values, or to full when values is null.</summary>
        private static void SetDurability(Dictionary<Entity, float> values)
        {
            try
            {
                if (!GameInfo.HasWorld)
                {
                    return;
                }
                EntityManager em = GameInfo.EM;
                using (EntityQuery q = em.CreateEntityQuery(ComponentType.ReadWrite<DurabilityComponent>()))
                using (Unity.Collections.NativeArray<Entity> ents = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                {
                    foreach (Entity e in ents)
                    {
                        DurabilityComponent d = em.GetComponentData<DurabilityComponent>(e);
                        float target = d.MaxDurability;
                        if (values != null && !values.TryGetValue(e, out target))
                        {
                            continue;
                        }
                        d.PreviousDurability = d.CurrentDurability;
                        d.CurrentDurability = target;
                        em.SetComponentData(e, d);
                        Main.EventSystem.Post(DurabilityModifiedEvent.GetEvent(d)); // updates the wear effects and HUD
                    }
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Verbose("Tool durability update failed: " + ex.Message);
            }
        }

        /// <summary>Switches god mode, tool wear and the consumable counters to match the current rules.</summary>
        private void SetRulesForPlayer(bool career)
        {
            PlayerProfile profile = PlayerProfileService.Instance?.Profile;
            if (profile != null && profile.PlayerEntity != Entity.Null && GameInfo.HasWorld)
            {
                Player.SetGodMode(profile.PlayerEntity, GameInfo.EM, !career);
            }
            try
            {
                if (GameInfo.HasWorld)
                {
                    DurabilitySystem ds = World.DefaultGameObjectInjectionWorld.GetExistingSystem<DurabilitySystem>();
                    if (ds != null)
                    {
                        ds.Enabled = career;
                    }
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Verbose("Durability toggle failed: " + ex.Message);
            }
            ResetConsumables();
        }

        private static readonly string[] kConsumableTypes = { "BBI.Unity.Game.ThrustController", "TetherController", "BBI.Unity.Game.DemoChargeController" };

        /// <summary>Makes the fuel, tether and demo charge controllers set themselves up again under the current rules.</summary>
        private static void ResetConsumables()
        {
            foreach (string typeName in kConsumableTypes)
            {
                try
                {
                    Type t = AccessTools.TypeByName(typeName);
                    FieldInfo f = t != null ? AccessTools.Field(t, "mIsInitialized") : null;
                    if (f == null)
                    {
                        continue;
                    }
                    foreach (UnityEngine.Object o in UnityEngine.Object.FindObjectsOfType(t, true))
                    {
                        f.SetValue(o, false);
                    }
                }
                catch (Exception ex)
                {
                    CoopPlugin.Verbose($"Couldn't reset {typeName}: {ex.Message}");
                }
            }
        }

        /// <summary>Client prefix on PlayerProfileService.OnCurrencyChanged. Returns false to skip the game's handler.</summary>
        public bool ClientOnCurrencyChanged(CurrencyChangedEvent ev)
        {
            if (!CareerRules.Active || ev == null || !OnOurProfile())
            {
                return true;
            }
            if (ev.Operation == CurrencyChangedEvent.CurrencyOperation.Add)
            {
                // Earnings are counted on the host (its furnace, barge and processor pay out); ours would double them.
                SyncStats.Add("careerEarningsSkipped");
                return false;
            }
            PlayerProfile profile = PlayerProfileService.Instance?.Profile;
            CurrencyAsset asset = profile?.CurrencyController.GetCurrencyAsset(ev.CurrencyID);
            if (asset == null || string.IsNullOrEmpty(asset.AssetGUID) || ev.Amount <= 0f)
            {
                return true;
            }
            BinaryWriter w = mW.Begin(Msg.CareerSpend);
            w.WriteStr(asset.AssetGUID);
            w.Write(ev.Amount);
            string detail = ev.DetailSpecific ?? string.Empty;
            w.WriteStr(detail.Length > 40 ? detail.Substring(0, 40) : detail);
            mMgr.SendToHost(mW.ToArray(), true);
            SyncStats.Add("careerSpendsOut");
            return true; // also take it off our copy of the balance until the host's new balance arrives
        }

        /// <summary>Client postfix on GameSession.OnPlayerDeath.</summary>
        public void ClientOnDeath()
        {
            if (!CareerRules.Active || !OnOurProfile())
            {
                return;
            }
            BinaryWriter w = mW.Begin(Msg.CareerDeath);
            mMgr.SendToHost(mW.ToArray(), true);
            SyncStats.Add("careerDeathsOut");
        }

        /// <summary>The active profile is still the Free Play profile we switched over (never a career profile).</summary>
        private bool OnOurProfile()
        {
            PlayerProfile profile = PlayerProfileService.Instance?.Profile;
            return profile != null && profile == mProfile && profile.PlayerProfileType == PlayerProfileType.FreeMode;
        }

        /// <summary>True when a friend under Career rules is on the death screen.</summary>
        public static bool ClientDead => CareerRules.Active && GameSession.CurrentGameState == GameSession.GameState.GameOver;

        /// <summary>
        /// Fallback for the F7 window: does what the death screen's "continue" does (respawn and resume), in case
        /// Free Play's menus don't offer it.
        /// </summary>
        public static void ForceRespawn()
        {
            if (!ClientDead)
            {
                return;
            }
            CoopPlugin.Log.LogInfo("Respawning from the co-op window.");
            Type t = AccessTools.TypeByName("GameOverMessageController");
            UnityEngine.Object controller = t != null ? UnityEngine.Object.FindObjectOfType(t, true) : null;
            MethodInfo respawn = t != null ? AccessTools.Method(t, "RespawnPlayer") : null;
            if (controller != null && respawn != null)
            {
                respawn.Invoke(controller, null); // also closes the death screen properly
                return;
            }
            Main.EventSystem.Post(RespawnEvent.GetEvent());
            Main.EventSystem.Post(GameStateChangedEvent.GetEvent(GameSession.GameState.Gameplay));
        }

        /// <summary>Client postfix on Player.OnRespawned: respawning turns god mode back on in Free Play.</summary>
        public static void AfterRespawn()
        {
            if (!CareerRules.Active)
            {
                return;
            }
            PlayerProfile profile = PlayerProfileService.Instance?.Profile;
            if (profile != null && profile.PlayerEntity != Entity.Null && GameInfo.HasWorld)
            {
                Player.SetGodMode(profile.PlayerEntity, GameInfo.EM, false);
            }
        }

        // ================================================================== patches

        private static readonly string[] kRuleTypes =
        {
            "BBI.Unity.Game.ThrustController",
            "TetherController",
            "BBI.Unity.Game.DemoChargeController",
            "BBI.Unity.Game.DemoChargeCapacityUIController",
            "BBI.Unity.Game.DurabilitySystem",
            "BBI.Unity.Game.ForceVolume",
            "BBI.Unity.Game.Player",
        };

        private static FieldInfo sLevelSessionType;
        private static MethodInfo sCurrentSessionTypeGetter;
        private static MethodInfo sMap;
        private static MethodInfo sCareerFlag;
        private static MethodInfo sNotFreeFlag;
        private static readonly Dictionary<MethodInfo, MethodInfo> sGetterFilters = new Dictionary<MethodInfo, MethodInfo>();

        /// <summary>
        /// In the game classes that apply Free Play's special rules (infinite fuel, tethers and demo charges, god
        /// mode, no tool wear), makes every read of the session type go through CareerRules.Map, which reports
        /// Career instead of Free Play while a friend is playing by the host's Career rules.
        /// </summary>
        public static int ApplyPatches(Harmony h)
        {
            Type levelData = AccessTools.Inner(typeof(LevelAsset), "LevelData");
            sLevelSessionType = levelData != null ? AccessTools.Field(levelData, "SessionType") : null;
            sCurrentSessionTypeGetter = AccessTools.PropertyGetter(typeof(GameSession), "CurrentSessionType");
            sMap = AccessTools.Method(typeof(CareerRules), nameof(CareerRules.Map));
            sCareerFlag = AccessTools.Method(typeof(CareerRules), nameof(CareerRules.CareerFlag));
            sNotFreeFlag = AccessTools.Method(typeof(CareerRules), nameof(CareerRules.NotFreeFlag));
            if (sLevelSessionType == null || sCurrentSessionTypeGetter == null)
            {
                CoopPlugin.Log.LogWarning("Career rules for friends: game layout not recognised; feature disabled.");
                return 0;
            }
            var transpiler = new HarmonyMethod(typeof(CareerSync), nameof(SessionTypeTranspiler));
            int patched = 0;
            foreach (string typeName in kRuleTypes)
            {
                Type t = AccessTools.TypeByName(typeName);
                if (t == null)
                {
                    CoopPlugin.Log.LogWarning("Career rules for friends: " + typeName + " not found.");
                    continue;
                }
                // Small private getters may be inlined by the JIT into their callers, so filter the callers too.
                foreach (string getter in new[] { "IsCareerMode", "IsFreeMode", "UnlimitedDemoCharges" })
                {
                    MethodInfo g = AccessTools.PropertyGetter(t, getter);
                    if (g != null && g.DeclaringType == t)
                    {
                        sGetterFilters[g] = getter == "IsCareerMode" ? sCareerFlag : sNotFreeFlag;
                    }
                }
            }
            foreach (string typeName in kRuleTypes)
            {
                Type t = AccessTools.TypeByName(typeName);
                if (t == null)
                {
                    continue;
                }
                foreach (MethodInfo m in AccessTools.GetDeclaredMethods(t))
                {
                    if (m.IsAbstract || m.ContainsGenericParameters || !UsesSessionType(m))
                    {
                        continue;
                    }
                    try
                    {
                        h.Patch(m, transpiler: transpiler);
                        patched++;
                    }
                    catch (Exception ex)
                    {
                        CoopPlugin.Log.LogWarning($"Career rules: couldn't patch {t.Name}.{m.Name}: {ex.Message}");
                    }
                }
            }
            return patched;
        }

        private static bool UsesSessionType(MethodInfo m)
        {
            try
            {
                foreach (CodeInstruction ci in PatchProcessor.GetOriginalInstructions(m))
                {
                    if (IsSessionTypeRead(ci) || GetterFilterFor(ci) != null)
                    {
                        return true;
                    }
                }
            }
            catch (Exception)
            {
                // No IL body (extern etc.).
            }
            return false;
        }

        private static bool IsSessionTypeRead(CodeInstruction ci)
        {
            if (ci.opcode == OpCodes.Ldfld && ci.operand is FieldInfo f && f == sLevelSessionType)
            {
                return true;
            }
            return (ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) && ci.operand is MethodInfo mi && mi == sCurrentSessionTypeGetter;
        }

        private static MethodInfo GetterFilterFor(CodeInstruction ci)
        {
            if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) && ci.operand is MethodInfo mi && sGetterFilters.TryGetValue(mi, out MethodInfo filter))
            {
                return filter;
            }
            return null;
        }

        private static IEnumerable<CodeInstruction> SessionTypeTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (CodeInstruction ci in instructions)
            {
                yield return ci;
                if (IsSessionTypeRead(ci))
                {
                    yield return new CodeInstruction(OpCodes.Call, sMap);
                    continue;
                }
                MethodInfo filter = GetterFilterFor(ci);
                if (filter != null)
                {
                    yield return new CodeInstruction(OpCodes.Call, filter);
                }
            }
        }
    }

    /// <summary>The switch the patched game code consults.</summary>
    public static class CareerRules
    {
        public static bool Active;

        public static GameSession.SessionType Map(GameSession.SessionType t)
        {
            return Active && t == GameSession.SessionType.FreeMode ? GameSession.SessionType.Career : t;
        }

        /// <summary>Filter for IsCareerMode results.</summary>
        public static bool CareerFlag(bool value)
        {
            return value || Active;
        }

        /// <summary>Filter for IsFreeMode / UnlimitedDemoCharges results.</summary>
        public static bool NotFreeFlag(bool value)
        {
            return value && !Active;
        }
    }
}
