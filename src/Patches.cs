using System;
using System.Reflection;
using BBI.Unity.Game;
using HarmonyLib;
using Unity.Entities;
using UnityEngine;

namespace ShipbreakerCoop
{
    /// <summary>
    /// Every Harmony hook in one place. Each is applied separately so that if a game update renames
    /// one method, only that feature stops working instead of the whole mod.
    /// </summary>
    internal static class Patches
    {
        public static void ApplyAll(Harmony h)
        {
            int ok = 0;
            int failed = 0;
            void Count(bool r)
            {
                if (r) ok++; else failed++;
            }

            // Splits: clients defer to the host.
            Count(Patch(h, typeof(HierarchyProcessor), "OnRequestHierarchySplit", prefix: nameof(SplitRequestPrefix)));
            Count(Patch(h, typeof(HierarchyProcessor), "HandleQueuedSplits", prefix: nameof(HandleQueuedSplitsPrefix), finalizer: nameof(HandleQueuedSplitsFinalizer)));

            // Joint breaks: clients forward theirs to the host; the host broadcasts all of them.
            Count(Patch(h, typeof(HierarchyProcessor), "OnRemoveHierarchyJoints", prefix: nameof(JointsRemovedPrefix), postfix: nameof(JointsRemovedPostfix)));

            Count(Patch(h, typeof(BreakableJointComponent), "ApplyForce", prefix: nameof(BreakSourcePrefix), finalizer: nameof(BreakSourceFinalizer)));
            Count(Patch(h, typeof(BreakableJointComponent), "BreakAllJoints", prefix: nameof(BreakSourcePrefix), finalizer: nameof(BreakSourceFinalizer)));

            // Stop the game paying out a "failed to load" reward when the mod's own ship load fails.
            Count(Patch(h, typeof(ShipFailedToLoadPromptController), "QueueShipFailedToLoadFlow", prefix: nameof(FailedLoadFlowPrefix)));
            Count(Patch(h, typeof(HierarchyProcessor), "TryProcessQueuedSplit", postfix: nameof(TryProcessQueuedSplitPostfix)));

            // Mark the local player's own tool actions so they can be forwarded to the host.
            Count(Patch(h, typeof(CuttingController), "CutStructurePart", prefix: nameof(LocalActionPrefix), finalizer: nameof(LocalActionFinalizer)));
            Count(Patch(h, typeof(DemoChargeCuttingSystem), "OnUpdate", prefix: nameof(LocalActionPrefix), finalizer: nameof(LocalActionFinalizer)));

            // Explosions starting on the host.
            Count(Patch(h, typeof(ElementalUtils), "MarkGroupAsExploding", postfix: nameof(ExplodingPostfix)));

            // Stinger use on clients.
            Count(Patch(h, typeof(ScalpelController), "HandleCuttingState", postfix: nameof(StingerPostfix)));

            // Grapple pushes on clients: briefly own the pushed body.
            Count(Patch(h, typeof(GrapplingHook), "OnThrowPressed", prefix: nameof(ThrowPrefix), postfix: nameof(ThrowPostfix)));
            Count(Patch(h, typeof(GrapplingHook), "OnRangedThrowPressed", postfix: nameof(RangedThrowPostfix)));

            // Shared career: friends' spending and deaths go to the host; Free Play's special rules switch off.
            Count(Patch(h, typeof(PlayerProfileService), "OnCurrencyChanged", prefix: nameof(CurrencyChangedPrefix)));
            Count(Patch(h, typeof(GameSession), "OnPlayerDeath", postfix: nameof(PlayerDeathPostfix)));
            Count(Patch(h, typeof(Player), "OnRespawned", postfix: nameof(RespawnedPostfix)));
            int ruleMethods = CareerSync.ApplyPatches(h);
            CoopPlugin.Log.LogInfo($"Career rules for friends: {ruleMethods} game methods prepared.");

            // Switches and door panels: another player's use is re-run here without touching this player's own
            // interaction prompt or grapple state.
            Count(Patch(h, typeof(InteractionUIController), "OnInteractionEvent", prefix: nameof(SkipWhileReplayingPrefix)));
            Count(Patch(h, typeof(GrapplingHook), "OnInteractionEvent", prefix: nameof(SkipWhileReplayingPrefix)));
            int remoteHooks = RemoteActions.ApplyPatches(h);
            ok += remoteHooks;
            CoopPlugin.Log.LogInfo($"Shared buttons: {(RemoteActions.Ready ? "player effects stay with the presser" : "LIMITED (doors and airlocks only)")}, breaker boxes {(RemoteActions.BreakersReady ? "shared" : "not shared")}.");

            // Don't freeze the shared world when someone opens the pause menu.
            Count(Patch(h, typeof(GameSession), "UpdateCurrentGameState", postfix: nameof(GameStatePostfix)));

            CoopPlugin.Log.LogInfo($"Applied {ok} game hooks" + (failed > 0 ? $", {failed} FAILED (see warnings above)" : "."));
        }

        private static bool Patch(Harmony h, Type type, string method, string prefix = null, string postfix = null, string finalizer = null)
        {
            try
            {
                MethodInfo target = AccessTools.Method(type, method);
                if (target == null)
                {
                    CoopPlugin.Log.LogWarning($"Hook target {type.Name}.{method} not found; that feature is disabled.");
                    return false;
                }
                h.Patch(target,
                    prefix: prefix != null ? new HarmonyMethod(typeof(Patches), prefix) : null,
                    postfix: postfix != null ? new HarmonyMethod(typeof(Patches), postfix) : null,
                    finalizer: finalizer != null ? new HarmonyMethod(typeof(Patches), finalizer) : null);
                return true;
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogWarning($"Could not hook {type.Name}.{method}: {ex.Message}");
                return false;
            }
        }

        // ---------------------------------------------------------------- splits

        private static bool SplitRequestPrefix(RequestHierarchySplitEvent ev)
        {
            try
            {
                CoopManager mgr = CoopManager.Instance;
                if (mgr == null || !CoopManager.ClientSynced)
                {
                    return true;
                }
                return mgr.Events.ClientOnLocalSplitRequest(ev);
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("SplitRequestPrefix: " + ex);
                return true;
            }
        }

        private static void HandleQueuedSplitsPrefix(HierarchyProcessor __instance)
        {
            try
            {
                if (CoopManager.ClientSynced)
                {
                    CoopManager.Instance.Events.ClientPump(__instance);
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("HandleQueuedSplitsPrefix: " + ex);
            }
        }

        private static Exception HandleQueuedSplitsFinalizer(Exception __exception)
        {
            try
            {
                if (CoopManager.ClientSynced)
                {
                    CoopManager.Instance.Events.ClientAfterHandleQueuedSplits();
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("HandleQueuedSplitsFinalizer: " + ex);
            }
            return __exception;
        }

        private static void BreakSourcePrefix(BreakableJointComponent.ForceAppliedBy forceSource)
        {
            EventSync.BreakSource = (int)forceSource;
        }

        private static Exception BreakSourceFinalizer(Exception __exception)
        {
            EventSync.BreakSource = -1;
            return __exception;
        }

        private static bool JointsRemovedPrefix(RemoveHierarchyJointsEvent ev)
        {
            try
            {
                if (CoopManager.ClientSynced)
                {
                    return CoopManager.Instance.Events.ClientOnLocalJointsRemoved(ev);
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("JointsRemovedPrefix: " + ex);
            }
            return true;
        }

        private static void JointsRemovedPostfix(RemoveHierarchyJointsEvent ev)
        {
            try
            {
                if (CoopManager.HostWithWorldPeers)
                {
                    CoopManager.Instance.Events.HostOnJointsRemoved(ev);
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("JointsRemovedPostfix: " + ex);
            }
        }

        private static bool FailedLoadFlowPrefix()
        {
            if (ShipSync.ModLoadInFlight)
            {
                CoopPlugin.Log.LogWarning("Suppressed the game's 'ship failed to load' flow for a co-op ship.");
                return false;
            }
            return true;
        }

        private static void TryProcessQueuedSplitPostfix(HierarchyProcessor __instance)
        {
            try
            {
                if (CoopManager.ClientSynced)
                {
                    CoopManager.Instance.Events.ClientAfterProcessSplit(__instance);
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("TryProcessQueuedSplitPostfix: " + ex);
            }
        }

        // ---------------------------------------------------------------- local actions

        private static void LocalActionPrefix()
        {
            EventSync.LocalActionDepth++;
        }

        private static Exception LocalActionFinalizer(Exception __exception)
        {
            if (EventSync.LocalActionDepth > 0)
            {
                EventSync.LocalActionDepth--;
            }
            return __exception;
        }

        // ---------------------------------------------------------------- elemental

        private static void ExplodingPostfix(Entity partEntity)
        {
            try
            {
                if (CoopManager.HostWithWorldPeers)
                {
                    CoopManager.Instance.Events.HostOnExploding(partEntity);
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("ExplodingPostfix: " + ex);
            }
        }

        private static void StingerPostfix(ScalpelController __instance)
        {
            try
            {
                if (CoopManager.ClientSynced)
                {
                    CoopManager.Instance.Events.ClientOnStinger(__instance);
                }
                else if (CoopManager.HostWithWorldPeers)
                {
                    CoopManager.Instance.Events.HostOnOwnStinger(__instance);
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("StingerPostfix: " + ex);
            }
        }

        // ---------------------------------------------------------------- grapple pushes

        private static void ThrowPrefix(GrapplingHook __instance, out Rigidbody __state)
        {
            __state = __instance != null ? __instance.GrappledRigidbody : null;
        }

        private static void ThrowPostfix(Rigidbody __state)
        {
            try
            {
                if (CoopManager.ClientSynced && __state != null)
                {
                    CoopManager.Instance.Poses.Claim(__state, 2f);
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("ThrowPostfix: " + ex);
            }
        }

        private static void RangedThrowPostfix()
        {
            try
            {
                if (!CoopManager.ClientSynced)
                {
                    return;
                }
                Camera cam = GameInfo.MainCamera;
                if (cam == null)
                {
                    return;
                }
                RaycastHit[] hits = Physics.SphereCastAll(cam.transform.position, 0.6f, cam.transform.forward, 40f, ~0, QueryTriggerInteraction.Ignore);
                foreach (RaycastHit hit in hits)
                {
                    if (hit.rigidbody != null && !hit.rigidbody.isKinematic)
                    {
                        CoopManager.Instance.Poses.Claim(hit.rigidbody, 2f);
                    }
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("RangedThrowPostfix: " + ex);
            }
        }

        // ---------------------------------------------------------------- interactions

        private static bool SkipWhileReplayingPrefix()
        {
            return !InteractSync.Replaying;
        }

        // ---------------------------------------------------------------- shared career

        private static bool CurrencyChangedPrefix(CurrencyChangedEvent ev)
        {
            try
            {
                CoopManager mgr = CoopManager.Instance;
                if (RemoteActions.Active)
                {
                    // Re-running another player's button press. Charges were paid by whoever pressed it (a friend's
                    // own charges already go to the host). A reward goes to the host's account only: that's where
                    // the friend's own copy of it is dropped.
                    bool hostReward = mgr != null && mgr.IsHost && ev != null && ev.Operation == CurrencyChangedEvent.CurrencyOperation.Add;
                    if (!hostReward)
                    {
                        SyncStats.Add("remoteCurrencySkipped");
                        return false;
                    }
                    return true;
                }
                if (mgr != null && CareerSync.ClientActive)
                {
                    return mgr.Career.ClientOnCurrencyChanged(ev);
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("CurrencyChangedPrefix: " + ex);
            }
            return true;
        }

        private static void PlayerDeathPostfix()
        {
            try
            {
                if (CareerSync.ClientActive)
                {
                    CoopManager.Instance?.Career.ClientOnDeath();
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("PlayerDeathPostfix: " + ex);
            }
        }

        private static void RespawnedPostfix()
        {
            try
            {
                CareerSync.AfterRespawn();
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("RespawnedPostfix: " + ex);
            }
        }

        // ---------------------------------------------------------------- pause

        private static void GameStatePostfix()
        {
            try
            {
                CoopManager mgr = CoopManager.Instance;
                if (mgr == null || !mgr.IsConnected || !CoopPlugin.KeepWorldRunningWhenPaused.Value)
                {
                    return;
                }
                if (GameSession.CurrentGameState == GameSession.GameState.Paused && Time.timeScale == 0f)
                {
                    Time.timeScale = 1f;
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("GameStatePostfix: " + ex);
            }
        }
    }
}
