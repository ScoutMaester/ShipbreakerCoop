using System;
using System.Collections.Generic;
using System.Reflection;
using BBI.Unity.Game;
using Carbon.Core.Unity;
using HarmonyLib;
using UnityEngine;
using UnityEngine.VFX;

namespace ShipbreakerCoop
{
    /// <summary>
    /// The game's own rope, beam and spark looks, borrowed from the local player's tools.
    /// Everything here is purely visual: no physics, colliders, ECS or audio.
    /// </summary>
    internal static class VisualAssets
    {
        public struct LineStyle
        {
            public Material Material;
            public float Width;
        }

        public static readonly List<LineStyle> GrappleLines = new List<LineStyle>();
        public static readonly List<LineStyle> TetherLines = new List<LineStyle>();
        public static Material CutBeamMaterial;
        public static float CutBeamStartWidth = 0.05f;
        public static float CutBeamEndWidth = 0.02f;
        public static FXElement CutImpactFX;
        public static Material StingerMaterial;
        public static float StingerStartWidth = 0.03f;
        public static float StingerEndWidth = 0.01f;
        public static FXElement StingerHitFX;
        public static Material FallbackMaterial;

        private static float sNextTry;
        private static bool sLoggedOnce;

        public static void Refresh()
        {
            if (Time.unscaledTime < sNextTry)
            {
                return;
            }
            sNextTry = Time.unscaledTime + 5f;
            try
            {
                if (GrappleLines.Count == 0)
                {
                    GrapplingHook hook = UnityEngine.Object.FindObjectOfType<GrapplingHook>();
                    if (hook != null)
                    {
                        var settings = AccessTools.Field(typeof(GrapplingHook), "m_GrappleUpgradesVFX")?.GetValue(hook) as GrappleUpgradesVFXSettings;
                        ReadLines(settings, GrappleLines);
                    }
                }
                if (TetherLines.Count == 0)
                {
                    TetherController tc = UnityEngine.Object.FindObjectOfType<TetherController>();
                    if (tc != null)
                    {
                        var asset = AccessTools.Field(typeof(TetherController), "m_TethersAsset")?.GetValue(tc) as TethersAsset;
                        Tether prefab = asset?.Data?.TetherPrefab;
                        if (prefab != null)
                        {
                            var settings = AccessTools.Field(typeof(Tether), "m_GrappleUpgradesVFX")?.GetValue(prefab) as GrappleUpgradesVFXSettings;
                            ReadLines(settings, TetherLines);
                        }
                    }
                }
                if (CutBeamMaterial == null)
                {
                    CuttingController cc = UnityEngine.Object.FindObjectOfType<CuttingController>();
                    ICutExecutionData data = cc?.ActiveCutData;
                    if (data != null)
                    {
                        CutBeamMaterial = data.CuttingBeamMaterial;
                        CutBeamStartWidth = data.CuttingBeamStartWidth;
                        CutBeamEndWidth = data.CuttingBeamEndWidth;
                        CutImpactFX = data.CuttingBeamImpactFX;
                    }
                }
                if (StingerMaterial == null)
                {
                    ScalpelController sc = UnityEngine.Object.FindObjectOfType<ScalpelController>();
                    IScalpelData data = sc?.Data;
                    if (data != null)
                    {
                        StingerMaterial = data.LineMaterial;
                        StingerStartWidth = data.LineStartWidth;
                        StingerEndWidth = data.LineEndWidth;
                        StingerHitFX = data.HitFX;
                    }
                }
                if (!sLoggedOnce && GrappleLines.Count > 0 && CutBeamMaterial != null && StingerMaterial != null)
                {
                    sLoggedOnce = true;
                    CoopPlugin.Log.LogInfo($"Tool visuals ready: {GrappleLines.Count} grapple line(s), {TetherLines.Count} tether line(s), cutter and stinger beams.");
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogWarning("Could not read the game's tool visuals: " + ex.Message);
            }
        }

        private static void ReadLines(GrappleUpgradesVFXSettings settings, List<LineStyle> into)
        {
            if (settings == null || settings.VFXUpgrades == null || settings.VFXUpgrades.Count == 0)
            {
                return;
            }
            GrappleVFXInstanceAsset level = settings.VFXUpgrades[0];
            if (level == null || level.Lines == null)
            {
                return;
            }
            foreach (GrappleLineSettingsAsset line in level.Lines)
            {
                if (line != null && line.ActiveMaterial != null)
                {
                    into.Add(new LineStyle { Material = line.ActiveMaterial, Width = line.LineWidth });
                }
            }
        }

        public static Material Fallback(Color c)
        {
            Material m = AvatarMaterials.Make(c);
            return m;
        }
    }

    /// <summary>A curved rope drawn with the game's grapple/tether line materials.</summary>
    internal sealed class RopeVisual
    {
        private const int kPoints = 24;
        private readonly GameObject mRoot;
        private readonly List<LineRenderer> mLines = new List<LineRenderer>();
        private readonly Vector3[] mPoints = new Vector3[kPoints];

        public RopeVisual(string name, List<VisualAssets.LineStyle> styles, Color fallbackColor, Transform parent)
        {
            mRoot = new GameObject(name);
            mRoot.transform.SetParent(parent, false);
            if (styles.Count == 0)
            {
                AddLine(VisualAssets.Fallback(fallbackColor), 0.03f);
            }
            else
            {
                foreach (VisualAssets.LineStyle s in styles)
                {
                    AddLine(s.Material, s.Width);
                }
            }
            mRoot.SetActive(false);
        }

        private void AddLine(Material mat, float width)
        {
            var go = new GameObject("Line");
            go.transform.SetParent(mRoot.transform, false);
            LineRenderer lr = go.AddComponent<LineRenderer>();
            lr.useWorldSpace = true;
            lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            lr.receiveShadows = false;
            lr.sharedMaterial = mat;
            lr.startWidth = width;
            lr.endWidth = width;
            lr.positionCount = kPoints;
            mLines.Add(lr);
        }

        public bool Visible => mRoot != null && mRoot.activeSelf;

        public void Hide()
        {
            if (mRoot != null && mRoot.activeSelf)
            {
                mRoot.SetActive(false);
            }
        }

        public void Show(Vector3 start, Vector3 startNormal, Vector3 end, Vector3 endNormal)
        {
            if (mRoot == null)
            {
                return;
            }
            if (!mRoot.activeSelf)
            {
                mRoot.SetActive(true);
            }
            float dist = Vector3.Distance(start, end);
            float bend = Mathf.Min(dist * 0.25f, 3f);
            Vector3 p0 = start;
            Vector3 p1 = start + startNormal.normalized * bend;
            Vector3 p2 = end + endNormal.normalized * bend;
            Vector3 p3 = end;
            for (int i = 0; i < kPoints; i++)
            {
                float t = i / (float)(kPoints - 1);
                float u = 1f - t;
                mPoints[i] = u * u * u * p0 + 3f * u * u * t * p1 + 3f * u * t * t * p2 + t * t * t * p3;
            }
            foreach (LineRenderer lr in mLines)
            {
                lr.SetPositions(mPoints);
            }
        }

        public void Destroy()
        {
            if (mRoot != null)
            {
                UnityEngine.Object.Destroy(mRoot);
            }
        }
    }

    /// <summary>A straight beam (splitsaw or stinger) with the game's beam material.</summary>
    internal sealed class BeamVisual
    {
        private readonly GameObject mRoot;
        private readonly LineRenderer mLine;

        public BeamVisual(string name, Material mat, float startWidth, float endWidth, Color fallbackColor, Transform parent)
        {
            mRoot = new GameObject(name);
            mRoot.transform.SetParent(parent, false);
            mLine = mRoot.AddComponent<LineRenderer>();
            mLine.useWorldSpace = true;
            mLine.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mLine.receiveShadows = false;
            mLine.sharedMaterial = mat != null ? mat : VisualAssets.Fallback(fallbackColor);
            mLine.startWidth = startWidth;
            mLine.endWidth = endWidth;
            mLine.positionCount = 2;
            mRoot.SetActive(false);
        }

        public void Hide()
        {
            if (mRoot != null && mRoot.activeSelf)
            {
                mRoot.SetActive(false);
            }
        }

        public void Show(Vector3 from, Vector3 to)
        {
            if (mRoot == null)
            {
                return;
            }
            if (!mRoot.activeSelf)
            {
                mRoot.SetActive(true);
            }
            mLine.SetPosition(0, from);
            mLine.SetPosition(1, to);
        }

        public void Destroy()
        {
            if (mRoot != null)
            {
                UnityEngine.Object.Destroy(mRoot);
            }
        }
    }

    /// <summary>A looping game effect (sparks/glow) spawned from the game's effect pool.</summary>
    internal sealed class FxHandle
    {
        private FXElement mFx;
        private VisualEffect mVe;
        private Light mLight;

        public bool Active => mFx != null;

        public void Start(FXElement prefab, Vector3 pos, Vector3 normal)
        {
            if (mFx != null || prefab == null || GameSession.SpawnPoolManager == null)
            {
                return;
            }
            try
            {
                mFx = GameSession.SpawnPoolManager.SpawnObject(prefab, pos, Rot(normal));
                if (mFx == null)
                {
                    return;
                }
                mVe = mFx.GetComponentInChildren<VisualEffect>();
                if (mVe != null)
                {
                    mVe.SendEvent("Start");
                }
                mLight = mFx.GetComponentInChildren<Light>();
                if (mLight != null)
                {
                    mLight.enabled = true;
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Verbose("Effect spawn failed: " + ex.Message);
                mFx = null;
            }
        }

        public void Move(Vector3 pos, Vector3 normal)
        {
            if (mFx != null)
            {
                mFx.transform.SetPositionAndRotation(pos, Rot(normal));
            }
        }

        public void Stop()
        {
            try
            {
                if (mVe != null)
                {
                    mVe.SendEvent("Stop");
                }
                if (mLight != null)
                {
                    mLight.enabled = false;
                }
                if (mFx != null)
                {
                    mFx.DetachElement();
                }
            }
            catch (Exception)
            {
            }
            mFx = null;
            mVe = null;
            mLight = null;
        }

        private static Quaternion Rot(Vector3 normal)
        {
            return normal.sqrMagnitude > 1e-6f ? Quaternion.LookRotation(normal) : Quaternion.identity;
        }
    }
}
