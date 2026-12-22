using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using DoomEtmr.Runtime;

namespace DoomEtmr.Editor
{
    /// <summary>
    /// Builds the play-mode test scene: a DoomTestHost with the app's two
    /// prefabs wired in, plus a camera so the game view is not empty.
    ///
    /// Pressing Play then runs the real Lua script against the real baked level,
    /// which is the same code path the device takes minus the packaging.
    /// </summary>
    public static class DoomTestSceneSetup
    {
        public const string ScenePath = "Assets/Doom/DoomTest.unity";

        [MenuItem("Doom/Setup Test Scene", false, 1)]
        public static void SetupMenu()
        {
            string result = Setup();
            EditorUtility.DisplayDialog("Doom", result, "OK");
        }

        [MenuItem("Doom/Open Test Scene", false, 2)]
        public static void OpenMenu()
        {
            if (!File.Exists(ScenePath))
            {
                Setup();
                return;
            }
            EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo();
            EditorSceneManager.OpenScene(ScenePath);
        }

        public static string Setup()
        {
            string windowPath = Wad.MapBaker.GeneratedRoot + "/App/DoomWindow.prefab";
            string worldPath = Wad.MapBaker.GeneratedRoot + "/App/" +
                               Wad.WindowPrefabBuilder.MainWorldName + ".prefab";
            string testWorldPath = Wad.MapBaker.GeneratedRoot + "/App/" +
                                   Wad.WindowPrefabBuilder.TestWorldName + ".prefab";

            var window = AssetDatabase.LoadAssetAtPath<GameObject>(windowPath);
            var world = AssetDatabase.LoadAssetAtPath<GameObject>(worldPath);
            var testWorld = AssetDatabase.LoadAssetAtPath<GameObject>(testWorldPath);

            if (window == null || world == null)
                return "Prefabs missing. Bake the map and build the app prefabs first.\n" +
                       windowPath + "\n" + worldPath;

            // Saving first keeps an unrelated open scene from being lost.
            EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo();
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            // An overlay canvas needs no camera, but Unity complains about a
            // scene with none and the game view would show nothing at all.
            var camGo = new GameObject("ViewCamera");
            var cam = camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.05f, 0.05f, 0.07f);
            cam.cullingMask = 0;            // the level is drawn by the app's own camera
            cam.depth = -100;

            var hostGo = new GameObject("DoomTestHost");
            var host = hostGo.AddComponent<DoomTestHost>();
            host.windowPrefab = window;
            host.worldPrefab = world;
            host.testWorldPrefab = testWorld;      // null when only one map was baked
            host.windowWidth = Wad.WindowPrefabBuilder.ScreenWidth;
            host.windowHeight = Wad.WindowPrefabBuilder.ScreenHeight;

            EnsureFolder("Assets/Doom");
            EditorSceneManager.SaveScene(scene, ScenePath);

            return "Test scene ready:\n" + ScenePath +
                   "\n\nPress Play. Gamepad or keyboard both work." +
                   "\nF1 hud, R respawn, F9 slow-mo." +
                   (testWorld == null ? "\n\n(no test map baked: the level menu will offer E1M1 only)" : "");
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
