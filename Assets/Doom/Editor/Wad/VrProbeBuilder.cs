using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;
using ETMR.AppSDK;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>
    /// Builds the VR probe: a scene-mode package whose only job is to show what
    /// the platform does with a level outside a window (see Lua/vrprobe.lua).
    ///
    /// It is a separate app from the game. The entry prefab is a bare root
    /// carrying the probe script, and the level the script loads is the same
    /// DoomWorld prefab the window build ships, so nothing here has to be baked
    /// again. Run Doom/Bake All and WindowPrefabBuilder.BuildApp first; this
    /// reads their output and changes none of it.
    /// </summary>
    public static class VrProbeBuilder
    {
        public const string ProbeName = "DoomVrProbe";
        public const string IosAppId = "com.kill21309.doom_vr_ios";

        private const string LuaPath = "Assets/Doom/Lua/vrprobe.lua";
        private const string BundleAssetName = "bundle";

        [MenuItem("Doom/VR/Build Probe Package (iOS)")]
        public static void BuildIosMenu()
        {
            Debug.Log("[VrProbe] " + Pack(@"EtmrApps/build", IosAppId, BuildTarget.iOS));
        }

        /// <summary>Builds the entry prefab: a root with the probe script on it.</summary>
        public static string BuildPrefab()
        {
            var lua = AssetDatabase.LoadAssetAtPath<TextAsset>(LuaPath);
            if (lua == null)
                throw new FileNotFoundException(
                    LuaPath + " is not imported as a TextAsset. Refresh the asset database.");

            string path = MapBaker.GeneratedRoot + "/App/" + ProbeName + ".prefab";

            var root = new GameObject(ProbeName);
            try
            {
                var lb = root.AddComponent<LuaBehaviour>();
                lb.luaScript = lua;
                lb.luaScriptName = "vrprobe";
                lb.id = "vrprobe";
                lb.callUpdate = true;
                lb.injections = new List<Injection>();

                var prefab = PrefabUtility.SaveAsPrefabAsset(root, path);
                if (prefab == null) throw new InvalidOperationException("Failed to save " + path);
                return path;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        /// <summary>
        /// Packs the probe for one platform into outputRoot/appId. The bundle
        /// holds the probe prefab and DoomWorld, which the script instantiates
        /// by name.
        /// </summary>
        public static string Pack(string outputRoot, string appId, BuildTarget buildTarget)
        {
            string probePrefab = BuildPrefab();
            string worldPrefab = MapBaker.GeneratedRoot + "/App/" +
                                 WindowPrefabBuilder.MainWorldName + ".prefab";
            if (AssetDatabase.LoadAssetAtPath<GameObject>(worldPrefab) == null)
                throw new FileNotFoundException(
                    "Prefab missing: " + worldPrefab + ". Run WindowPrefabBuilder.BuildApp first.");

            string appDir = Path.Combine(outputRoot, appId);
            Directory.CreateDirectory(appDir);

            // The status bar prefab rides along only so the script can ask the
            // device whether the project's own components survive there.
            var assets = new List<string> { probePrefab, worldPrefab };
            string hudPrefab = MapBaker.GeneratedRoot + "/App/DoomHud.prefab";
            if (AssetDatabase.LoadAssetAtPath<GameObject>(hudPrefab) != null)
                assets.Add(hudPrefab);

            var build = new AssetBundleBuild
            {
                assetBundleName = BundleAssetName,
                assetNames = assets.ToArray()
            };

            string tmp = FileUtil.GetUniqueTempPathInProject();
            Directory.CreateDirectory(tmp);
            try
            {
                var manifest = BuildPipeline.BuildAssetBundles(
                    tmp, new[] { build },
                    BuildAssetBundleOptions.ChunkBasedCompression,
                    buildTarget);
                if (manifest == null)
                    throw new InvalidOperationException("BuildAssetBundles returned null");

                string srcBundle = Path.Combine(tmp, BundleAssetName);
                if (!File.Exists(srcBundle))
                    throw new FileNotFoundException("Bundle not produced at " + srcBundle);
                File.Copy(srcBundle, Path.Combine(appDir, "bundle"), true);
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }

            File.Copy(LuaPath, Path.Combine(appDir, "vrprobe.lua"), true);
            File.WriteAllText(Path.Combine(appDir, "app.json"), BuildManifest(appId, buildTarget));

            long bundleBytes = new FileInfo(Path.Combine(appDir, "bundle")).Length;
            return appDir + "|" + bundleBytes;
        }

        private static string BuildManifest(string appId, BuildTarget buildTarget)
        {
            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine("  \"id\": \"" + appId + "\",");
            sb.AppendLine("  \"name\": \"Doom VR probe\",");
            sb.AppendLine("  \"version\": \"0.0.1\",");
            sb.AppendLine("  \"author\": \"DoomETMR\",");
            sb.AppendLine("  \"description\": \"Scene-mode probe: Freedoom E1M1 around the head pose. Gamepad required.\",");
            sb.AppendLine("  \"type\": \"bundle\",");
            sb.AppendLine("  \"display\": \"scene\",");
            sb.AppendLine("  \"entry\": \"\",");
            sb.AppendLine("  \"entryPrefab\": \"" + ProbeName + "\",");
            sb.AppendLine("  \"minApiVersion\": 2,");
            // ui: the status panel. scene: moving the level and gluing the panel
            // to the head. input: the head pose. unsafe_execution: reading
            // CS.UnityEngine.Input for the gamepad.
            sb.AppendLine("  \"permissions\": [\"ui\", \"scene\", \"input\", \"unsafe_execution\"],");
            sb.AppendLine("  \"sdkVersion\": \"0.1.0\",");
            sb.AppendLine("  \"unityVersion\": \"" + Application.unityVersion + "\",");
            sb.AppendLine("  \"buildTarget\": \"" + buildTarget + "\"");
            sb.AppendLine("}");
            return sb.ToString();
        }
    }
}
