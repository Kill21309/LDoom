using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>
    /// Packages the app the way the platform expects: one AssetBundle named
    /// "bundle", an app.json manifest, and any loose Lua files beside them.
    ///
    /// This does the same job as the SDK's EtmrBundleBuilder window but from
    /// code, so a bake and a package can run in one step. It also writes the
    /// permissions the SDK window cannot set — that window only offers network,
    /// unsafe_execution and multiplayer, while this app also needs ui and scene.
    /// </summary>
    public static class AppPackager
    {
        private const string BundleAssetName = "bundle";

        public static string Pack(string outputRoot, string appId)
        {
            return Pack(outputRoot, appId, EditorUserBuildSettings.activeBuildTarget);
        }

        /// <summary>
        /// Same as <see cref="Pack(string, string)"/> but for an explicit build
        /// target. A bundle carries the target's texture and shader variants, so
        /// a platform's package has to be built for that platform. Passing the
        /// target here builds it even while another target is active, which lets
        /// one editor session produce the whole set of packages — Android and
        /// iOS side by side — without switching platforms back and forth.
        /// </summary>
        public static string Pack(string outputRoot, string appId, BuildTarget buildTarget)
        {
            string appDir = Path.Combine(outputRoot, appId);
            Directory.CreateDirectory(appDir);

            string windowPrefab = MapBaker.GeneratedRoot + "/App/DoomWindow.prefab";
            string worldPrefab = MapBaker.GeneratedRoot + "/App/DoomWorld.prefab";
            string testWorldPrefab = MapBaker.GeneratedRoot + "/App/" +
                                     WindowPrefabBuilder.TestWorldName + ".prefab";

            foreach (var p in new[] { windowPrefab, worldPrefab })
                if (AssetDatabase.LoadAssetAtPath<GameObject>(p) == null)
                    throw new FileNotFoundException("Prefab missing: " + p);

            // Both prefabs go into a single bundle. Meshes, textures, materials
            // and the Lua TextAsset come along automatically as dependencies.
            // The test map's world rides along when it has been baked: the level
            // menu offers it, so a package built without it would be missing a
            // map the menu lists.
            var assets = new List<string> { windowPrefab, worldPrefab };
            if (AssetDatabase.LoadAssetAtPath<GameObject>(testWorldPrefab) != null)
                assets.Add(testWorldPrefab);
            else
                Debug.LogWarning("[AppPackager] no " + testWorldPrefab +
                                 "; the package ships one level");

            var build = new AssetBundleBuild
            {
                assetBundleName = BundleAssetName,
                assetNames = assets.ToArray()
            };

            string tmp = FileUtil.GetUniqueTempPathInProject();
            Directory.CreateDirectory(tmp);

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

            // The runtime script is also copied loose: LuaBehaviour holds it as a
            // TextAsset inside the bundle, but a loose copy lets the platform
            // resolve it by name too, which costs nothing and avoids surprises.
            string luaSrc = "Assets/Doom/Lua/doom.lua";
            if (File.Exists(luaSrc))
                File.Copy(luaSrc, Path.Combine(appDir, "doom.lua"), true);

            File.WriteAllText(Path.Combine(appDir, "app.json"), BuildManifest(appId, buildTarget));

            long bundleBytes = new FileInfo(Path.Combine(appDir, "bundle")).Length;

            try { Directory.Delete(tmp, true); } catch { }

            return appDir + "|" + bundleBytes;
        }

        private static string BuildManifest(string appId, BuildTarget buildTarget)
        {
            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine("  \"id\": \"" + appId + "\",");
            sb.AppendLine("  \"name\": \"Doom\",");
            sb.AppendLine("  \"version\": \"0.1.0\",");
            sb.AppendLine("  \"author\": \"DoomETMR\",");
            sb.AppendLine("  \"description\": \"Freedoom Phase 1 with a level menu: E1M1 and the bundled test map. Gamepad required.\",");
            sb.AppendLine("  \"type\": \"bundle\",");
            sb.AppendLine("  \"display\": \"window\",");
            sb.AppendLine("  \"entry\": \"\",");
            sb.AppendLine("  \"entryPrefab\": \"DoomWindow\",");
            // 640x400 is the render target's aspect; the window keeps it 8:5.
            sb.AppendLine("  \"windowWidth\": 640,");
            sb.AppendLine("  \"windowHeight\": 400,");
            sb.AppendLine("  \"minApiVersion\": 2,");
            // ui: the window itself. scene: positioning the 3D world root.
            // unsafe_execution: reading CS.UnityEngine.Input for the gamepad.
            sb.AppendLine("  \"permissions\": [\"ui\", \"scene\", \"unsafe_execution\"],");
            sb.AppendLine("  \"sdkVersion\": \"0.1.0\",");
            sb.AppendLine("  \"unityVersion\": \"" + Application.unityVersion + "\",");
            sb.AppendLine("  \"buildTarget\": \"" + buildTarget + "\"");
            sb.AppendLine("}");
            return sb.ToString();
        }
    }
}