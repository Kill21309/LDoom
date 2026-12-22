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
    /// Builds the capability probe (Lua/capprobe.lua): a scene-mode package whose
    /// only job is to report, in the device log, what a Lua script can do at
    /// runtime that loading a WAD would need: read files, build a mesh and a
    /// collider, build a texture. It is a diagnostic, not part of the game.
    ///
    /// The bundle also carries DoomVrHud and DoomWorld, only so the script can
    /// ask whether their shaders can be found once those are loaded.
    /// </summary>
    public static class CapProbeBuilder
    {
        public const string EntryName = "DoomCapProbe";
        public const string IosAppId = "com.kill21309.doom_cap_ios";

        private const string LuaPath = "Assets/Doom/Lua/capprobe.lua";
        private const string BundleAssetName = "bundle";

        [MenuItem("Doom/VR/Build Capability Probe (iOS)")]
        public static void BuildIosMenu()
        {
            Debug.Log("[CapProbe] " + Pack(@"EtmrApps/build", IosAppId, BuildTarget.iOS));
        }

        public static string BuildPrefab()
        {
            var lua = AssetDatabase.LoadAssetAtPath<TextAsset>(LuaPath);
            if (lua == null)
                throw new FileNotFoundException(LuaPath + " is not imported as a TextAsset.");

            string path = MapBaker.GeneratedRoot + "/App/" + EntryName + ".prefab";
            var root = new GameObject(EntryName);
            try
            {
                var lb = root.AddComponent<LuaBehaviour>();
                lb.luaScript = lua;
                lb.luaScriptName = "capprobe";
                lb.id = "capprobe";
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

        public static string Pack(string outputRoot, string appId, BuildTarget buildTarget)
        {
            var assets = new List<string> { BuildPrefab() };
            foreach (string name in new[] { "DoomVrHud", WindowPrefabBuilder.MainWorldName })
            {
                string p = MapBaker.GeneratedRoot + "/App/" + name + ".prefab";
                if (AssetDatabase.LoadAssetAtPath<GameObject>(p) == null)
                    throw new FileNotFoundException("Prefab missing: " + p);
                assets.Add(p);
            }

            string appDir = Path.Combine(outputRoot, appId);
            Directory.CreateDirectory(appDir);

            string tmp = FileUtil.GetUniqueTempPathInProject();
            Directory.CreateDirectory(tmp);
            try
            {
                var manifest = BuildPipeline.BuildAssetBundles(
                    tmp,
                    new[] { new AssetBundleBuild { assetBundleName = BundleAssetName, assetNames = assets.ToArray() } },
                    BuildAssetBundleOptions.ChunkBasedCompression,
                    buildTarget);
                if (manifest == null) throw new InvalidOperationException("BuildAssetBundles returned null");

                string src = Path.Combine(tmp, BundleAssetName);
                if (!File.Exists(src)) throw new FileNotFoundException("Bundle not produced at " + src);
                File.Copy(src, Path.Combine(appDir, "bundle"), true);
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }

            File.Copy(LuaPath, Path.Combine(appDir, "capprobe.lua"), true);
            File.WriteAllText(Path.Combine(appDir, "app.json"), BuildManifest(appId, buildTarget));

            return appDir + "|" + new FileInfo(Path.Combine(appDir, "bundle")).Length;
        }

        private static string BuildManifest(string appId, BuildTarget buildTarget)
        {
            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine("  \"id\": \"" + appId + "\",");
            sb.AppendLine("  \"name\": \"Doom capability probe\",");
            sb.AppendLine("  \"version\": \"0.0.1\",");
            sb.AppendLine("  \"author\": \"DoomETMR\",");
            sb.AppendLine("  \"description\": \"Diagnostic: what Lua can do at runtime. Not a game; read the log.\",");
            sb.AppendLine("  \"type\": \"bundle\",");
            sb.AppendLine("  \"display\": \"scene\",");
            sb.AppendLine("  \"entry\": \"\",");
            sb.AppendLine("  \"entryPrefab\": \"" + EntryName + "\",");
            sb.AppendLine("  \"minApiVersion\": 2,");
            sb.AppendLine("  \"permissions\": [\"scene\", \"unsafe_execution\"],");
            sb.AppendLine("  \"sdkVersion\": \"0.1.0\",");
            sb.AppendLine("  \"unityVersion\": \"" + Application.unityVersion + "\",");
            sb.AppendLine("  \"buildTarget\": \"" + buildTarget + "\"");
            sb.AppendLine("}");
            return sb.ToString();
        }
    }
}
