using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BBI.Unity.Game;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;

namespace ShipbreakerCoop
{
    /// <summary>
    /// Keeps track of game actions that are another player's button press being re-run here, so the effects that
    /// belong to the player who pressed it (damage, oxygen and fuel refills, money, achievements and tutorial
    /// progress) don't also happen to this player.
    ///
    /// Most of what a panel does runs a frame or more later: its triggers are queued in the game's
    /// TriggerableEventSystem, and those can queue more. The game already follows such cascades (for triggers
    /// started while a ship is being loaded); we follow them the same way: a trigger queued while a re-run is in
    /// progress is marked, and anything it queues while it runs is marked too.
    /// </summary>
    internal static class RemoteActions
    {
        /// <summary>Triggers that only affect the local player. Skipped (their own event still runs) when remote.</summary>
        private static readonly HashSet<string> sPlayerOnly = new HashSet<string>
        {
            "TriggerableDamagePlayer", "TriggerableVitalityChange", "TriggerableThrusterCharge",
            "TriggerableInvulnerability", "TriggerableBlockPlayerAction", "TriggerableForceEquip", "TriggerableFade",
            "TriggerablePATSender", "TriggerableCameraShake"
        };

        private static readonly HashSet<object> sMarked = new HashSet<object>();
        private static int sDepth;
        private static FieldInfo sEventField;      // PendingTrigger.mUnityEvent
        private static FieldInfo sComponentField;  // PendingTrigger.mTriggerableComponent
        private static FieldInfo sBreakerStage;    // BreakerController.mCurrentStage
        private static FieldInfo sDelayAmount;     // DelayAction.m_DelayAmount
        private static FieldInfo sDelayEvent;      // DelayAction.m_OnDelayComplete

        /// <summary>True once every hook this needs is in place. Without it, presses with player effects aren't shared.</summary>
        public static bool Ready { get; private set; }

        /// <summary>True once breaker boxes can be given the presser's outcome.</summary>
        public static bool BreakersReady { get; private set; }

        /// <summary>Running something that is another player's press (directly, or anything it set off).</summary>
        public static bool Active => InteractSync.Replaying || sDepth > 0;

        public static bool IsPlayerOnly(Type t)
        {
            for (; t != null && t != typeof(MonoBehaviour); t = t.BaseType)
            {
                if (sPlayerOnly.Contains(t.Name))
                {
                    return true;
                }
            }
            return false;
        }

        public static void Reset()
        {
            sMarked.Clear();
            sDepth = 0;
        }

        public static int ApplyPatches(Harmony h)
        {
            int ok = 0;
            try
            {
                Type pending = AccessTools.Inner(typeof(TriggerableEventSystem), "PendingTrigger");
                sEventField = pending != null ? AccessTools.Field(pending, "mUnityEvent") : null;
                sComponentField = pending != null ? AccessTools.Field(pending, "mTriggerableComponent") : null;
                MethodInfo setup = pending != null ? AccessTools.Method(pending, "Setup") : null;
                MethodInfo trigger = pending != null ? AccessTools.Method(pending, "Trigger") : null;
                MethodInfo clear = pending != null ? AccessTools.Method(pending, "Clear") : null;
                if (sEventField == null || sComponentField == null || setup == null || trigger == null || clear == null)
                {
                    CoopPlugin.Log.LogWarning("Could not find the game's trigger queue; buttons that also affect the player who presses them won't be shared.");
                    return 0;
                }
                h.Patch(setup, postfix: new HarmonyMethod(typeof(RemoteActions), nameof(SetupPostfix)));
                ok++;
                h.Patch(clear, postfix: new HarmonyMethod(typeof(RemoteActions), nameof(ClearPostfix)));
                ok++;
                h.Patch(trigger, prefix: new HarmonyMethod(typeof(RemoteActions), nameof(TriggerPrefix)),
                    finalizer: new HarmonyMethod(typeof(RemoteActions), nameof(TriggerFinalizer)));
                ok++;
                Ready = true;
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogWarning("Could not hook the game's trigger queue (" + ex.Message + "); buttons that also affect the player who presses them won't be shared.");
                return ok;
            }
            try
            {
                // DelayAction runs its event from a coroutine, outside the trigger queue: carry the mark across.
                sDelayAmount = AccessTools.Field(typeof(global::DelayAction), "m_DelayAmount");
                sDelayEvent = AccessTools.Field(typeof(global::DelayAction), "m_OnDelayComplete");
                MethodInfo doDelay = AccessTools.Method(typeof(global::DelayAction), "DoDelay");
                if (sDelayAmount != null && sDelayEvent != null && doDelay != null)
                {
                    h.Patch(doDelay, prefix: new HarmonyMethod(typeof(RemoteActions), nameof(DoDelayPrefix)));
                    ok++;
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogWarning("Could not hook DelayAction.DoDelay (" + ex.Message + ").");
            }
            try
            {
                sBreakerStage = AccessTools.Field(typeof(BreakerController), "mCurrentStage");
                MethodInfo pop = AccessTools.Method(typeof(BreakerController), "TriggerPop");
                if (sBreakerStage != null && pop != null)
                {
                    h.Patch(pop, prefix: new HarmonyMethod(typeof(RemoteActions), nameof(TriggerPopPrefix)));
                    ok++;
                    BreakersReady = true;
                }
                else
                {
                    CoopPlugin.Log.LogWarning("Could not find BreakerController.TriggerPop; breaker boxes won't be shared.");
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogWarning("Could not hook BreakerController.TriggerPop (" + ex.Message + "); breaker boxes won't be shared.");
            }
            return ok;
        }

        // ------------------------------------------------------------------ hooks

        private static void SetupPostfix(object __instance)
        {
            if (Active && __instance != null)
            {
                if (sMarked.Count > 20000)
                {
                    sMarked.Clear(); // only if Clear() were never called; can't happen in normal play
                }
                sMarked.Add(__instance);
            }
        }

        private static void ClearPostfix(object __instance)
        {
            if (__instance != null)
            {
                sMarked.Remove(__instance); // pooled: the object will be reused for an unrelated trigger
            }
        }

        private static bool TriggerPrefix(object __instance, ref bool __state)
        {
            __state = false;
            if (__instance == null || !sMarked.Contains(__instance))
            {
                return true;
            }
            __state = true;
            sDepth++;
            try
            {
                object component = sComponentField.GetValue(__instance);
                if (component != null && IsPlayerOnly(component.GetType()))
                {
                    // Run what it is wired to, but not its own effect on "the local player".
                    SyncStats.Add("remotePlayerEffectSkipped");
                    try
                    {
                        (sEventField.GetValue(__instance) as UnityEvent)?.Invoke();
                    }
                    catch (Exception ex)
                    {
                        Debug.LogException(ex);
                    }
                    return false;
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Verbose("RemoteActions.TriggerPrefix: " + ex.Message);
            }
            return true;
        }

        private static Exception TriggerFinalizer(bool __state, Exception __exception)
        {
            if (__state && sDepth > 0)
            {
                sDepth--;
            }
            return __exception;
        }

        private static bool DoDelayPrefix(global::DelayAction __instance)
        {
            if (!Active || __instance == null)
            {
                return true;
            }
            try
            {
                float delay = (float)sDelayAmount.GetValue(__instance);
                UnityEvent ev = sDelayEvent.GetValue(__instance) as UnityEvent;
                __instance.StartCoroutine(RemoteDelay(delay, ev));
                return false;
            }
            catch (Exception)
            {
                return true; // let the game's own version run (and report whatever went wrong)
            }
        }

        private static IEnumerator RemoteDelay(float delay, UnityEvent ev)
        {
            yield return new WaitForSeconds(delay);
            sDepth++;
            try
            {
                ev?.Invoke();
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
            }
            finally
            {
                if (sDepth > 0)
                {
                    sDepth--;
                }
            }
        }

        private static void TriggerPopPrefix(BreakerController __instance)
        {
            try
            {
                CoopManager mgr = CoopManager.Instance;
                if (mgr != null && __instance != null)
                {
                    mgr.Interactions.OnBreakerPop(__instance);
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("TriggerPopPrefix: " + ex);
            }
        }

        // ------------------------------------------------------------------ breaker stage

        /// <summary>0 = the lights say it's safe to pop now, 1 = not safe.</summary>
        public static byte ReadBreakerOutcome(BreakerController b)
        {
            try
            {
                if (sBreakerStage != null && b != null)
                {
                    return (int)sBreakerStage.GetValue(b) == 0 ? (byte)0 : (byte)1;
                }
            }
            catch (Exception)
            {
            }
            return 0;
        }

        public static void ForceBreakerOutcome(BreakerController b, byte outcome)
        {
            if (sBreakerStage != null && b != null)
            {
                sBreakerStage.SetValue(b, outcome == 0 ? 0 : 1);
            }
        }
    }
}
