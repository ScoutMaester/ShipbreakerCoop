using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BBI.Unity.Game;
using HarmonyLib;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
using UnityEngine.Events;

namespace ShipbreakerCoop
{
    /// <summary>
    /// Shares the buttons on the ship: door switches, airlock / room pressure panels, power breaker boxes, space
    /// truck part extraction, collectible pickups and other one-time objects.
    ///
    /// When a player finishes using one ("ProgressComplete"), the game runs whatever the panel is wired to: a
    /// door switch calls Switch.TryInteractWith, an airlock panel calls RoomProbe.TryToggleAirPressure, a breaker
    /// box calls BreakerController.TriggerPop. We send which panel it was; everyone else runs the same completion
    /// on their copy, so the same wiring fires there. Clients send theirs to the host, which runs it and passes it
    /// on to the other clients.
    ///
    /// Effects on the player who pressed it (damage, oxygen and fuel refills, money, achievements) are only for
    /// that player: RemoteActions keeps them from happening to anyone else. Breaker boxes carry the presser's
    /// outcome (popped safely or not), since each PC's warning lights run on their own. Doors and air pressure are
    /// toggles, so presses for the same door or room are applied one at a time, each after the previous one has
    /// finished moving, so every PC ends up in the same state.
    /// </summary>
    internal sealed class InteractSync
    {
        private const int kMaxPending = 64;
        private const float kMaxWait = 30f;          // give up on a press whose door/room never becomes free
        private const float kNoMoveRelease = 2.5f;   // a press that didn't start anything moving within this long is done
        private const float kMaxFlight = 30f;
        private const int kRateWindowMax = 30;       // per client, per 5 seconds
        private const float kRateWindow = 5f;

        /// <summary>True while another player's interaction is being re-run here.</summary>
        public static bool Replaying;

        private const float kBreakerSendWait = 1f;    // longest we hold a breaker press waiting for its outcome

        // Ship systems a shared panel may drive (matched by class name, including base classes).
        private static readonly HashSet<string> sWorldTargets = new HashSet<string>
        {
            "Switch", "RoomProbe", "SpaceTruckPartExtractionController", "RadioactiveContainmentUnit",
            "TriggerableSalvage", "DamageObjectsAction"
        };

        // Session, menu, purchase and inventory actions. A panel whose wiring reaches one of these is never shared.
        private static readonly HashSet<string> sNeverShare = new HashSet<string>
        {
            "TriggerableCost", "VendingMachinePurchaseBase", "AddToInventoryAction", "SellModuleAction",
            "NarrativeItemComponent", "TriggerableSendToHAB", "TriggerableSendToBay", "TriggerableLevelComplete",
            "TriggerableLevelReset", "LoadLevelAction", "LoadFrontEndAction", "CheckpointAction",
            "ChangeEquipmentAction", "ChangeEquipmentLoadoutAction", "TriggerableChangeHabEntryState",
            "TriggerableStopShiftTimer", "TriggerableGameStateChange", "TriggerableSpawnShip",
            "TriggerableModuleSpawner", "SetTimescaleAction", "ShowPromptPopup", "ForceReactorMeltdown",
            "VaporizeAction",
            // These run their events later from their own timers, where we can't tell they came from a re-run.
            "SequenceAction", "Ticker", "TriggerableQueueTimeline"
        };

        // Effects on the player who pressed it. With RemoteActions in place these only happen to that player;
        // without it a panel that reaches one of these isn't shared.
        private static readonly HashSet<string> sPlayerOnlyFallback = new HashSet<string>
        {
            "TriggerableDamagePlayer", "TriggerableVitalityChange", "TriggerableThrusterCharge",
            "TriggerableInvulnerability", "TriggerableBlockPlayerAction", "TriggerableForceEquip", "TriggerableFade"
        };

        private sealed class Info
        {
            public bool Shared;
            public bool OtherSystem;
            public string Why;
            public readonly List<Switch> Switches = new List<Switch>();
            public readonly List<RoomProbe> Probes = new List<RoomProbe>();
            public readonly List<BreakerController> Breakers = new List<BreakerController>();
            public float MaxDelay;
        }

        private sealed class Pending
        {
            public uint Id;
            public uint Hash;
            public byte Ordinal;
            public string Who;
            public float Since;
            public byte[] Outcomes;
        }

        /// <summary>A local breaker press, held until the game has popped the breaker so we know how it went.</summary>
        private sealed class AwaitingPop
        {
            public uint Id;
            public uint Hash;
            public byte Ordinal;
            public string Name;
            public List<BreakerController> Breakers;
            public byte[] Outcomes;
            public bool[] Known;
            public float Since;
            public float Wait;
        }

        private sealed class Forced
        {
            public byte Outcome;
            public float Until;
        }

        private sealed class Flight
        {
            public float Since;
            public int Frame;
            public bool SawBusy;
        }

        private sealed class Rate
        {
            public float WindowStart;
            public int Count;
        }

        private readonly CoopManager mMgr;
        private readonly MsgWriter mW = new MsgWriter();
        private readonly List<Pending> mPending = new List<Pending>();
        private readonly Dictionary<Entity, Flight> mFlights = new Dictionary<Entity, Flight>();
        private readonly Dictionary<Peer, Rate> mRates = new Dictionary<Peer, Rate>();
        private readonly Dictionary<int, Info> mInfo = new Dictionary<int, Info>();
        private readonly List<InteractableObject> mScratch = new List<InteractableObject>();
        private readonly List<Entity> mTargets = new List<Entity>();
        private readonly List<Entity> mFlightKeys = new List<Entity>();
        private readonly HashSet<Entity> mBlocked = new HashSet<Entity>();
        private readonly List<AwaitingPop> mAwaiting = new List<AwaitingPop>();
        private readonly Dictionary<int, Forced> mForcedPops = new Dictionary<int, Forced>();
        private readonly Dictionary<Type, FieldInfo[]> mLinkFields = new Dictionary<Type, FieldInfo[]>();
        private int mLoggedUnshared;
        private InteractionController mController;

        private static MethodInfo sEndInteraction;  // InteractionController.EndInteraction
        private static bool sReflected;

        public InteractSync(CoopManager mgr)
        {
            mMgr = mgr;
        }

        public void RegisterGameHandlers()
        {
            Main.EventSystem.AddHandler(new Carbon.Core.Events.EventHandler<InteractionEvent>(OnInteraction));
        }

        public void Reset()
        {
            mPending.Clear();
            mFlights.Clear();
            mRates.Clear();
            mInfo.Clear();
            mAwaiting.Clear();
            mForcedPops.Clear();
            Replaying = false;
            RemoteActions.Reset();
        }

        private static bool InWorld(CoopManager mgr)
        {
            return (mgr.IsHost && NetRegistry.Active) || CoopManager.ClientSynced;
        }

        // ================================================================== local player used something

        private void OnInteraction(InteractionEvent ev)
        {
            try
            {
                if (Replaying || ev == null || ev.Interaction != InteractionEvent.InteractionType.ProgressComplete)
                {
                    return;
                }
                InteractableObject io = ev.InteractableObject;
                if (io == null)
                {
                    return;
                }
                bool host = CoopManager.HostWithWorldPeers && NetRegistry.Active;
                bool client = CoopManager.ClientSynced;
                if (!host && !client)
                {
                    return;
                }
                Info info = Classify(io);
                if (!info.Shared || !TryIdentify(io, out uint id, out uint hash, out byte ordinal))
                {
                    SyncStats.Add("interactNotShared");
                    if (mLoggedUnshared++ < 30)
                    {
                        CoopPlugin.Verbose($"Used \"{io.name}\", not shared: {(info.Shared ? "not on a tracked ship part" : info.Why)}.");
                    }
                    return;
                }
                StartFlights(io, info); // presses from others for the same door/room wait until this one is done here
                if (info.Breakers.Count > 0)
                {
                    // The game pops the breaker a moment later; send once we know whether it was a safe pop.
                    int n = Math.Min(info.Breakers.Count, 8);
                    mAwaiting.Add(new AwaitingPop
                    {
                        Id = id, Hash = hash, Ordinal = ordinal, Name = io.name,
                        Breakers = info.Breakers.GetRange(0, n), Outcomes = new byte[n], Known = new bool[n],
                        Since = Time.unscaledTime, Wait = kBreakerSendWait + Math.Min(info.MaxDelay, 30f)
                    });
                    return;
                }
                Send(id, hash, ordinal, null, io.name);
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogError("InteractSync.OnInteraction: " + ex);
            }
        }

        private void Send(uint id, uint hash, byte ordinal, byte[] outcomes, string name)
        {
            var w = mW.Begin(Msg.Interact);
            w.Write(id);
            w.Write(hash);
            w.Write(ordinal);
            int n = outcomes?.Length ?? 0;
            w.Write((byte)n);
            for (int i = 0; i < n; i++)
            {
                w.Write(outcomes[i]);
            }
            byte[] msg = mW.ToArray();
            if (mMgr.IsHost)
            {
                if (!CoopManager.HostWithWorldPeers)
                {
                    return;
                }
                mMgr.BroadcastWorld(msg, true);
            }
            else if (CoopManager.ClientSynced)
            {
                mMgr.SendToHost(msg, true);
            }
            else
            {
                return;
            }
            SyncStats.Add("interactSent");
            CoopPlugin.Verbose($"Used \"{name}\" on #{id}" + (n > 0 ? $" (breaker {(outcomes[0] == 0 ? "popped safely" : "popped unsafely")})" : ""));
        }

        /// <summary>Prefix on BreakerController.TriggerPop: record how a local press went, or give a re-run press
        /// the outcome the player who pressed it got.</summary>
        public void OnBreakerPop(BreakerController b)
        {
            int key = b.GetInstanceID();
            if (RemoteActions.Active)
            {
                if (mForcedPops.TryGetValue(key, out Forced f))
                {
                    mForcedPops.Remove(key);
                    if (Time.unscaledTime <= f.Until)
                    {
                        RemoteActions.ForceBreakerOutcome(b, f.Outcome);
                        SyncStats.Add("breakerOutcomeApplied");
                    }
                }
                return;
            }
            for (int i = 0; i < mAwaiting.Count; i++)
            {
                AwaitingPop a = mAwaiting[i];
                int idx = a.Breakers.IndexOf(b);
                if (idx < 0 || a.Known[idx])
                {
                    continue;
                }
                a.Outcomes[idx] = RemoteActions.ReadBreakerOutcome(b);
                a.Known[idx] = true;
                if (Array.TrueForAll(a.Known, k => k))
                {
                    mAwaiting.RemoveAt(i);
                    Send(a.Id, a.Hash, a.Ordinal, a.Outcomes, a.Name);
                }
                return;
            }
        }

        private void FlushAwaiting()
        {
            float now = Time.unscaledTime;
            for (int i = 0; i < mAwaiting.Count; i++)
            {
                AwaitingPop a = mAwaiting[i];
                if (now - a.Since < a.Wait)
                {
                    continue;
                }
                for (int k = 0; k < a.Known.Length; k++)
                {
                    if (!a.Known[k])
                    {
                        a.Outcomes[k] = RemoteActions.ReadBreakerOutcome(a.Breakers[k]);
                    }
                }
                mAwaiting.RemoveAt(i--);
                Send(a.Id, a.Hash, a.Ordinal, a.Outcomes, a.Name);
            }
        }

        private static byte[] ReadOutcomes(BinaryReader r)
        {
            if (r.BaseStream.Position >= r.BaseStream.Length)
            {
                return null;
            }
            int n = Math.Min((int)r.ReadByte(), 8);
            var outcomes = new byte[n];
            for (int i = 0; i < n; i++)
            {
                outcomes[i] = r.ReadByte() == 0 ? (byte)0 : (byte)1;
            }
            return outcomes;
        }

        // ================================================================== messages

        /// <summary>Host: a client used something. Run it here and pass it on to the other clients.</summary>
        public void HostOnInteract(Peer peer, BinaryReader r, byte[] buffer, int length)
        {
            uint id = r.ReadUInt32();
            uint hash = r.ReadUInt32();
            byte ordinal = r.ReadByte();
            byte[] outcomes = ReadOutcomes(r);
            float now = Time.unscaledTime;
            if (!mRates.TryGetValue(peer, out Rate rate))
            {
                rate = new Rate { WindowStart = now };
                mRates[peer] = rate;
            }
            if (now - rate.WindowStart > kRateWindow)
            {
                rate.WindowStart = now;
                rate.Count = 0;
            }
            if (++rate.Count > kRateWindowMax)
            {
                SyncStats.Add("interactRateLimited");
                return;
            }
            if (!Accept(id, hash, ordinal, outcomes, peer.Name))
            {
                return; // not here, or not a panel we share: don't pass it on
            }
            var copy = new byte[length];
            Buffer.BlockCopy(buffer, 0, copy, 0, length);
            mMgr.BroadcastWorld(copy, true, peer);
        }

        /// <summary>Client: the host (or another client, through the host) used something. Comes through the
        /// ordered world queue, so any cut the host made before it has already happened here.</summary>
        public void ClientOnInteract(BinaryReader r)
        {
            uint id = r.ReadUInt32();
            uint hash = r.ReadUInt32();
            byte ordinal = r.ReadByte();
            Accept(id, hash, ordinal, ReadOutcomes(r), "Another player");
        }

        /// <summary>Checks the panel exists here and is one we share, then queues it. False if not.</summary>
        private bool Accept(uint id, uint hash, byte ordinal, byte[] outcomes, string who)
        {
            if (!NetRegistry.TryGetPart(id, out StructurePart part))
            {
                SyncStats.Add(NetRegistry.WasEverKnown(id) ? "interactPartGone" : "interactUnknownPart");
                return false;
            }
            InteractableObject io = Find(part, hash, ordinal);
            if (io == null)
            {
                SyncStats.Add("interactNoMatch");
                CoopPlugin.Verbose($"{who} used something on #{id} that doesn't exist here.");
                return false;
            }
            Info info = Classify(io);
            if (!info.Shared)
            {
                SyncStats.Add("interactRefused");
                CoopPlugin.Verbose($"{who} used \"{io.name}\" on #{id}, which isn't shared ({info.Why}).");
                return false;
            }
            if (mPending.Count >= kMaxPending)
            {
                SyncStats.Add("interactQueueFull");
                return false;
            }
            mPending.Add(new Pending { Id = id, Hash = hash, Ordinal = ordinal, Who = who, Since = Time.time, Outcomes = outcomes });
            ProcessPending();
            return true;
        }

        public void Tick()
        {
            if (mAwaiting.Count > 0)
            {
                FlushAwaiting();
            }
            if (mPending.Count == 0 && mFlights.Count == 0)
            {
                return;
            }
            if (!InWorld(mMgr) || !GameInfo.HasWorld)
            {
                mPending.Clear();
                mFlights.Clear();
                return;
            }
            UpdateFlights();
            ProcessPending();
        }

        // ================================================================== ordering presses per door / room

        /// <summary>Runs queued presses in arrival order. A press waits while a door or room it controls is moving
        /// or still finishing an earlier press, and so does every later press for the same door or room.</summary>
        private void ProcessPending()
        {
            if (mPending.Count == 0 || !GameInfo.HasWorld)
            {
                return;
            }
            EntityManager em = GameInfo.EM;
            float now = Time.time;
            mBlocked.Clear();
            for (int i = 0; i < mPending.Count; i++)
            {
                Pending p = mPending[i];
                InteractableObject io = null;
                if (NetRegistry.TryGetPart(p.Id, out StructurePart part))
                {
                    io = Find(part, p.Hash, p.Ordinal);
                }
                if (io == null)
                {
                    mPending.RemoveAt(i--);
                    SyncStats.Add("interactGoneWhileWaiting");
                    continue;
                }
                Info info = Classify(io);
                CollectTargets(em, info, mTargets);
                bool queued = false;   // behind an earlier press (ours or someone else's) for the same door/room
                bool busy = false;     // the door/room is moving for some other reason
                foreach (Entity e in mTargets)
                {
                    if (mBlocked.Contains(e) || mFlights.ContainsKey(e))
                    {
                        queued = true;
                    }
                    else if (IsBusy(em, e))
                    {
                        busy = true;
                    }
                }
                if (queued || busy)
                {
                    if (queued)
                    {
                        p.Since = now; // only time spent waiting on the door/room itself counts towards giving up
                    }
                    if (now - p.Since > kMaxWait)
                    {
                        // Still moving after all this time (stuck door, breached room): the press would be ignored.
                        mPending.RemoveAt(i--);
                        SyncStats.Add("interactDropped");
                        CoopPlugin.Verbose($"Gave up on \"{io.name}\" on #{p.Id}: what it controls never stopped moving here.");
                    }
                    else
                    {
                        foreach (Entity e in mTargets)
                        {
                            mBlocked.Add(e); // keep later presses for the same door/room behind this one
                        }
                    }
                    continue;
                }
                mPending.RemoveAt(i--);
                Apply(io, info, p.Id, p.Who, p.Outcomes);
                foreach (Entity e in mTargets)
                {
                    mBlocked.Add(e);
                }
            }
        }

        private void StartFlights(InteractableObject io, Info info)
        {
            if (!GameInfo.HasWorld)
            {
                return;
            }
            CollectTargets(GameInfo.EM, info, mTargets);
            float now = Time.time;
            foreach (Entity e in mTargets)
            {
                mFlights[e] = new Flight { Since = now, Frame = Time.frameCount };
            }
        }

        /// <summary>A press is finished once what it controls has started and stopped moving (or never started).</summary>
        private void UpdateFlights()
        {
            if (mFlights.Count == 0)
            {
                return;
            }
            EntityManager em = GameInfo.EM;
            float now = Time.time; // game time: doors and air pressure stop while the game is paused
            mFlightKeys.Clear();
            mFlightKeys.AddRange(mFlights.Keys);
            foreach (Entity e in mFlightKeys)
            {
                Flight f = mFlights[e];
                bool busy = em.Exists(e) && IsBusy(em, e);
                if (busy)
                {
                    f.SawBusy = true;
                }
                float age = now - f.Since;
                bool neverMoved = !f.SawBusy && age > kNoMoveRelease && Time.frameCount - f.Frame > 3;
                if (!em.Exists(e) || (f.SawBusy && !busy) || neverMoved || age > kMaxFlight)
                {
                    mFlights.Remove(e);
                }
            }
        }

        /// <summary>The doors a panel's switches open and close, and the rooms its pressure controls change.</summary>
        private static void CollectTargets(EntityManager em, Info info, List<Entity> into)
        {
            into.Clear();
            if (info.Switches.Count > 0)
            {
                using (var slaves = new NativeList<Entity>(16, Allocator.Temp))
                {
                    foreach (Switch sw in info.Switches)
                    {
                        slaves.Clear();
                        try
                        {
                            if (sw == null || !sw.TryGetSlaves(slaves))
                            {
                                continue;
                            }
                        }
                        catch (Exception)
                        {
                            continue;
                        }
                        for (int i = 0; i < slaves.Length; i++)
                        {
                            if (em.Exists(slaves[i]) && !into.Contains(slaves[i]))
                            {
                                into.Add(slaves[i]);
                            }
                        }
                    }
                }
            }
            foreach (RoomProbe probe in info.Probes)
            {
                if (probe == null)
                {
                    continue;
                }
                Entity room;
                try
                {
                    room = probe.RoomEntity;
                }
                catch (Exception)
                {
                    continue;
                }
                if (room == Entity.Null || !em.Exists(room) || into.Contains(room))
                {
                    continue;
                }
                into.Add(room);
                if (em.HasComponent<RoomComponent>(room))
                {
                    Entity group = em.GetComponentData<RoomComponent>(room).RoomGroupEntity;
                    if (group != Entity.Null && em.Exists(group) && !into.Contains(group))
                    {
                        into.Add(group);
                    }
                }
            }
        }

        private static bool IsBusy(EntityManager em, Entity e)
        {
            if (!em.Exists(e))
            {
                return false;
            }
            if (em.HasComponent<Door>(e))
            {
                Door d = em.GetComponentData<Door>(e);
                return d.ChangingState || d.DesiredState != d.CurrentState; // moving, or about to
            }
            if (em.HasComponent<RoomComponent>(e))
            {
                RoomComponent rc = em.GetComponentData<RoomComponent>(e);
                return rc.AirPressureChangeRequest != 0 || rc.DoorChangeingStateCount != 0 || !Settled(rc.AirPressureState);
            }
            if (em.HasComponent<RoomGroup>(e))
            {
                RoomGroup rg = em.GetComponentData<RoomGroup>(e);
                return rg.AirPressureChangeRequest != 0 || rg.DoorChangeingStateCount != 0 || !Settled(rg.AirPressureState);
            }
            return false;
        }

        private static bool Settled(RoomPressurization s)
        {
            return s == RoomPressurization.Pressurized || s == RoomPressurization.Decompressed;
        }

        // ================================================================== re-running an interaction

        private void Apply(InteractableObject io, Info info, uint id, string who, byte[] outcomes)
        {
            if (!io.HasUsesRemaining)
            {
                SyncStats.Add("interactUsedUp");
                return;
            }
            for (int i = 0; i < info.Breakers.Count; i++)
            {
                if (info.Breakers[i] != null)
                {
                    byte o = outcomes != null && i < outcomes.Length ? outcomes[i] : (byte)0; // unknown: treat as safe
                    mForcedPops[info.Breakers[i].GetInstanceID()] = new Forced { Outcome = o, Until = Time.unscaledTime + 120f };
                }
            }
            bool wasInteracting = io.IsInteracting;
            Replaying = true;
            try
            {
                // The same two steps the game takes when the local player finishes using it: Complete() counts
                // the use, plays the sound and removes one-shot objects; the event runs whatever it is wired to.
                // Everything this sets off counts as the other player's (RemoteActions): no damage, refills,
                // charges or achievements here.
                try
                {
                    io.Complete();
                }
                catch (Exception ex)
                {
                    CoopPlugin.Verbose($"Completing \"{io.name}\" failed ({ex.Message}); running its actions anyway.");
                }
                Main.EventSystem.Post(InteractionEvent.GetEvent(InteractionEvent.InteractionType.ProgressComplete, io));
            }
            finally
            {
                Replaying = false;
            }
            if (wasInteracting && io != null)
            {
                // This player is looking at the same panel. End their interaction the way the game does after a
                // press, so they have to let go of the button before it can be pressed again.
                if (!EndLocalInteraction(io) && io.gameObject.activeInHierarchy)
                {
                    io.IsInteracting = true;
                }
            }
            StartFlights(io, info);
            SyncStats.Add("interactApplied");
            CoopPlugin.Verbose($"{who} used \"{io.name}\" on #{id}");
        }

        private bool EndLocalInteraction(InteractableObject io)
        {
            try
            {
                Reflect();
                if (sEndInteraction == null)
                {
                    return false;
                }
                if (mController == null)
                {
                    mController = UnityEngine.Object.FindObjectOfType<InteractionController>();
                }
                if (mController == null || mController.CurrentInteractable != io)
                {
                    return false;
                }
                sEndInteraction.Invoke(mController, null);
                return true;
            }
            catch (Exception ex)
            {
                CoopPlugin.Verbose("EndLocalInteraction: " + ex.Message);
                return false;
            }
        }

        // ================================================================== identifying objects

        /// <summary>The tracked ship part an interactable belongs to (nearest StructurePart above it, active or not).</summary>
        private static StructurePart OwnerPart(InteractableObject io)
        {
            for (Transform t = io.transform; t != null; t = t.parent)
            {
                StructurePart sp = t.GetComponent<StructurePart>();
                if (sp != null)
                {
                    return sp;
                }
            }
            return null;
        }

        private static uint NameHash(string s)
        {
            uint h = 2166136261u;
            if (s != null)
            {
                for (int i = 0; i < s.Length; i++)
                {
                    h = (h ^ s[i]) * 16777619u;
                }
            }
            return h;
        }

        /// <summary>Interactables that belong to this part, in hierarchy order (the same on every PC for the same ship).</summary>
        private static void Collect(StructurePart part, List<InteractableObject> into)
        {
            into.Clear();
            InteractableObject[] all = part.GetComponentsInChildren<InteractableObject>(true);
            foreach (InteractableObject io in all)
            {
                if (io != null && OwnerPart(io) == part)
                {
                    into.Add(io);
                }
            }
        }

        /// <summary>Part id, name hash and which of the same-named objects on that part it is.</summary>
        private bool TryIdentify(InteractableObject io, out uint id, out uint hash, out byte ordinal)
        {
            id = 0;
            hash = 0;
            ordinal = 0;
            StructurePart part = OwnerPart(io);
            if (part == null || !NetRegistry.TryGetId(part, out id))
            {
                return false;
            }
            hash = NameHash(io.name);
            Collect(part, mScratch);
            int n = 0;
            foreach (InteractableObject other in mScratch)
            {
                if (other == io)
                {
                    if (n > 255)
                    {
                        return false;
                    }
                    ordinal = (byte)n;
                    return true;
                }
                if (NameHash(other.name) == hash)
                {
                    n++;
                }
            }
            return false;
        }

        private InteractableObject Find(StructurePart part, uint hash, byte ordinal)
        {
            Collect(part, mScratch);
            int n = 0;
            foreach (InteractableObject io in mScratch)
            {
                if (NameHash(io.name) != hash)
                {
                    continue;
                }
                if (n == ordinal)
                {
                    return io;
                }
                n++;
            }
            return null;
        }

        // ================================================================== what a panel is wired to

        private static void Reflect()
        {
            if (sReflected)
            {
                return;
            }
            sReflected = true;
            sEndInteraction = AccessTools.Method(typeof(InteractionController), "EndInteraction");
        }

        /// <summary>Fields through which a component can set off other things: UnityEvents, lists of entries that
        /// hold UnityEvents, and references (single, array or list) to other scripted actions.</summary>
        private FieldInfo[] LinkFields(Type t)
        {
            if (mLinkFields.TryGetValue(t, out FieldInfo[] cached))
            {
                return cached;
            }
            var list = new List<FieldInfo>();
            for (Type x = t; x != null && x != typeof(MonoBehaviour); x = x.BaseType)
            {
                foreach (FieldInfo f in x.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    Type ft = f.FieldType;
                    Type element = ft.IsArray ? ft.GetElementType()
                        : (ft.IsGenericType && ft.GetGenericTypeDefinition() == typeof(List<>) ? ft.GetGenericArguments()[0] : null);
                    if (typeof(UnityEventBase).IsAssignableFrom(ft) || IsActionType(ft)
                        || (element != null && (IsActionType(element) || HasEventFields(element))))
                    {
                        list.Add(f);
                    }
                }
            }
            FieldInfo[] arr = list.ToArray();
            mLinkFields[t] = arr;
            return arr;
        }

        private static bool IsActionType(Type t)
        {
            return typeof(ScriptingAction).IsAssignableFrom(t) || typeof(ITriggerableComponent).IsAssignableFrom(t);
        }

        private static bool HasEventFields(Type t)
        {
            if (t.IsPrimitive || t == typeof(string) || typeof(UnityEngine.Object).IsAssignableFrom(t))
            {
                return false;
            }
            foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (typeof(UnityEventBase).IsAssignableFrom(f.FieldType))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Everything a component can set off directly (one step).</summary>
        private void AddLinks(Component c, int depth, Queue<KeyValuePair<Component, int>> queue)
        {
            foreach (FieldInfo f in LinkFields(c.GetType()))
            {
                object v;
                try
                {
                    v = f.GetValue(c);
                }
                catch (Exception)
                {
                    continue;
                }
                AddLinkValue(v, depth, queue, 0);
            }
        }

        private void AddLinkValue(object v, int depth, Queue<KeyValuePair<Component, int>> queue, int nesting)
        {
            if (v == null || nesting > 1)
            {
                return;
            }
            if (v is UnityEventBase ev)
            {
                int count = ev.GetPersistentEventCount();
                for (int i = 0; i < count && i < 32; i++)
                {
                    if (ev.GetPersistentTarget(i) is Component target && target != null)
                    {
                        queue.Enqueue(new KeyValuePair<Component, int>(target, depth + 1));
                    }
                }
                return;
            }
            if (v is Component comp)
            {
                if (comp != null)
                {
                    queue.Enqueue(new KeyValuePair<Component, int>(comp, depth + 1));
                }
                return;
            }
            if (v is System.Collections.IList items)
            {
                int n = 0;
                foreach (object item in items)
                {
                    if (++n > 32)
                    {
                        break;
                    }
                    if (item is Component || item is UnityEventBase)
                    {
                        AddLinkValue(item, depth, queue, nesting + 1);
                    }
                    else if (item != null)
                    {
                        // A serialized entry class: follow the UnityEvents inside it.
                        foreach (FieldInfo f in item.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                        {
                            if (typeof(UnityEventBase).IsAssignableFrom(f.FieldType))
                            {
                                AddLinkValue(f.GetValue(item), depth, queue, nesting + 1);
                            }
                        }
                    }
                }
            }
        }

        private static bool ChargesMoney(global::TriggerableCurrencyChange money)
        {
            if (money.Changes == null)
            {
                return false;
            }
            foreach (global::TriggerableCurrencyChange.CurrencyChange change in money.Changes)
            {
                if (change.Operation != CurrencyChangedEvent.CurrencyOperation.Add)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsNamed(Type t, HashSet<string> names, out string hit)
        {
            for (; t != null && t != typeof(MonoBehaviour); t = t.BaseType)
            {
                if (names.Contains(t.Name))
                {
                    hit = t.Name;
                    return true;
                }
            }
            hit = null;
            return false;
        }

        /// <summary>
        /// Follows what a panel's completion runs: the "on interact complete" triggers on the panel and the
        /// methods they call (through other triggers too, a few levels deep). Cached per panel.
        /// </summary>
        private Info Classify(InteractableObject io)
        {
            int key = io.GetInstanceID();
            if (mInfo.TryGetValue(key, out Info cached))
            {
                return cached;
            }
            var info = new Info();
            try
            {
                Reflect();
                var visited = new HashSet<int>();
                var queue = new Queue<KeyValuePair<Component, int>>();
                foreach (MonoBehaviour mb in io.GetComponents<MonoBehaviour>())
                {
                    if (mb is TriggerableOnInteractProgressComplete
                        || (mb is global::TriggerableComponent tc && tc.TriggerOn == global::TriggerableComponent.TriggerType.OnInteractComplete))
                    {
                        queue.Enqueue(new KeyValuePair<Component, int>(mb, 0));
                        if (mb is ITriggerableComponent trig)
                        {
                            info.MaxDelay = Math.Max(info.MaxDelay, trig.Delay);
                        }
                    }
                }
                bool remote = RemoteActions.Ready;
                string blocked = null;
                while (queue.Count > 0 && visited.Count < 96 && blocked == null)
                {
                    KeyValuePair<Component, int> node = queue.Dequeue();
                    Component c = node.Key;
                    if (c == null || !visited.Add(c.GetInstanceID()))
                    {
                        continue;
                    }
                    Type type = c.GetType();
                    if (IsNamed(type, sNeverShare, out string never))
                    {
                        blocked = never;
                        break;
                    }
                    if (!remote && IsNamed(type, sPlayerOnlyFallback, out string bad))
                    {
                        blocked = bad;
                        break;
                    }
                    if (!remote && c is global::TriggerableCurrencyChange money && ChargesMoney(money))
                    {
                        // Without RemoteActions a charge would be taken again on every PC that re-runs it.
                        blocked = "TriggerableCurrencyChange (charges money)";
                        break;
                    }
                    if (c is BreakerController breaker)
                    {
                        if (!remote || !RemoteActions.BreakersReady)
                        {
                            blocked = "BreakerController";
                            break;
                        }
                        if (!info.Breakers.Contains(breaker))
                        {
                            info.Breakers.Add(breaker);
                        }
                    }
                    else if (IsNamed(type, sWorldTargets, out _))
                    {
                        if (c is Switch sw && !info.Switches.Contains(sw))
                        {
                            info.Switches.Add(sw);
                        }
                        else if (c is RoomProbe rp && !info.Probes.Contains(rp))
                        {
                            info.Probes.Add(rp);
                        }
                        else
                        {
                            info.OtherSystem = true;
                        }
                    }
                    if (node.Value >= 4)
                    {
                        continue;
                    }
                    AddLinks(c, node.Value, queue);
                }
                // Something used up by pressing it (a canister, a pickup): share it so it's gone for everyone.
                bool consumable = remote && (io.DestroyOnComplete || (io.Asset != null && io.Asset.Data.HasLimitedUses));
                bool world = info.Switches.Count > 0 || info.Probes.Count > 0 || info.Breakers.Count > 0 || info.OtherSystem || consumable;
                if (blocked != null)
                {
                    info.Shared = false;
                    info.Why = "its wiring reaches " + blocked;
                }
                else if (!world)
                {
                    info.Shared = false;
                    info.Why = "it doesn't change anything on the ship";
                }
                else
                {
                    info.Shared = true;
                    info.Why = null;
                }
            }
            catch (Exception ex)
            {
                info.Shared = false;
                info.Why = "error reading its wiring: " + ex.Message;
            }
            if (mInfo.Count > 4000)
            {
                mInfo.Clear();
            }
            mInfo[key] = info;
            return info;
        }
    }
}
