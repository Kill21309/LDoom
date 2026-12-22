using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>
    /// Builds the shot effects of the VR build as prefabs of plain quads: the
    /// puff a bullet knocks off a wall, and the shells and blasts of the rocket
    /// launcher, the plasma gun and the BFG.
    ///
    /// The window build draws these with <c>DoomEffects</c>, a C# component of
    /// this project that does not run on the device. Here each animation is a
    /// prefab whose children are its frames, one billboard quad per frame,
    /// already sized and offset the way <c>DoomEffects.ApplyFrame</c> would do
    /// it at runtime. The Lua script clones a prefab, parents it to the level
    /// and switches frames on and off.
    ///
    /// The frames are the materials <see cref="EffectBaker"/> bakes, so running
    /// this after Doom/Bake All needs nothing else.
    /// </summary>
    public static class VrFxBuilder
    {
        /// <summary>Prefab names the Lua script instantiates by.</summary>
        public const string Puff = "DoomFxPuff";
        public const string Rocket = "DoomFxRocket";
        public const string RocketBoom = "DoomFxRocketBoom";
        public const string Plasma = "DoomFxPlasma";
        public const string PlasmaBurst = "DoomFxPlasmaBurst";
        public const string Bfg = "DoomFxBfg";
        public const string Imp = "DoomFxImp";
        public const string ImpBoom = "DoomFxImpBoom";
        /// <summary>The remote player of a deathmatch (one standing frame).</summary>
        public const string DmPawn = "DoomDmPawn";

        public static readonly string[] PrefabNames =
            { Puff, Rocket, RocketBoom, Plasma, PlasmaBurst, Bfg, Imp, ImpBoom, DmPawn };

        /// <summary>One texture pixel in metres: a sprite is one map unit a pixel.</summary>
        private const float MetresPerUnit = 1f / 32f;

        [MenuItem("Doom/VR/Bake VR Effects", false, 31)]
        public static void BakeMenu()
        {
            Debug.Log("[VrFx] " + Build(HudBuilder.DefaultWadPath, HudBuilder.DefaultWadKey));
        }

        public static string Build(string wadPath, string wadKey)
        {
            if (!File.Exists(wadPath))
                throw new FileNotFoundException("WAD not found: " + wadPath);

            var shader = Shader.Find(MapBaker.ShaderName);
            if (shader == null)
                throw new InvalidOperationException(
                    "Shader '" + MapBaker.ShaderName + "' not found; run a map bake first");

            var gfx = new DoomGraphics(new WadFile(wadPath));
            var baked = EffectBaker.Bake(gfx, wadKey, shader);

            EnsureFolder(MapBaker.GeneratedRoot + "/App");
            int frames = 0;
            frames += Make(Puff, baked.Quad, baked.Puff);
            frames += Make(Rocket, baked.Quad, baked.Rocket);
            frames += Make(RocketBoom, baked.Quad, baked.RocketBoom);
            frames += Make(Plasma, baked.Quad, baked.PlasmaBall);
            // The BFG's blast is the plasma burst at twice the size, so it has
            // no prefab of its own; the script scales the burst up.
            frames += Make(PlasmaBurst, baked.Quad, baked.PlasmaBurst);
            frames += Make(Bfg, baked.Quad, baked.BfgBall);
            frames += Make(Imp, baked.Quad, baked.ImpBall);
            frames += Make(ImpBoom, baked.Quad, baked.ImpBoom);
            frames += MakeDmPawn(gfx, baked.Quad, shader, wadKey);
            AssetDatabase.SaveAssets();

            return PrefabNames.Length + " prefabs, " + frames + " frames";
        }

        /// <summary>One prefab: a root whose children are the frames, first one lit.</summary>
        private static int Make(string name, Mesh quad, Material[] frames)
        {
            if (frames == null || frames.Length == 0)
            {
                Debug.LogWarning("[VrFx] no frames for " + name + "; the effect will not show");
                return 0;
            }

            var root = new GameObject(name);
            try
            {
                for (int i = 0; i < frames.Length; i++)
                {
                    var material = frames[i];
                    var texture = material != null ? material.mainTexture : null;
                    float width = (texture != null ? texture.width : 16) * MetresPerUnit;
                    float height = (texture != null ? texture.height : 16) * MetresPerUnit;

                    var go = new GameObject("f" + i);
                    go.transform.SetParent(root.transform, false);
                    // The quad stands on its origin, so half a sprite is taken
                    // off to put the middle of the picture on the root.
                    go.transform.localPosition = new Vector3(0f, -height * 0.5f, 0f);
                    go.transform.localScale = new Vector3(width, height, width);

                    go.AddComponent<MeshFilter>().sharedMesh = quad;
                    var renderer = go.AddComponent<MeshRenderer>();
                    renderer.sharedMaterial = material;
                    renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    renderer.receiveShadows = false;
                    renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
                    renderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;

                    go.SetActive(i == 0);
                }

                string path = MapBaker.GeneratedRoot + "/App/" + name + ".prefab";
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, path);
                if (prefab == null) throw new InvalidOperationException("Failed to save " + path);
                return frames.Length;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        /// <summary>
        /// The remote player in a deathmatch: a single billboard quad of the
        /// Doomguy standing frame, feet on the root's origin. The script clones
        /// it per peer, parents it to the level and turns it to face the local
        /// player, the way monster billboards are turned.
        /// </summary>
        private static int MakeDmPawn(DoomGraphics gfx, Mesh quad, Shader shader, string wadKey)
        {
            var source = gfx.GetGraphic("PLAYA1");
            if (source == null)
            {
                Debug.LogWarning("[VrFx] no PLAYA1 lump; DM pawns will not show");
                return 0;
            }
            string texFolder = MapBaker.GeneratedRoot + "/Textures/" + wadKey;
            EnsureFolder(texFolder);
            var tex = HudBuilder.ImportTexture(source, "PLAYA1", texFolder);
            if (tex == null) return 0;

            string matPath = texFolder + "/PLAYA1_dm.mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
            if (mat == null)
            {
                mat = new Material(shader) { mainTexture = tex };
                AssetDatabase.CreateAsset(mat, matPath);
            }
            else
            {
                mat.mainTexture = tex;
                EditorUtility.SetDirty(mat);
            }

            var root = new GameObject(DmPawn);
            try
            {
                float width = tex.width * MetresPerUnit;
                float height = tex.height * MetresPerUnit;
                var go = new GameObject("body");
                go.transform.SetParent(root.transform, false);
                // PLAYA1's origin sits at its bottom edge, so the quad centre is
                // half a sprite above the feet and centred sideways.
                go.transform.localPosition = new Vector3(0f, height * 0.5f, 0f);
                go.transform.localScale = new Vector3(width, height, width);
                go.AddComponent<MeshFilter>().sharedMesh = quad;
                var renderer = go.AddComponent<MeshRenderer>();
                renderer.sharedMaterial = mat;
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                renderer.receiveShadows = false;
                renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
                renderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;

                string path = MapBaker.GeneratedRoot + "/App/" + DmPawn + ".prefab";
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, path);
                if (prefab == null) throw new InvalidOperationException("Failed to save " + path);
                return 1;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        private static void EnsureFolder(string assetPath)
        {
            if (AssetDatabase.IsValidFolder(assetPath)) return;
            string parent = Path.GetDirectoryName(assetPath).Replace('\\', '/');
            string leaf = Path.GetFileName(assetPath);
            if (!AssetDatabase.IsValidFolder(parent)) EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, leaf);
        }
    }
}