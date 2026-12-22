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
    /// Builds the VR package: the real game (Lua/doom.lua) run in display
    /// "scene", with the level drawn around the head instead of inside a window.
    ///
    /// The entry prefab is a bare root carrying the game script and the baked
    /// level data; the level worlds are the same DoomWorld prefabs the window
    /// build ships, plus the status bar and weapon quads from VrHudBuilder. The
    /// menu and the shot effects are C# components that do not run on the
    /// device, and their VR replacements are still to be built. Run
    /// Doom/Bake All, WindowPrefabBuilder.BuildApp and Doom/VR/Bake VR HUD
    /// first; this reads their output and changes none of it.
    /// </summary>
    public static class VrAppBuilder
    {
        public const string EntryName = "DoomVr";
        public const string IosAppId = "com.kill21309.doomvr_ios";
        public const string AndroidAppId = "com.kill21309.doomvr";

        private const string LuaPath = "Assets/Doom/Lua/doom.lua";
        private const string BundleAssetName = "bundle";

        [MenuItem("Doom/VR/Build Game Package (iOS)")]
        public static void BuildIosMenu()
        {
            Debug.Log("[VrApp] " + Pack(@"EtmrApps/build", IosAppId, BuildTarget.iOS));
        }

        [MenuItem("Doom/VR/Build Game Package (Android)")]
        public static void BuildAndroidMenu()
        {
            Debug.Log("[VrApp] " + Pack(@"EtmrApps/build", AndroidAppId, BuildTarget.Android));
        }

        /// <summary>Builds the entry prefab: the game script and the level data it is handed.</summary>
        public static string BuildPrefab()
        {
            var lua = AssetDatabase.LoadAssetAtPath<TextAsset>(LuaPath);
            if (lua == null)
                throw new FileNotFoundException(
                    LuaPath + " is not imported as a TextAsset. Refresh the asset database.");

            var injections = new List<Injection>();
            AddLevelData(injections, HudBuilder.DefaultWadKey,
                WindowPrefabBuilder.MainLevelDataInjection, true);
            AddLevelData(injections, TestMapBuilder.WadKey,
                WindowPrefabBuilder.TestLevelDataInjection, false);

            // The runtime WAD loader: Lua modules the script loads by name.
            foreach (string module in new[] { "rtwad", "rtgfx", "rtlevel", "rtbuild" })
            {
                string modulePath = "Assets/Doom/Lua/rt/" + module + ".lua";
                var text = AssetDatabase.LoadAssetAtPath<TextAsset>(modulePath);
                if (text == null)
                    throw new FileNotFoundException(modulePath + " is not imported as a TextAsset.");
                injections.Add(new Injection { name = "rt_" + module.Substring(2), value = text });
            }

            string path = MapBaker.GeneratedRoot + "/App/" + EntryName + ".prefab";

            var root = new GameObject(EntryName);
            try
            {
                var lb = root.AddComponent<LuaBehaviour>();
                lb.luaScript = lua;
                lb.luaScriptName = "doom";
                // The id the rest of the project finds the game by.
                lb.id = "doom";
                lb.callUpdate = true;
                lb.injections = injections;

                var prefab = PrefabUtility.SaveAsPrefabAsset(root, path);
                if (prefab == null) throw new InvalidOperationException("Failed to save " + path);
                return path;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        private static void AddLevelData(
            List<Injection> injections, string wadKey, string name, bool required)
        {
            var data = AssetDatabase.LoadAssetAtPath<TextAsset>(MapBaker.LevelLuaPath(wadKey));
            if (data == null)
            {
                if (required)
                    throw new FileNotFoundException(
                        MapBaker.LevelLuaPath(wadKey) + " missing. Run Doom/Bake All first.");
                Debug.LogWarning("[VrApp] skipping optional level data " + wadKey);
                return;
            }
            injections.Add(new Injection { name = name, value = data });
        }

        /// <summary>
        /// Packs the game for one platform into outputRoot/appId. The bundle
        /// holds the entry prefab and every level world the script can start.
        /// </summary>
        public static string Pack(string outputRoot, string appId, BuildTarget buildTarget)
        {
            string entryPrefab = BuildPrefab();

            var assets = new List<string> { entryPrefab };
            string mainWorld = MapBaker.GeneratedRoot + "/App/" +
                               WindowPrefabBuilder.MainWorldName + ".prefab";
            if (AssetDatabase.LoadAssetAtPath<GameObject>(mainWorld) == null)
                throw new FileNotFoundException(
                    "Prefab missing: " + mainWorld + ". Run WindowPrefabBuilder.BuildApp first.");
            assets.Add(mainWorld);

            string testWorld = MapBaker.GeneratedRoot + "/App/" +
                               WindowPrefabBuilder.TestWorldName + ".prefab";
            if (AssetDatabase.LoadAssetAtPath<GameObject>(testWorld) != null)
                assets.Add(testWorld);

            // The status bar and the weapon in hand, as quads (VrHudBuilder).
            string hudPrefab = MapBaker.GeneratedRoot + "/App/" + VrHudBuilder.HudName + ".prefab";
            if (AssetDatabase.LoadAssetAtPath<GameObject>(hudPrefab) != null)
                assets.Add(hudPrefab);
            else
                Debug.LogWarning("[VrApp] no " + hudPrefab + "; run Doom/VR/Bake VR HUD. The package will have no status bar.");

            // The menu, as quads (VrHudBuilder builds it with the status bar).
            string menuPrefab = MapBaker.GeneratedRoot + "/App/" + VrHudBuilder.MenuName + ".prefab";
            if (AssetDatabase.LoadAssetAtPath<GameObject>(menuPrefab) != null)
                assets.Add(menuPrefab);
            else
                Debug.LogWarning("[VrApp] no " + menuPrefab + "; run Doom/VR/Bake VR HUD. The package will have no menu.");

            // Doom's font as quads, for the lists written at runtime, and the two
            // materials a level read from a WAD is painted with.
            foreach (string extra in new[] { VrHudBuilder.FontName, RtTemplateBuilder.PrefabName })
            {
                string extraPrefab = MapBaker.GeneratedRoot + "/App/" + extra + ".prefab";
                if (AssetDatabase.LoadAssetAtPath<GameObject>(extraPrefab) != null)
                    assets.Add(extraPrefab);
                else
                    Debug.LogWarning("[VrApp] no " + extraPrefab + "; custom WADs will not load.");
            }

            // The shot effects, as frames on quads (VrFxBuilder).
            foreach (string fx in VrFxBuilder.PrefabNames)
            {
                string fxPrefab = MapBaker.GeneratedRoot + "/App/" + fx + ".prefab";
                if (AssetDatabase.LoadAssetAtPath<GameObject>(fxPrefab) != null)
                    assets.Add(fxPrefab);
                else
                    Debug.LogWarning("[VrApp] no " + fxPrefab + "; run Doom/VR/Bake VR Effects.");
            }

            string appDir = Path.Combine(outputRoot, appId);
            Directory.CreateDirectory(appDir);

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

            File.Copy(LuaPath, Path.Combine(appDir, "doom.lua"), true);
            File.WriteAllText(Path.Combine(appDir, "app.json"), BuildManifest(appId, buildTarget));

            // The sound effects, as WAV files beside the bundle.
            string sounds = SoundBaker.Export(HudBuilder.DefaultWadPath, Path.Combine(appDir, "sounds"));

            long bundleBytes = new FileInfo(Path.Combine(appDir, "bundle")).Length;
            return appDir + "|" + bundleBytes + "|" + sounds;
        }

        private static string BuildManifest(string appId, BuildTarget buildTarget)
        {
            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine("  \"id\": \"" + appId + "\",");
            sb.AppendLine("  \"name\": \"Doom VR\",");
            sb.AppendLine("  \"version\": \"0.3.0\",");
            sb.AppendLine("  \"author\": \"DoomETMR\",");
            sb.AppendLine("  \"description\": \"Freedoom Phase 1 around your head. Gamepad required.\",");
            sb.AppendLine("  \"type\": \"bundle\",");
            sb.AppendLine("  \"display\": \"scene\",");
            sb.AppendLine("  \"entry\": \"\",");
            sb.AppendLine("  \"entryPrefab\": \"" + EntryName + "\",");
            sb.AppendLine("  \"minApiVersion\": 2,");
            // scene: moving the level. input: the head pose. audio: the sounds.
            // unsafe_execution: reading CS.UnityEngine.Input for the gamepad.
            sb.AppendLine("  \"permissions\": [\"scene\", \"input\", \"audio\", \"unsafe_execution\"],");
            sb.AppendLine("  \"sdkVersion\": \"0.1.0\",");
            sb.AppendLine("  \"unityVersion\": \"" + Application.unityVersion + "\",");
            sb.AppendLine("  \"buildTarget\": \"" + buildTarget + "\"");
            sb.AppendLine("}");
            return sb.ToString();
        }
    }
}
