using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;
using XLua;

namespace DoomEtmr.Editor
{
    /// <summary>
    /// Runs the real Lua/doom.lua in VR mode inside the editor, with no phone.
    ///
    /// vr_harness.lua stands in for the platform (EMRAPI) and the gamepad, then
    /// drives the game: opens the menu, picks CUSTOM WAD, chooses a WAD and a map,
    /// waits for the level to be built from the file, walks forward and reports.
    /// This class supplies what Lua cannot: prefabs by name, a head camera that
    /// takes screenshots, and WAD files placed where the script looks for them
    /// (Application.persistentDataPath), removed again afterwards.
    ///
    /// Scenarios: "open" (menu and WAD list only), "custom" (DoomTest.wad, a
    /// PWAD with graphics borrowed from Freedoom), "freedoom" (E1M1 straight out
    /// of freedoom1.wad), "freedoom2" (MAP01 of freedoom2.wad, whose music is
    /// D_RUNNIN and is rendered at run time), "combat" (shooting, weapon
    /// switching, auto-aim and ammo on the baked E1M1), "death" (the fall and
    /// rebuild) and "door" (a closing door must not pin the player).
    /// Screenshots, when a folder is given, are written there as rt_<name>.png.
    ///
    /// <paramref name="launchMode"/> stands in for the launcher's choice: "flat"
    /// runs the same script in 2D mode (the level camera's render texture on a
    /// quad), anything else or null leaves it in VR, as a build without a
    /// launcher opens.
    ///
    /// It is a test tool, not part of the game: nothing here ships.
    /// </summary>
    public static class VrHarness
    {
        private const string HarnessPath = "Assets/Doom/Editor/Harness/vr_harness.lua";
        private const string FreedoomPath = "DoomWads/freedoom-0.13.0/freedoom1.wad";
        private const string Freedoom2Path = "DoomWads/freedoom-0.13.0/freedoom2.wad";
        private const string TestWadPath = "DoomWads/doomtest.wad";

        [MenuItem("Doom/VR/Run Headless Test (freedoom)")]
        public static void RunFreedoomMenu()
        {
            Debug.Log("[VrHarness]\n" + Run("freedoom", null));
        }

        [MenuItem("Doom/VR/Run Headless Test (combat)")]
        public static void RunCombatMenu()
        {
            Debug.Log("[VrHarness]\n" + Run("combat", null));
        }

        [MenuItem("Doom/VR/Run Headless Tests (all)")]
        public static void RunAllMenu()
        {
            var text = new StringBuilder();
            foreach (var scenario in new[] { "open", "baked", "freedoom", "custom", "death", "door", "combat" })
            {
                text.Append("=== ").Append(scenario).AppendLine(" ===");
                text.AppendLine(Run(scenario, null));
            }
            Debug.Log("[VrHarness]\n" + text);
        }

        public static string Run(string scenario, string screenshotFolder, string launchMode = null)
        {
            string dir = Application.persistentDataPath;
            Directory.CreateDirectory(dir);
            var placed = new List<string>();
            foreach (var path in new[] { TestWadPath, FreedoomPath, Freedoom2Path })
            {
                string target = Path.Combine(dir, Path.GetFileName(path));
                File.Copy(path, target, true);
                placed.Add(target);
            }
            // "open" and "freedoom" show the list as the player would find it; the
            // test WAD is only there for "custom", where it is picked by name, and
            // freedoom2 only for its own scenario.
            if (scenario != "custom" && scenario != "open") File.Delete(placed[0]);
            if (scenario != "freedoom2") File.Delete(placed[2]);

            var log = new List<string>();
            var spawned = new List<GameObject>();
            var headGo = new GameObject("HarnessHead") { tag = "MainCamera" };
            var head = headGo.AddComponent<Camera>();
            head.transform.position = Vector3.zero;
            head.transform.rotation = Quaternion.identity;
            head.fieldOfView = 70f;
            head.clearFlags = CameraClearFlags.SolidColor;
            head.backgroundColor = Color.black;
            head.nearClipPlane = 0.05f;
            head.farClipPlane = 400f;

            var env = new LuaEnv();
            try
            {
                var src = env.NewTable();
                foreach (var n in new[] { "wad", "gfx", "level", "build" })
                    src.Set("rt_" + n, AssetDatabase.LoadAssetAtPath<TextAsset>("Assets/Doom/Lua/rt/rt" + n + ".lua"));
                src.Set("doom", AssetDatabase.LoadAssetAtPath<TextAsset>("Assets/Doom/Lua/doom.lua"));
                env.Global.Set("SRC", src);
                env.Global.Set("LEVEL_DATA", AssetDatabase.LoadAssetAtPath<TextAsset>("Assets/Doom/Lua/doomlevel_freedoom1.lua"));
                env.Global.Set("LEVEL_DATA_TEST", AssetDatabase.LoadAssetAtPath<TextAsset>("Assets/Doom/Lua/doomlevel_doomtest.lua"));
                var dmData = AssetDatabase.LoadAssetAtPath<TextAsset>("Assets/Doom/Lua/doomlevel_freedm.lua");
                if (dmData != null) env.Global.Set("LEVEL_DATA_DM", dmData);
                env.Global.Set("SCENARIO", scenario);
                if (launchMode != null) env.Global.Set("LAUNCH_MODE", launchMode);

                env.Global.Set<string, Func<string, GameObject>>("__inst", name =>
                {
                    var prefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Doom/Generated/App/" + name + ".prefab");
                    if (prefab == null) { log.Add("MISSING PREFAB " + name); return null; }
                    var go = UnityEngine.Object.Instantiate(prefab);
                    go.name = name;
                    spawned.Add(go);
                    return go;
                });
                env.Global.Set<string, Action<GameObject, float, float, float, float>>("__color", (go, r, g, b, a) => { });
                env.Global.Set<string, Action<GameObject>>("__destroy", go =>
                {
                    if (go != null) UnityEngine.Object.DestroyImmediate(go);
                });
                env.Global.Set<string, Action<string>>("__log", text => log.Add(text));

                if (!string.IsNullOrEmpty(screenshotFolder))
                {
                    Directory.CreateDirectory(screenshotFolder);
                    env.Global.Set<string, Action<string>>("__shot", name =>
                    {
                        // The level camera renders on its own only in Play, so a
                        // snapshot that shows the 2D screen has to ask every
                        // camera with a render target to draw first.
                        foreach (var cam in Camera.allCameras)
                            if (cam != head && cam.targetTexture != null)
                            {
                                cam.Render();
                                log.Add("[shot] " + cam.name + " active=" + cam.isActiveAndEnabled +
                                        " pos=" + cam.transform.position +
                                        " rt=" + cam.targetTexture.width + "x" + cam.targetTexture.height);
                            }

                        var rt = new RenderTexture(960, 600, 24);
                        head.targetTexture = rt;
                        head.Render();
                        RenderTexture.active = rt;
                        var tex = new Texture2D(960, 600, TextureFormat.RGB24, false);
                        tex.ReadPixels(new Rect(0, 0, 960, 600), 0, 0);
                        tex.Apply();
                        File.WriteAllBytes(Path.Combine(screenshotFolder, "rt_" + name + ".png"), tex.EncodeToPNG());
                        RenderTexture.active = null;
                        head.targetTexture = null;
                        rt.Release();
                        UnityEngine.Object.DestroyImmediate(rt);
                        UnityEngine.Object.DestroyImmediate(tex);
                    });
                }

                var result = env.DoString(File.ReadAllText(HarnessPath), "vr_harness");
                int tail = Math.Min(10, log.Count);
                return result[0] + "\n--- script log, last " + tail + " ---\n" +
                       string.Join("\n", log.GetRange(log.Count - tail, tail));
            }
            finally
            {
                env.Dispose();
                foreach (var go in spawned) if (go != null) UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(headGo);
                foreach (var path in placed) { try { File.Delete(path); } catch { } }
            }
        }
    }
}