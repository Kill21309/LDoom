using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using XLua;

namespace DoomEtmr.Editor
{
    /// <summary>
    /// Runs the real Lua/launcher.lua in the editor, with no phone.
    ///
    /// lobby_harness.lua stands in for the platform (EMRAPI) and the gamepad,
    /// builds the launcher's room out of real primitives, picks a row, presses A
    /// and reports what happened; screenshots go to the folder it is given. It
    /// answers the questions a build cannot: did the room build, did the panel
    /// bind, did the handover happen, and what does the lobby look like.
    ///
    /// The game prefab is replaced by an empty object here: instantiating the real
    /// DoomVr would start LuaBehaviour, and the point of the harness is only the
    /// launcher.
    /// </summary>
    public static class LobbyHarness
    {
        private const string HarnessPath = "Assets/Doom/Editor/Harness/lobby_harness.lua";
        private const string LauncherLuaPath = "Assets/Doom/Lua/launcher.lua";

        [MenuItem("Doom/Launcher/Run Headless Test")]
        public static void RunMenu()
        {
            Debug.Log("[LobbyHarness]\n" + Run(null));
        }

        public static string Run(string screenshotFolder)
        {
            var log = new List<string>();
            var spawned = new List<GameObject>();
            var headGo = new GameObject("HarnessHead") { tag = "MainCamera" };
            var head = headGo.AddComponent<Camera>();
            head.transform.position = Vector3.zero;
            head.transform.rotation = Quaternion.identity;
            head.fieldOfView = 70f;
            head.clearFlags = CameraClearFlags.SolidColor;
            head.backgroundColor = new Color(0.02f, 0.02f, 0.03f, 1f);
            head.nearClipPlane = 0.02f;
            head.farClipPlane = 100f;

            var env = new LuaEnv();
            try
            {
                var src = env.NewTable();
                src.Set("launcher", AssetDatabase.LoadAssetAtPath<TextAsset>(LauncherLuaPath));
                env.Global.Set("SRC", src);
                env.Global.Set("HEAD", headGo);

                env.Global.Set<string, Func<string, GameObject>>("__inst", name =>
                {
                    if (name == "DoomVr")
                    {
                        var dummy = new GameObject("DoomVr");
                        spawned.Add(dummy);
                        return dummy;
                    }
                    var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(
                        "Assets/Doom/Generated/App/" + name + ".prefab");
                    if (prefab == null) { log.Add("MISSING PREFAB " + name); return null; }
                    var go = UnityEngine.Object.Instantiate(prefab);
                    go.name = name;
                    spawned.Add(go);
                    return go;
                });

                env.Global.Set<string, Func<string, GameObject>>("__prim", kind =>
                {
                    PrimitiveType type;
                    switch (kind.ToLowerInvariant())
                    {
                        case "cube": type = PrimitiveType.Cube; break;
                        case "quad": type = PrimitiveType.Quad; break;
                        case "sphere": type = PrimitiveType.Sphere; break;
                        case "cylinder": type = PrimitiveType.Cylinder; break;
                        case "plane": type = PrimitiveType.Plane; break;
                        case "capsule": type = PrimitiveType.Capsule; break;
                        default: return null;
                    }
                    var go = GameObject.CreatePrimitive(type);
                    go.name = "Prim" + type;
                    spawned.Add(go);
                    return go;
                });

                env.Global.Set<string, Action<GameObject, float, float, float, float>>("__color",
                    (go, r, g, b, a) =>
                    {
                        var renderer = go.GetComponent<MeshRenderer>();
                        if (renderer == null) return;
                        var mat = renderer.material;
                        mat.color = new Color(r, g, b, a);
                    });

                env.Global.Set<string, Action<string>>("__log", text => log.Add(text));

                // The launcher's material donor, as LuaBehaviour would hand it
                // over: a Kit child carrying the room's material.
                var colorMat = AssetDatabase.LoadAssetAtPath<Material>(
                    "Assets/Doom/Generated/Hud/FREEDOOM1/Vr/LauncherColor.mat");
                env.Global.Set<string, Action<GameObject>>("__kit", kit =>
                {
                    var renderer = kit.GetComponent<MeshRenderer>();
                    if (renderer != null && colorMat != null) renderer.sharedMaterial = colorMat;
                });

                if (!string.IsNullOrEmpty(screenshotFolder))
                {
                    Directory.CreateDirectory(screenshotFolder);
                    env.Global.Set<string, Action<string>>("__shot", name =>
                    {
                        var rt = new RenderTexture(960, 600, 24);
                        head.targetTexture = rt;
                        head.Render();
                        RenderTexture.active = rt;
                        var tex = new Texture2D(960, 600, TextureFormat.RGB24, false);
                        tex.ReadPixels(new Rect(0, 0, 960, 600), 0, 0);
                        tex.Apply();
                        File.WriteAllBytes(Path.Combine(screenshotFolder, name + ".png"), tex.EncodeToPNG());
                        RenderTexture.active = null;
                        head.targetTexture = null;
                        rt.Release();
                        UnityEngine.Object.DestroyImmediate(rt);
                        UnityEngine.Object.DestroyImmediate(tex);
                    });
                }

                var result = env.DoString(File.ReadAllText(HarnessPath), "lobby_harness");
                int tail = Math.Min(12, log.Count);
                return result[0] + "\n--- launcher log, last " + tail + " ---\n" +
                       string.Join("\n", log.GetRange(log.Count - tail, tail));
            }
            finally
            {
                env.Dispose();
                foreach (var go in spawned) if (go != null) UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(headGo);
            }
        }
    }
}