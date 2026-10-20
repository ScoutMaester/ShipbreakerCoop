using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;

namespace ShipbreakerCoop
{
    /// <summary>
    /// The astronaut that represents other players. The mesh is embedded in the mod (see
    /// AvatarData) and coloured with plain materials: white suit, dark visor, and accents in each
    /// player's colour. Falls back to the simple figure if anything goes wrong.
    /// </summary>
    internal static class AvatarModel
    {
        private enum LoadState
        {
            NotLoaded,
            Ready,
            Failed
        }

        private struct SlotLook
        {
            public Color Color;
            public float Metallic;
            public float Smoothness;

            public SlotLook(float r, float g, float b, float metallic, float smoothness)
            {
                Color = new Color(r, g, b, 1f);
                Metallic = metallic;
                Smoothness = smoothness;
            }
        }

        private static readonly SlotLook[] kLooks =
        {
            new SlotLook(0.05f, 0.07f, 0.11f, 0.5f, 0.92f),  // visor
            new SlotLook(0.60f, 0.62f, 0.66f, 0.85f, 0.65f), // visor ring
            new SlotLook(0.86f, 0.86f, 0.84f, 0.0f, 0.35f),  // suit
            new SlotLook(1f, 1f, 1f, 0.1f, 0.45f),           // accents (player colour)
            new SlotLook(0.18f, 0.18f, 0.20f, 0.3f, 0.40f),  // cuffs
            new SlotLook(0.30f, 0.30f, 0.32f, 0.1f, 0.30f),  // hoses
        };

        private static LoadState sState;
        private static Mesh sMesh;
        private static Material[] sShared;
        private static Vector3 sMuzzle;
        private static string sStatus = "not loaded yet";
        private static readonly Dictionary<int, Material> sAccents = new Dictionary<int, Material>();

        public static bool Wanted => CoopPlugin.UseAstronautModel == null || CoopPlugin.UseAstronautModel.Value;

        /// <summary>Wanted and not known to be broken.</summary>
        public static bool Usable => Wanted && sState != LoadState.Failed;

        public static Vector3 Muzzle => sMuzzle;

        public static string Status => Wanted ? sStatus : "off";

        /// <summary>Creates an astronaut under parent in the given colour, or returns null (use the simple figure).</summary>
        public static GameObject TryBuild(Color color, Transform parent)
        {
            if (!Usable)
            {
                return null;
            }
            try
            {
                if (!AvatarMaterials.HasTemplate)
                {
                    return null; // no game material to copy yet; try again shortly
                }
                if (sState == LoadState.NotLoaded)
                {
                    Load();
                }
                if (sState != LoadState.Ready)
                {
                    return null;
                }
                if (sMesh == null)
                {
                    Fail("the model was unloaded");
                    return null;
                }
                int key = (Mathf.RoundToInt(color.r * 255f) << 16) | (Mathf.RoundToInt(color.g * 255f) << 8) | Mathf.RoundToInt(color.b * 255f);
                if (!sAccents.TryGetValue(key, out Material accent) || accent == null)
                {
                    accent = MakeMaterial("CoopAstronaut_Accent_" + key.ToString("X6"), new SlotLook(color.r, color.g, color.b, kLooks[AvatarData.SlotAccent].Metallic, kLooks[AvatarData.SlotAccent].Smoothness));
                    sAccents[key] = accent;
                }
                var mats = new Material[sShared.Length];
                for (int i = 0; i < mats.Length; i++)
                {
                    mats[i] = i == AvatarData.SlotAccent ? accent : sShared[i];
                }
                var go = new GameObject("CoopAstronaut");
                go.transform.SetParent(parent, false);
                go.AddComponent<MeshFilter>().sharedMesh = sMesh;
                MeshRenderer mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterials = mats;
                mr.shadowCastingMode = ShadowCastingMode.On;
                mr.receiveShadows = true;
                return go;
            }
            catch (Exception ex)
            {
                Fail("couldn't create the astronaut: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// The packed model ships as a data file next to the DLL (AstronautModel.bin), so the DLL itself contains
        /// only code built from the published source. Without the file, players are drawn as simple figures.
        /// </summary>
        private static byte[] ReadModelFile()
        {
            string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? ".";
            string path = Path.Combine(dir, AvatarData.FileName);
            if (!File.Exists(path))
            {
                Fail("the astronaut model file (" + AvatarData.FileName + ") isn't next to the mod's DLL");
                return null;
            }
            var info = new FileInfo(path);
            if (info.Length < 8 || info.Length > 8 * 1024 * 1024)
            {
                Fail("the astronaut model file has the wrong size");
                return null;
            }
            return File.ReadAllBytes(path);
        }

        private static void Load()
        {
            byte[] blob = ReadModelFile();
            if (blob == null)
            {
                return;
            }
            AvatarData d = AvatarData.Decode(blob);

            int nv = d.VertexCount;
            var verts = new Vector3[nv];
            var normals = new Vector3[nv];
            for (int i = 0; i < nv; i++)
            {
                verts[i] = new Vector3(d.Positions[i * 3], d.Positions[i * 3 + 1], d.Positions[i * 3 + 2]);
                normals[i] = new Vector3(d.Normals[i * 3], d.Normals[i * 3 + 1], d.Normals[i * 3 + 2]);
            }
            var mesh = new Mesh
            {
                name = "CoopAstronaut",
                hideFlags = HideFlags.DontUnloadUnusedAsset,
                indexFormat = nv > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16
            };
            mesh.vertices = verts;
            mesh.normals = normals;
            mesh.subMeshCount = d.Triangles.Length;
            for (int s = 0; s < d.Triangles.Length; s++)
            {
                mesh.SetTriangles(d.Triangles[s], s, false);
            }
            mesh.RecalculateBounds();
            mesh.UploadMeshData(true);

            var shared = new Material[d.Triangles.Length];
            for (int i = 0; i < shared.Length; i++)
            {
                if (i != AvatarData.SlotAccent)
                {
                    SlotLook look = i < kLooks.Length ? kLooks[i] : kLooks[AvatarData.SlotSuit];
                    shared[i] = MakeMaterial("CoopAstronaut_" + i, look);
                }
            }
            sMesh = mesh;
            sShared = shared;
            sMuzzle = new Vector3(d.Muzzle[0], d.Muzzle[1], d.Muzzle[2]);
            sState = LoadState.Ready;
            sStatus = "ready";
            CoopPlugin.Log.LogInfo($"Astronaut model ready ({nv} vertices).");
        }

        private static Material MakeMaterial(string name, SlotLook look)
        {
            Material m = AvatarMaterials.Make(look.Color, look.Metallic, look.Smoothness);
            if (m == null)
            {
                throw new InvalidOperationException("no material to copy");
            }
            m.name = name;
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }

        private static void Fail(string why)
        {
            sState = LoadState.Failed;
            sStatus = why + "; simple figures are used";
            CoopPlugin.Log.LogWarning("Astronaut model: " + why + ". Using simple player figures.");
        }
    }
}
