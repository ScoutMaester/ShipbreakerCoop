using System;
using System.Collections.Generic;
using System.IO;
using BBI.Unity.Game;
using HarmonyLib;
using UnityEngine;

namespace ShipbreakerCoop
{
    /// <summary>A point stuck to a ship part (so it follows the part), or a world point when Id is 0.</summary>
    internal struct Anchor
    {
        public uint Id;
        public Vector3 Point;
        public Vector3 Normal;

        public static Anchor From(Vector3 worldPoint, Vector3 worldNormal, StructurePart preferred, Rigidbody body)
        {
            StructurePart part = null;
            uint id = 0;
            if (preferred != null && NetRegistry.TryGetId(preferred, out uint pid))
            {
                part = preferred;
                id = pid;
            }
            else if (body != null && NetRegistry.TryFindTrackedPart(body, out StructurePart bp, out uint bid))
            {
                part = bp;
                id = bid;
            }
            if (part != null)
            {
                return new Anchor
                {
                    Id = id,
                    Point = part.transform.InverseTransformPoint(worldPoint),
                    Normal = part.transform.InverseTransformDirection(worldNormal)
                };
            }
            return new Anchor { Id = 0, Point = worldPoint, Normal = worldNormal };
        }

        public bool TryResolve(out Vector3 point, out Vector3 normal)
        {
            if (Id == 0)
            {
                point = Point;
                normal = Normal;
                return true;
            }
            if (NetRegistry.TryGetPart(Id, out StructurePart part))
            {
                point = part.transform.TransformPoint(Point);
                normal = part.transform.TransformDirection(Normal);
                return true;
            }
            point = Vector3.zero;
            normal = Vector3.up;
            return false;
        }

        public void Write(BinaryWriter w)
        {
            w.Write(Id);
            w.Write(Point);
            w.Write(Normal);
        }

        public static Anchor Read(BinaryReader r)
        {
            return new Anchor { Id = r.ReadUInt32(), Point = r.ReadVector3(), Normal = r.ReadVector3() };
        }
    }

    /// <summary>Sends our position and tool use; draws everyone else as a suited figure with their ropes and beams.</summary>
    internal sealed class RemotePlayers
    {
        private const byte kInWorld = 1;
        private const byte kGrappling = 2;
        private const byte kStinger = 4;
        private const byte kSplitShot = 8;
        private const int kMaxTethers = 8;
        private const float kShotDuration = 0.35f;
        private static readonly Vector3 kPrimitiveMuzzle = new Vector3(0.18f, -0.28f, 0.45f);

        private sealed class Avatar
        {
            public byte Index;
            public GameObject Root;
            public GameObject Body;
            public bool BodyIsShared;
            public float NextBodyCheck;
            public Vector3 Muzzle = kPrimitiveMuzzle;
            public Vector3 Pos;
            public Quaternion Rot = Quaternion.identity;
            public Vector3 TargetPos;
            public Quaternion TargetRot = Quaternion.identity;
            public byte Flags;
            public float LastTime;
            public bool HasPose;

            public Anchor Grapple;
            public Anchor Stinger;
            public bool StingerValid;
            public Anchor Shot;
            public byte ShotCounter;
            public byte LastShotCounter;
            public float ShotStart = -10f;
            public readonly List<Anchor> TetherStarts = new List<Anchor>();
            public readonly List<Anchor> TetherEnds = new List<Anchor>();

            public RopeVisual GrappleRope;
            public BeamVisual StingerBeam;
            public BeamVisual CutBeam;
            public readonly List<RopeVisual> TetherRopes = new List<RopeVisual>();
            public readonly FxHandle StingerFx = new FxHandle();
            public readonly FxHandle CutFx = new FxHandle();
        }

        private static readonly Color[] kColors =
        {
            new Color(1f, 0.55f, 0.1f),
            new Color(0.2f, 0.75f, 1f),
            new Color(0.45f, 1f, 0.35f),
            new Color(1f, 0.3f, 0.55f),
            new Color(0.85f, 0.45f, 1f),
            new Color(1f, 0.9f, 0.25f),
            new Color(0.3f, 1f, 0.85f),
            new Color(1f, 1f, 1f)
        };

        private readonly CoopManager mMgr;
        private readonly MsgWriter mW = new MsgWriter();
        private readonly Dictionary<byte, Avatar> mAvatars = new Dictionary<byte, Avatar>();
        private float mNextSend;
        private GameObject mRoot;
        private GUIStyle mTagStyle;

        // Local tools
        private EquipmentController mEquipment;
        private GrapplingHook mHook;
        private CuttingToolController mCutter;
        private ScalpelController mScalpel;
        private TetherController mTethers;
        private float mNextFind;
        private static AccessTools.FieldRef<TetherController, List<Tether>> sActiveTethers;
        private byte mShotCounter;
        private float mShotTime = -10f;
        private Anchor mShotAnchor;
        private bool mCutHandlerRegistered;

        public RemotePlayers(CoopManager mgr)
        {
            mMgr = mgr;
        }

        public static Color ColorFor(byte index)
        {
            return kColors[index % kColors.Length];
        }

        public void RegisterGameHandlers()
        {
            if (mCutHandlerRegistered)
            {
                return;
            }
            Main.EventSystem.AddHandler(new Carbon.Core.Events.EventHandler<CuttingChangedEvent>(OnLocalCut));
            mCutHandlerRegistered = true;
        }

        public void Clear()
        {
            foreach (Avatar a in mAvatars.Values)
            {
                DestroyAvatar(a);
            }
            mAvatars.Clear();
        }

        public void Remove(byte index)
        {
            if (mAvatars.TryGetValue(index, out Avatar a))
            {
                DestroyAvatar(a);
                mAvatars.Remove(index);
            }
        }

        private static void DestroyAvatar(Avatar a)
        {
            HideTools(a);
            DestroyBody(a);
            if (a.Root != null)
            {
                UnityEngine.Object.Destroy(a.Root);
            }
            a.GrappleRope?.Destroy();
            a.StingerBeam?.Destroy();
            a.CutBeam?.Destroy();
            foreach (RopeVisual r in a.TetherRopes)
            {
                r.Destroy();
            }
            a.TetherRopes.Clear();
            a.Root = null;
            a.Body = null;
            a.BodyIsShared = false;
            a.GrappleRope = null;
            a.StingerBeam = null;
            a.CutBeam = null;
        }

        public void RemoveAllExcept(HashSet<byte> keep)
        {
            var drop = new List<byte>();
            foreach (byte k in mAvatars.Keys)
            {
                if (!keep.Contains(k))
                {
                    drop.Add(k);
                }
            }
            foreach (byte k in drop)
            {
                Remove(k);
            }
        }

        // ------------------------------------------------------------------ sending

        public void Tick()
        {
            if (mMgr.Role == Role.None)
            {
                return;
            }
            float now = Time.unscaledTime;
            bool inWorld = LocalInSharedWorld();
            if (inWorld)
            {
                VisualAssets.Refresh();
            }
            if (now >= mNextSend)
            {
                mNextSend = now + (inWorld ? 0.05f : 0.5f);
                SendState(inWorld);
            }
            UpdateAvatars(inWorld);
        }

        private bool LocalInSharedWorld()
        {
            if (!GameInfo.InBay)
            {
                return false;
            }
            if (mMgr.IsHost)
            {
                return NetRegistry.Active;
            }
            return CoopManager.ClientSynced;
        }

        private void FindTools()
        {
            if (Time.unscaledTime < mNextFind)
            {
                return;
            }
            mNextFind = Time.unscaledTime + 2f;
            if (mEquipment == null)
            {
                mEquipment = UnityEngine.Object.FindObjectOfType<EquipmentController>();
            }
            if (mHook == null)
            {
                mHook = UnityEngine.Object.FindObjectOfType<GrapplingHook>();
            }
            if (mCutter == null)
            {
                mCutter = UnityEngine.Object.FindObjectOfType<CuttingToolController>();
            }
            if (mScalpel == null)
            {
                mScalpel = UnityEngine.Object.FindObjectOfType<ScalpelController>();
            }
            if (mTethers == null)
            {
                mTethers = UnityEngine.Object.FindObjectOfType<TetherController>();
            }
        }

        /// <summary>The local player fired the splitsaw: remember where, so others can see the shot.</summary>
        private void OnLocalCut(CuttingChangedEvent ev)
        {
            try
            {
                if (ev == null || ev.State == CuttingChangedEvent.CutState.Ready || mMgr.Role == Role.None)
                {
                    return;
                }
                Camera cam = GameInfo.MainCamera;
                if (cam == null)
                {
                    return;
                }
                Vector3 origin = cam.transform.position;
                Vector3 fwd = cam.transform.forward;
                if (Physics.Raycast(origin, fwd, out RaycastHit hit, 25f, ~0, QueryTriggerInteraction.Ignore))
                {
                    mShotAnchor = Anchor.From(hit.point, hit.normal, hit.collider.GetComponentInParent<StructurePart>(), hit.rigidbody);
                }
                else
                {
                    mShotAnchor = new Anchor { Id = 0, Point = origin + fwd * 15f, Normal = -fwd };
                }
                mShotCounter++;
                mShotTime = Time.unscaledTime;
            }
            catch (Exception ex)
            {
                CoopPlugin.Verbose("Cut visual capture failed: " + ex.Message);
            }
        }

        private void SendState(bool inWorld)
        {
            if (mMgr.IsClient && (mMgr.HostPeer == null || !mMgr.HostPeer.Handshaken))
            {
                return;
            }
            Transform player = inWorld ? GameInfo.LocalPlayer : null;
            byte flags = 0;
            Vector3 pos = Vector3.zero;
            Quaternion rot = Quaternion.identity;
            Vector3 aim = Vector3.zero;
            Anchor grapple = default(Anchor);
            Anchor stinger = default(Anchor);
            bool stingerValid = false;
            var tethers = new List<KeyValuePair<Anchor, Anchor>>();
            if (player != null)
            {
                flags |= kInWorld;
                pos = player.position;
                rot = player.rotation;
                Camera cam = GameInfo.MainCamera;
                Vector3 fwd = cam != null ? cam.transform.forward : player.forward;
                aim = (cam != null ? cam.transform.position : pos) + fwd * 8f;
                FindTools();
                try
                {
                    CaptureTools(ref flags, ref grapple, ref stinger, ref stingerValid, tethers);
                }
                catch (Exception ex)
                {
                    CoopPlugin.Verbose("Tool capture failed: " + ex.Message);
                }
            }
            BinaryWriter w = mW.Begin(Msg.PlayerState);
            w.Write(mMgr.MyIndex);
            w.Write(flags);
            w.Write(pos);
            w.Write(rot);
            w.Write(aim);
            if ((flags & kGrappling) != 0)
            {
                grapple.Write(w);
            }
            if ((flags & kStinger) != 0)
            {
                stinger.Write(w);
                w.Write(stingerValid);
            }
            if ((flags & kSplitShot) != 0)
            {
                w.Write(mShotCounter);
                mShotAnchor.Write(w);
            }
            w.Write((byte)tethers.Count);
            foreach (KeyValuePair<Anchor, Anchor> t in tethers)
            {
                t.Key.Write(w);
                t.Value.Write(w);
            }
            byte[] data = mW.ToArray();
            if (mMgr.IsHost)
            {
                mMgr.BroadcastAll(data, false);
            }
            else
            {
                mMgr.SendToHost(data, false);
            }
        }

        private void CaptureTools(ref byte flags, ref Anchor grapple, ref Anchor stinger, ref bool stingerValid, List<KeyValuePair<Anchor, Anchor>> tethers)
        {
            if (mHook != null && mHook.GrappledRigidbody != null)
            {
                Rigidbody rb = mHook.GrappledRigidbody;
                Vector3 p = rb.transform.TransformPoint(mHook.GrappledRigidbodyLocalHitPoint);
                Vector3 n = rb.transform.TransformDirection(mHook.GrappledRigidbodyLocalNormal);
                grapple = Anchor.From(p, n, mHook.GrappledStructurePart, rb);
                flags |= kGrappling;
            }
            bool cutterOut = mEquipment != null && mEquipment.CurrentEquipment == EquipmentController.Equipment.CuttingTool;
            if (cutterOut && mCutter != null && mScalpel != null && mCutter.CurrentMode == CuttingToolController.CutterMode.Scalpel &&
                LynxControls.Instance != null && LynxControls.Instance.GetInputIsPressed(GameplayActions.GameplayActionSet.CutterFire))
            {
                ScalpelTarget t = mScalpel.Target;
                if (t != null && (t.Part != null || t.GameObject != null))
                {
                    stinger = Anchor.From(t.Position, t.Normal, t.Part, null);
                    stingerValid = t.IsValid;
                    flags |= kStinger;
                }
            }
            if (Time.unscaledTime - mShotTime < kShotDuration)
            {
                flags |= kSplitShot;
            }
            if (mTethers != null)
            {
                if (sActiveTethers == null)
                {
                    sActiveTethers = AccessTools.FieldRefAccess<TetherController, List<Tether>>("mActiveTethers");
                }
                List<Tether> list = sActiveTethers(mTethers);
                if (list != null)
                {
                    foreach (Tether t in list)
                    {
                        if (t == null || tethers.Count >= kMaxTethers)
                        {
                            continue;
                        }
                        Anchor a = Anchor.From(t.WorldStartAttachPoint, t.WorldStartNormal, null, t.StartAnchor);
                        Anchor b = Anchor.From(t.WorldEndAttachPoint, t.WorldEndNormal, null, t.EndAnchor);
                        tethers.Add(new KeyValuePair<Anchor, Anchor>(a, b));
                    }
                }
            }
        }

        // ------------------------------------------------------------------ receiving

        public void OnPlayerState(Peer from, byte[] buffer, int length, BinaryReader r)
        {
            byte index = r.ReadByte();
            byte flags = r.ReadByte();
            Vector3 pos = r.ReadVector3();
            Quaternion rot = r.ReadQuaternion();
            r.ReadVector3(); // aim (kept for older layouts / debugging)
            Anchor grapple = default(Anchor);
            Anchor stinger = default(Anchor);
            bool stingerValid = false;
            byte shotCounter = 0;
            Anchor shot = default(Anchor);
            if ((flags & kGrappling) != 0)
            {
                grapple = Anchor.Read(r);
            }
            if ((flags & kStinger) != 0)
            {
                stinger = Anchor.Read(r);
                stingerValid = r.ReadBoolean();
            }
            if ((flags & kSplitShot) != 0)
            {
                shotCounter = r.ReadByte();
                shot = Anchor.Read(r);
            }
            int tetherCount = Math.Min((int)r.ReadByte(), kMaxTethers);
            if (mMgr.IsHost)
            {
                index = from.Index; // never trust the claimed index
                buffer[1] = index;
                var copy = new byte[length];
                Buffer.BlockCopy(buffer, 0, copy, 0, length);
                mMgr.BroadcastAll(copy, false, from);
            }
            if (index == mMgr.MyIndex)
            {
                return;
            }
            if (!mAvatars.TryGetValue(index, out Avatar a))
            {
                a = new Avatar { Index = index };
                mAvatars[index] = a;
            }
            a.Flags = flags;
            a.TargetPos = pos;
            a.TargetRot = rot;
            a.LastTime = Time.unscaledTime;
            a.Grapple = grapple;
            a.Stinger = stinger;
            a.StingerValid = stingerValid;
            if ((flags & kSplitShot) != 0)
            {
                a.Shot = shot;
                if (shotCounter != a.ShotCounter)
                {
                    a.ShotCounter = shotCounter;
                    a.ShotStart = Time.unscaledTime;
                }
            }
            a.TetherStarts.Clear();
            a.TetherEnds.Clear();
            for (int i = 0; i < tetherCount; i++)
            {
                a.TetherStarts.Add(Anchor.Read(r));
                a.TetherEnds.Add(Anchor.Read(r));
            }
            if (!a.HasPose)
            {
                a.Pos = pos;
                a.Rot = rot;
                a.HasPose = true;
            }
        }

        // ------------------------------------------------------------------ drawing

        private void UpdateAvatars(bool localInWorld)
        {
            float dt = Time.unscaledDeltaTime;
            float k = 1f - Mathf.Exp(-14f * dt);
            foreach (Avatar a in mAvatars.Values)
            {
                bool visible = localInWorld && (a.Flags & kInWorld) != 0 && Time.unscaledTime - a.LastTime < 3f;
                if (!visible)
                {
                    if (a.Root != null && a.Root.activeSelf)
                    {
                        a.Root.SetActive(false);
                    }
                    HideTools(a);
                    continue;
                }
                if (a.Root == null)
                {
                    BuildAvatar(a);
                }
                if (!a.Root.activeSelf)
                {
                    a.Root.SetActive(true);
                    a.Pos = a.TargetPos;
                    a.Rot = a.TargetRot;
                }
                a.Pos = Vector3.Lerp(a.Pos, a.TargetPos, k);
                a.Rot = Quaternion.Slerp(a.Rot, a.TargetRot, k);
                a.Root.transform.SetPositionAndRotation(a.Pos, a.Rot);
                try
                {
                    EnsureBody(a);
                }
                catch (Exception ex)
                {
                    CoopPlugin.Log.LogError("Avatar body error: " + ex);
                    a.NextBodyCheck = Time.unscaledTime + 5f;
                }
                try
                {
                    UpdateTools(a);
                }
                catch (Exception ex)
                {
                    CoopPlugin.Verbose("Tool visual error: " + ex.Message);
                }
            }
        }

        private static void HideTools(Avatar a)
        {
            a.GrappleRope?.Hide();
            a.StingerBeam?.Hide();
            a.CutBeam?.Hide();
            foreach (RopeVisual r in a.TetherRopes)
            {
                r.Hide();
            }
            a.StingerFx.Stop();
            a.CutFx.Stop();
        }

        private void UpdateTools(Avatar a)
        {
            Transform root = a.Root.transform;
            Vector3 muzzle = root.TransformPoint(a.Muzzle);
            Vector3 forward = root.forward;

            // Grapple rope
            if ((a.Flags & kGrappling) != 0 && a.Grapple.TryResolve(out Vector3 gp, out Vector3 gn))
            {
                a.GrappleRope.Show(muzzle, forward, gp, gn);
            }
            else
            {
                a.GrappleRope.Hide();
            }

            // Stinger beam + sparks
            if ((a.Flags & kStinger) != 0 && a.Stinger.TryResolve(out Vector3 sp, out Vector3 sn))
            {
                a.StingerBeam.Show(muzzle, sp);
                if (!a.StingerFx.Active && a.StingerValid)
                {
                    a.StingerFx.Start(VisualAssets.StingerHitFX, sp, sn);
                }
                a.StingerFx.Move(sp, sn);
            }
            else
            {
                a.StingerBeam.Hide();
                a.StingerFx.Stop();
            }

            // Splitsaw shot: a short beam flash and impact sparks
            float shotAge = Time.unscaledTime - a.ShotStart;
            if (shotAge < kShotDuration && a.Shot.TryResolve(out Vector3 cp, out Vector3 cn))
            {
                a.CutBeam.Show(muzzle, cp);
                if (a.LastShotCounter != a.ShotCounter)
                {
                    a.LastShotCounter = a.ShotCounter;
                    a.CutFx.Stop();
                    a.CutFx.Start(VisualAssets.CutImpactFX, cp, cn);
                }
                a.CutFx.Move(cp, cn);
            }
            else
            {
                a.CutBeam.Hide();
                if (a.CutFx.Active)
                {
                    a.CutFx.Stop();
                }
            }

            // Tethers
            int n = a.TetherStarts.Count;
            while (a.TetherRopes.Count < n)
            {
                a.TetherRopes.Add(new RopeVisual("CoopTether", VisualAssets.TetherLines.Count > 0 ? VisualAssets.TetherLines : VisualAssets.GrappleLines, ColorFor(a.Index), mRoot.transform));
            }
            for (int i = 0; i < a.TetherRopes.Count; i++)
            {
                if (i < n && a.TetherStarts[i].TryResolve(out Vector3 t0, out Vector3 n0) && a.TetherEnds[i].TryResolve(out Vector3 t1, out Vector3 n1))
                {
                    a.TetherRopes[i].Show(t0, n0, t1, n1);
                }
                else
                {
                    a.TetherRopes[i].Hide();
                }
            }
        }

        private void BuildAvatar(Avatar a)
        {
            if (mRoot == null)
            {
                mRoot = new GameObject("ShipbreakerCoop_Players");
                UnityEngine.Object.DontDestroyOnLoad(mRoot);
            }
            VisualAssets.Refresh();
            Color c = ColorFor(a.Index);
            var root = new GameObject("CoopPlayer_" + a.Index);
            root.transform.SetParent(mRoot.transform, false);
            a.Root = root;
            a.NextBodyCheck = 0f;

            a.GrappleRope = new RopeVisual("CoopGrapple", VisualAssets.GrappleLines, c, mRoot.transform);
            a.StingerBeam = new BeamVisual("CoopStinger", VisualAssets.StingerMaterial, VisualAssets.StingerStartWidth, VisualAssets.StingerEndWidth, c, mRoot.transform);
            a.CutBeam = new BeamVisual("CoopSplitsaw", VisualAssets.CutBeamMaterial, VisualAssets.CutBeamStartWidth, VisualAssets.CutBeamEndWidth, c, mRoot.transform);
            CoopPlugin.Log.LogInfo($"Created avatar for {mMgr.NameOf(a.Index)}.");
        }

        /// <summary>
        /// Gives the avatar the astronaut model, or the simple figure if the model is turned off or
        /// unavailable. Re-checked twice a second, so toggling the option takes effect right away.
        /// </summary>
        private static void EnsureBody(Avatar a)
        {
            bool wantModel = AvatarModel.Usable;
            if (a.Body != null && a.BodyIsShared == wantModel)
            {
                return;
            }
            // Also throttles retries after a failed attempt left the avatar without a body.
            if (Time.unscaledTime < a.NextBodyCheck)
            {
                return;
            }
            a.NextBodyCheck = Time.unscaledTime + 0.5f;
            if (wantModel)
            {
                GameObject model = AvatarModel.TryBuild(ColorFor(a.Index), a.Root.transform);
                if (model != null)
                {
                    DestroyBody(a);
                    a.Body = model;
                    a.BodyIsShared = true;
                    a.Muzzle = AvatarModel.Muzzle;
                    return;
                }
            }
            if (a.Body == null || a.BodyIsShared)
            {
                DestroyBody(a);
                a.Body = BuildFigure(a.Root, ColorFor(a.Index));
                a.BodyIsShared = false;
                a.Muzzle = kPrimitiveMuzzle;
            }
        }

        private static void DestroyBody(Avatar a)
        {
            if (a.Body == null)
            {
                return;
            }
            if (!a.BodyIsShared)
            {
                // The simple figure's materials are its own; a shared body's are cached elsewhere.
                var mats = new HashSet<Material>();
                foreach (Renderer r in a.Body.GetComponentsInChildren<Renderer>(true))
                {
                    if (r.sharedMaterial != null)
                    {
                        mats.Add(r.sharedMaterial);
                    }
                }
                foreach (Material m in mats)
                {
                    UnityEngine.Object.Destroy(m);
                }
            }
            UnityEngine.Object.Destroy(a.Body);
            a.Body = null;
        }

        /// <summary>The simple stand-in figure made of primitives.</summary>
        private static GameObject BuildFigure(GameObject root, Color c)
        {
            Material suit = AvatarMaterials.Make(c);
            Material dark = AvatarMaterials.Make(new Color(0.08f, 0.09f, 0.11f));
            var fig = new GameObject("Figure");
            try
            {
                fig.transform.SetParent(root.transform, false);
                Part(fig, PrimitiveType.Sphere, new Vector3(0f, -0.02f, 0f), new Vector3(0.48f, 0.48f, 0.48f), suit);
                Part(fig, PrimitiveType.Cube, new Vector3(0f, 0.0f, 0.2f), new Vector3(0.34f, 0.18f, 0.12f), dark);
                Part(fig, PrimitiveType.Capsule, new Vector3(0f, -0.72f, -0.02f), new Vector3(0.55f, 0.5f, 0.42f), suit);
                Part(fig, PrimitiveType.Cube, new Vector3(0f, -0.6f, -0.3f), new Vector3(0.48f, 0.55f, 0.24f), dark);
                Part(fig, PrimitiveType.Capsule, new Vector3(-0.15f, -1.32f, 0f), new Vector3(0.2f, 0.38f, 0.2f), suit);
                Part(fig, PrimitiveType.Capsule, new Vector3(0.15f, -1.32f, 0f), new Vector3(0.2f, 0.38f, 0.2f), suit);
                Part(fig, PrimitiveType.Capsule, new Vector3(-0.36f, -0.7f, 0.05f), new Vector3(0.16f, 0.32f, 0.16f), suit);
                Part(fig, PrimitiveType.Capsule, new Vector3(0.36f, -0.7f, 0.05f), new Vector3(0.16f, 0.32f, 0.16f), suit);
                Part(fig, PrimitiveType.Cube, new Vector3(0.18f, -0.28f, 0.28f), new Vector3(0.1f, 0.12f, 0.3f), dark);
                return fig;
            }
            catch (Exception)
            {
                UnityEngine.Object.Destroy(fig);
                if (suit != null)
                {
                    UnityEngine.Object.Destroy(suit);
                }
                if (dark != null)
                {
                    UnityEngine.Object.Destroy(dark);
                }
                throw;
            }
        }

        private static GameObject Part(GameObject parent, PrimitiveType type, Vector3 localPos, Vector3 scale, Material mat)
        {
            GameObject go = GameObject.CreatePrimitive(type);
            Collider col = go.GetComponent<Collider>();
            if (col != null)
            {
                UnityEngine.Object.Destroy(col);
            }
            go.transform.SetParent(parent.transform, false);
            go.transform.localPosition = localPos;
            go.transform.localScale = scale;
            Renderer r = go.GetComponent<Renderer>();
            if (r != null && mat != null)
            {
                r.sharedMaterial = mat;
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            }
            return go;
        }

        // ------------------------------------------------------------------ name tags

        public void DrawNameTags()
        {
            if (!CoopPlugin.ShowNameTags.Value || mAvatars.Count == 0)
            {
                return;
            }
            Camera cam = GameInfo.MainCamera;
            if (cam == null)
            {
                return;
            }
            if (mTagStyle == null)
            {
                mTagStyle = new GUIStyle(GUI.skin.label)
                {
                    alignment = TextAnchor.MiddleCenter,
                    fontSize = 15,
                    fontStyle = FontStyle.Bold
                };
            }
            foreach (Avatar a in mAvatars.Values)
            {
                if (a.Root == null || !a.Root.activeSelf)
                {
                    continue;
                }
                Vector3 head = a.Pos + a.Rot * new Vector3(0f, 0.45f, 0f);
                Vector3 sp = cam.WorldToScreenPoint(head);
                if (sp.z <= 0.1f)
                {
                    continue;
                }
                float dist = sp.z;
                string label = mMgr.NameOf(a.Index) + (dist > 15f ? $"  {dist:0}m" : string.Empty);
                var rect = new Rect(sp.x - 120f, Screen.height - sp.y - 14f, 240f, 28f);
                Color c = ColorFor(a.Index);
                mTagStyle.normal.textColor = new Color(0f, 0f, 0f, 0.85f);
                GUI.Label(new Rect(rect.x + 1.5f, rect.y + 1.5f, rect.width, rect.height), label, mTagStyle);
                mTagStyle.normal.textColor = c;
                GUI.Label(rect, label, mTagStyle);
            }
        }
    }

    /// <summary>Builds plain-colour materials that render in the game's HDRP pipeline.</summary>
    internal static class AvatarMaterials
    {
        private static readonly string[] kTextures =
        {
            "_BaseColorMap", "_MainTex", "_MaskMap", "_NormalMap", "_NormalMapOS", "_DetailMap", "_EmissiveColorMap",
            "_HeightMap", "_BentNormalMap", "_BentNormalMapOS", "_CoatMaskMap", "_SpecularColorMap", "_SubsurfaceMaskMap",
            "_ThicknessMap", "_TangentMap", "_TangentMapOS", "_AnisotropyMap", "_IridescenceThicknessMap",
            "_IridescenceMaskMap", "_TransmittanceColorMap"
        };

        private static Material sTemplate;
        private static float sNextSearch;

        /// <summary>True once a game material to copy has been found (looked for at most every 10 s).</summary>
        public static bool HasTemplate => GetTemplate() != null;

        public static Material Make(Color color)
        {
            return Make(color, 0.2f, 0.45f);
        }

        /// <summary>
        /// A copy of a suitable game material with every texture removed and a constant colour,
        /// metalness and smoothness. Works whether or not the copied material used a mask map
        /// (an empty mask map reads as white, so the remap ranges are pinned to the wanted values).
        /// </summary>
        public static Material Make(Color color, float metallic, float smoothness)
        {
            Material template = GetTemplate();
            Shader fallback = template == null ? (Shader.Find("HDRP/Lit") ?? Shader.Find("Standard")) : null;
            if (template == null && fallback == null)
            {
                return null; // the renderer's default material is used
            }
            Material m = template != null ? new Material(template) : new Material(fallback);
            foreach (string p in kTextures)
            {
                if (m.HasProperty(p))
                {
                    m.SetTexture(p, null);
                }
            }
            TrySetColor(m, "_EmissiveColor", Color.black);
            TrySetColor(m, "_EmissiveColorLDR", Color.black);
            TrySetColor(m, "_BaseColor", color);
            TrySetColor(m, "_UnlitColor", color);
            TrySetColor(m, "_Color", color);
            TrySetFloat(m, "_Metallic", metallic);
            TrySetFloat(m, "_MetallicRemapMin", metallic);
            TrySetFloat(m, "_MetallicRemapMax", metallic);
            TrySetFloat(m, "_Smoothness", smoothness);
            TrySetFloat(m, "_SmoothnessRemapMin", smoothness);
            TrySetFloat(m, "_SmoothnessRemapMax", smoothness);
            TrySetFloat(m, "_AORemapMin", 1f);
            TrySetFloat(m, "_AORemapMax", 1f);
            TrySetFloat(m, "_Glossiness", smoothness);
            return m;
        }

        /// <summary>
        /// Picks an opaque HDRP/Lit material the game is already rendering, preferring the plainest one
        /// (fewest shader features), so the shader variant we need exists in the build.
        /// </summary>
        private static Material GetTemplate()
        {
            if (sTemplate != null || Time.unscaledTime < sNextSearch)
            {
                return sTemplate;
            }
            sNextSearch = Time.unscaledTime + 10f; // if nothing suitable is loaded yet, look again later
            try
            {
                Material best = null;
                int bestScore = int.MinValue;
                var seen = new HashSet<Material>();
                foreach (MeshRenderer r in UnityEngine.Object.FindObjectsOfType<MeshRenderer>())
                {
                    foreach (Material sm in r.sharedMaterials)
                    {
                        if (sm == null || !seen.Add(sm))
                        {
                            continue;
                        }
                        int score = Score(sm);
                        if (score > bestScore)
                        {
                            bestScore = score;
                            best = sm;
                        }
                    }
                }
                if (best == null)
                {
                    foreach (Material sm in Resources.FindObjectsOfTypeAll<Material>())
                    {
                        int score = Score(sm);
                        if (score > bestScore)
                        {
                            bestScore = score;
                            best = sm;
                        }
                    }
                }
                if (best != null)
                {
                    sTemplate = new Material(best) { hideFlags = HideFlags.DontUnloadUnusedAsset };
                    foreach (string p in kTextures)
                    {
                        if (sTemplate.HasProperty(p))
                        {
                            sTemplate.SetTexture(p, null); // don't keep the game's textures alive
                        }
                    }
                    CoopPlugin.Log.LogInfo($"Avatar material: based on '{best.name}' [{string.Join(" ", best.shaderKeywords)}].");
                    return sTemplate;
                }
                CoopPlugin.Verbose("Avatar material: no suitable game material loaded yet.");
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogWarning("Avatar material search failed: " + ex.Message);
            }
            return sTemplate;
        }

        /// <summary>Higher is better; int.MinValue means unusable.</summary>
        private static int Score(Material m)
        {
            if (m == null || m.shader == null || m.shader.name != "HDRP/Lit")
            {
                return int.MinValue;
            }
            string n = (m.name ?? string.Empty).ToLowerInvariant();
            if (n.Contains("emissive") || n.Contains("glass") || n.Contains("decal") || n.Contains("light") || n.Contains("holo") ||
                n.Contains("screen") || n.Contains("coopastronaut") || n.Contains("hidden"))
            {
                return int.MinValue;
            }
            if (m.HasProperty("_SurfaceType") && m.GetFloat("_SurfaceType") > 0.5f)
            {
                return int.MinValue;
            }
            string[] keywords = m.shaderKeywords;
            if (Array.IndexOf(keywords, "_NORMALMAP") >= 0 && Array.IndexOf(keywords, "_NORMALMAP_TANGENT_SPACE") < 0)
            {
                return int.MinValue; // object-space normal map: an empty map would light it wrongly
            }
            int score = 0;
            foreach (string k in keywords)
            {
                if (k.StartsWith("_MATERIAL_FEATURE_", StringComparison.Ordinal) || k.StartsWith("_MAPPING_", StringComparison.Ordinal) ||
                    k.Contains("DISPLACEMENT") || k.Contains("TESSELLATION") || k == "_ALPHATEST_ON" || k == "_SURFACE_TYPE_TRANSPARENT" ||
                    k == "_DETAIL_MAP" || k == "_HEIGHTMAP" || k == "_VERTEX_WIND" || k == "_REQUIRE_UV2" || k == "_REQUIRE_UV3" ||
                    k == "_TRANSPARENT_WRITES_MOTION_VEC" || k == "_DOUBLESIDED_ON")
                {
                    return int.MinValue;
                }
                score -= 1;
            }
            return score;
        }

        private static void TrySetColor(Material m, string prop, Color c)
        {
            if (m.HasProperty(prop))
            {
                m.SetColor(prop, c);
            }
        }

        private static void TrySetFloat(Material m, string prop, float v)
        {
            if (m.HasProperty(prop))
            {
                m.SetFloat(prop, v);
            }
        }
    }
}
