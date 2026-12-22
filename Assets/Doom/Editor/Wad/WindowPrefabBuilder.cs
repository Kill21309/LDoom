using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using DoomEtmr.Runtime;
using ETMR.AppSDK;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>
    /// Builds the prefabs the ETMR bundle needs:
    ///
    ///   DoomWindow — the entry prefab. A RectTransform root, as the platform
    ///                requires for window mode, holding a RawImage that shows
    ///                the render target, plus the LuaBehaviour that runs the game.
    ///
    ///   DoomWorld  — the 3D level, player and camera. Kept as a separate root
    ///                prefab and instantiated from Lua, because anything parented
    ///                under the window's RectTransform inherits canvas scaling.
    ///
    /// The app ships more than one level, so there is one world prefab per map
    /// and <see cref="BuildApp"/> builds them all. Each level's baked script data
    /// is injected under its own name as well, which is how the level menu can
    /// start a different map without the bundle being reloaded.
    ///
    /// The camera writes into a RenderTexture asset that all of them reference,
    /// so nothing has to be wired at runtime.
    /// </summary>
    public static class WindowPrefabBuilder
    {
        public const int ScreenWidth = 640;
        public const int ScreenHeight = 400;

        /// <summary>Doom renders a 90-degree horizontal field of view.</summary>
        private const float HorizontalFov = 90f;

        // Doom's player is 56 units tall with a 32-unit girth, and his view sits
        // 41 units above the floor.
        private const float PlayerHeightUnits = 56f;
        private const float PlayerRadiusUnits = 16f;
        private const float PlayerEyeUnits = 41f;
        /// <summary>
        /// A 24-unit step is the tallest Doom lets the player walk up. The
        /// controller is built with no step of its own (see the Player capsule
        /// below); the script uses this number for the step it performs itself.
        /// </summary>
        private const float StepUnits = 24f;

        /// <summary>The name the script instantiates the main level by.</summary>
        public const string MainWorldName = "DoomWorld";
        /// <summary>The name the script instantiates the test map by.</summary>
        public const string TestWorldName = "DoomWorldTest";
        /// <summary>Globals the baked level data is injected as.</summary>
        public const string MainLevelDataInjection = "levelData";
        public const string TestLevelDataInjection = "levelDataTest";
        /// <summary>The deathmatch world (FreeDM MAP01) and its data global.</summary>
        public const string DmWorldName = "DoomWorldDm";
        public const string DmLevelDataInjection = "levelDataDm";
        public const string DmWadKey = "FREEDM";
        public const string DmMapName = "MAP01";

        /// <summary>
        /// One level the app can start. The order is the one the level menu
        /// lists them in, and the script reads the same order.
        /// </summary>
        private sealed class ShippedLevel
        {
            public string WadKey;
            public string MapName;
            public string WorldName;
            public string Injection;
            /// <summary>True for the map the app cannot ship without.</summary>
            public bool Required;
        }

        private static readonly ShippedLevel[] ShippedLevels =
        {
            new ShippedLevel
            {
                WadKey = HudBuilder.DefaultWadKey, MapName = "E1M1",
                WorldName = MainWorldName, Injection = MainLevelDataInjection, Required = true
            },
            new ShippedLevel
            {
                WadKey = TestMapBuilder.WadKey, MapName = TestMapBuilder.MapName,
                WorldName = TestWorldName, Injection = TestLevelDataInjection, Required = false
            },
            new ShippedLevel
            {
                WadKey = DmWadKey, MapName = DmMapName,
                WorldName = DmWorldName, Injection = DmLevelDataInjection, Required = false
            },
        };

        /// <summary>
        /// Builds the shipping app: every level it can start, then the window
        /// that carries them. A level is skipped when its bake is missing, so a
        /// test map that has never been baked does not stop the app being built.
        /// </summary>
        public static string BuildApp()
        {
            EnsureFolder(MapBaker.GeneratedRoot + "/App");

            var rt = CreateRenderTexture();
            var luaScript = LoadLuaScript();

            var worlds = new List<string>();
            var injections = new Dictionary<string, UnityEngine.Object>();

            foreach (var level in ShippedLevels)
            {
                string prefabPath = MapBaker.GeneratedRoot + "/Prefabs/" +
                                    level.WadKey + "_" + level.MapName + ".prefab";
                var levelPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                var levelData = AssetDatabase.LoadAssetAtPath<TextAsset>(
                    MapBaker.LevelLuaPath(level.WadKey));

                if (levelPrefab == null || levelData == null)
                {
                    string why = "no bake for " + level.WadKey + " " + level.MapName +
                                 " (" + prefabPath + ")";
                    if (level.Required)
                        throw new FileNotFoundException(
                            "Level required by the app is missing: " + why + ". Bake a map first.");
                    Debug.LogWarning("[WindowPrefabBuilder] skipping optional level: " + why);
                    continue;
                }

                worlds.Add(BuildWorld(levelPrefab, rt, level.WorldName));
                injections[level.Injection] = levelData;
            }

            if (worlds.Count == 0)
                throw new InvalidOperationException("No baked levels to ship; run Doom/Bake All");

            string windowPath = BuildWindow(rt, luaScript, injections);
            AssetDatabase.SaveAssets();

            return windowPath + " | " + string.Join(" | ", worlds.ToArray());
        }

        /// <summary>
        /// Builds a window around a single level. Kept because the test map's
        /// own bake uses it to make an app out of one map, without the level
        /// data of the others being present.
        /// </summary>
        public static string Build(string wadKey, string mapName)
        {
            string levelPath = MapBaker.GeneratedRoot + "/Prefabs/" + wadKey + "_" + mapName + ".prefab";
            var levelPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(levelPath);
            if (levelPrefab == null)
                throw new FileNotFoundException("Level prefab not baked yet: " + levelPath);

            EnsureFolder(MapBaker.GeneratedRoot + "/App");

            var rt = CreateRenderTexture();
            var luaScript = LoadLuaScript();

            // The baked scripting data. Passed as an injection so it travels
            // inside the bundle rather than depending on a script search path.
            var levelData = AssetDatabase.LoadAssetAtPath<TextAsset>(MapBaker.LevelLuaPath(wadKey));
            if (levelData == null)
                throw new FileNotFoundException(
                    MapBaker.LevelLuaPath(wadKey) + " missing. Bake a map first.");

            var injections = new Dictionary<string, UnityEngine.Object>
            {
                { MainLevelDataInjection, levelData }
            };

            string worldPath = BuildWorld(levelPrefab, rt, MainWorldName);
            string windowPath = BuildWindow(rt, luaScript, injections);

            AssetDatabase.SaveAssets();
            return windowPath + " | " + worldPath;
        }

        private static TextAsset LoadLuaScript()
        {
            var luaScript = AssetDatabase.LoadAssetAtPath<TextAsset>("Assets/Doom/Lua/doom.lua");
            if (luaScript == null)
                throw new FileNotFoundException(
                    "Assets/Doom/Lua/doom.lua not imported as TextAsset. " +
                    "LuaScriptedImporter should handle this after a refresh.");
            return luaScript;
        }

        // -------------------------------------------------------- render target

        private static RenderTexture CreateRenderTexture()
        {
            string path = MapBaker.GeneratedRoot + "/App/DoomScreen.renderTexture";

            var existing = AssetDatabase.LoadAssetAtPath<RenderTexture>(path);
            if (existing != null) return existing;

            var rt = new RenderTexture(ScreenWidth, ScreenHeight, 24, RenderTextureFormat.Default)
            {
                name = "DoomScreen",
                // Point sampling preserves the chunky pixel look; bilinear would
                // smear the palette art the WAD was drawn in.
                filterMode = FilterMode.Point,
                antiAliasing = 1,
                useMipMap = false,
                autoGenerateMips = false,
                wrapMode = TextureWrapMode.Clamp
            };

            AssetDatabase.CreateAsset(rt, path);
            return AssetDatabase.LoadAssetAtPath<RenderTexture>(path);
        }

        // ---------------------------------------------------------------- world

        private static string BuildWorld(GameObject levelPrefab, RenderTexture rt, string worldName)
        {
            string path = MapBaker.GeneratedRoot + "/App/" + worldName + ".prefab";

            // The level is rebuilt from its assets rather than instantiated and
            // unpacked: going through an unpacked prefab instance drops the
            // MeshFilter's mesh reference on save, while material references
            // survive. Reading each child's mesh from the asset avoids that.
            //
            // The baked prefab now has one child per owner object: "Static" for
            // the level body plus one per sector plane that doors and lifts move.
            var srcStart = levelPrefab.transform.Find("PlayerStart");
            Vector3 eyePos = srcStart != null ? srcStart.localPosition : Vector3.zero;
            float yaw = srcStart != null ? srcStart.localEulerAngles.y : 0f;

            var root = new GameObject(worldName);
            try
            {
                int copied = 0;
                foreach (Transform srcChild in levelPrefab.transform)
                {
                    if (srcChild.name == "PlayerStart") continue;

                    // A monster is a body with no mesh of its own: each
                    // animation frame is a child quad and only one is active.
                    // Copy the body with its capsule and all the frames.
                    var srcBodyCollider = srcChild.GetComponent<CapsuleCollider>();
                    if (srcChild.GetComponent<MeshFilter>() == null && srcBodyCollider != null)
                    {
                        var body = new GameObject(srcChild.name);
                        body.transform.SetParent(root.transform, false);
                        body.transform.localPosition = srcChild.localPosition;
                        body.transform.localRotation = srcChild.localRotation;
                        body.transform.localScale = srcChild.localScale;

                        var cap = body.AddComponent<CapsuleCollider>();
                        cap.isTrigger = srcBodyCollider.isTrigger;
                        cap.radius = srcBodyCollider.radius;
                        cap.height = srcBodyCollider.height;
                        cap.center = srcBodyCollider.center;
                        cap.direction = srcBodyCollider.direction;

                        foreach (Transform srcFrame in srcChild)
                        {
                            var frameFilter = srcFrame.GetComponent<MeshFilter>();
                            var frameRenderer = srcFrame.GetComponent<MeshRenderer>();
                            if (frameFilter == null || frameRenderer == null) continue;
                            var frameMesh = frameFilter.sharedMesh;
                            if (frameMesh == null) continue;

                            var frame = new GameObject(srcFrame.name);
                            frame.transform.SetParent(body.transform, false);
                            frame.transform.localPosition = srcFrame.localPosition;
                            frame.transform.localRotation = srcFrame.localRotation;
                            frame.transform.localScale = srcFrame.localScale;

                            frame.AddComponent<MeshFilter>().sharedMesh = frameMesh;

                            var frameDraw = frame.AddComponent<MeshRenderer>();
                            frameDraw.sharedMaterials = frameRenderer.sharedMaterials;
                            frameDraw.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                            frameDraw.receiveShadows = false;
                            frameDraw.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
                            frameDraw.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;

                            frame.SetActive(srcFrame.gameObject.activeSelf);
                        }

                        copied++;
                        continue;
                    }

                    var srcFilter = srcChild.GetComponent<MeshFilter>();
                    var srcRenderer = srcChild.GetComponent<MeshRenderer>();
                    if (srcFilter == null || srcRenderer == null) continue;

                    var mesh = srcFilter.sharedMesh;
                    if (mesh == null) continue;

                    var child = new GameObject(srcChild.name);
                    child.transform.SetParent(root.transform, false);
                    // Movers animate from the origin, so local position stays zero.
                    // Item billboards also carry the scale that sizes them.
                    child.transform.localPosition = srcChild.localPosition;
                    child.transform.localRotation = srcChild.localRotation;
                    child.transform.localScale = srcChild.localScale;

                    child.AddComponent<MeshFilter>().sharedMesh = mesh;

                    var renderer = child.AddComponent<MeshRenderer>();
                    renderer.sharedMaterials = srcRenderer.sharedMaterials;
                    renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    renderer.receiveShadows = false;
                    renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
                    renderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;

                    // Colliders mirror the baked level: passable
                    // masked middles (vines, walkable grates) are
                    // render-only there, because Doom's see-through
                    // walls are not solid. Impassable ones (bars,
                    // grates) carry a collider in the baked level
                    // and keep it here.
                    if (srcChild.GetComponent<MeshCollider>() != null)
                    {
                        var collider = child.AddComponent<MeshCollider>();
                        collider.sharedMesh = mesh;
                        collider.convex = false;
                    }

                    copied++;
                }

                if (copied == 0)
                    throw new InvalidOperationException(
                        "Baked prefab '" + levelPrefab.name + "' has no renderable children");

                float height = PlayerHeightUnits * DoomScale.Scale;
                float radius = PlayerRadiusUnits * DoomScale.Scale;
                float eyeAboveCentre = (PlayerEyeUnits - PlayerHeightUnits * 0.5f) * DoomScale.Scale;

                // The baked marker sits at eye level, so the capsule centre is
                // that far below it.
                var player = new GameObject("Player");
                player.transform.SetParent(root.transform, false);
                player.transform.localPosition = eyePos - new Vector3(0f, eyeAboveCentre, 0f);
                player.transform.localRotation = Quaternion.Euler(0f, yaw, 0f);

                var cc = player.AddComponent<CharacterController>();
                cc.height = height;
                cc.radius = radius;
                cc.center = Vector3.zero;
                // Unity's own stepping lifts the capsule by stepOffset before it
                // sweeps it forward, so a 24-unit step probe needs 24 units of
                // headroom. Doom's tightest passages are 64 units tall, which
                // leaves only 8 above a 56-unit player, and the lifted capsule
                // catches their ceiling: the doorway reads as a wall and the
                // player is stopped dead at it. The step is done in the script
                // instead, the way P_TryMove does it, and this is left at zero.
                cc.stepOffset = 0f;
                // Doom floors are flat, so any real slope is a collision artefact
                // rather than terrain to walk up.
                cc.slopeLimit = 60f;
                cc.skinWidth = radius * 0.08f;
                cc.minMoveDistance = 0f;

                var camGo = new GameObject("Camera");
                camGo.transform.SetParent(player.transform, false);
                camGo.transform.localPosition = new Vector3(0f, eyeAboveCentre, 0f);

                var cam = camGo.AddComponent<Camera>();
                cam.targetTexture = rt;
                cam.fieldOfView = VerticalFovFor(HorizontalFov, (float)ScreenWidth / ScreenHeight);
                cam.nearClipPlane = 0.05f;
                // Long enough to see across the biggest map, short enough that
                // the platform's own scene at the world origin stays out of view.
                cam.farClipPlane = 400f;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = Color.black;
                cam.allowHDR = false;
                cam.allowMSAA = false;
                cam.renderingPath = RenderingPath.Forward;

                var prefab = PrefabUtility.SaveAsPrefabAsset(root, path);
                if (prefab == null) throw new InvalidOperationException("Failed to save " + path);
                return path;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        /// <summary>Unity takes a vertical FOV, Doom is specified horizontally.</summary>
        private static float VerticalFovFor(float horizontalDegrees, float aspect)
        {
            float halfH = horizontalDegrees * 0.5f * Mathf.Deg2Rad;
            float halfV = Mathf.Atan(Mathf.Tan(halfH) / aspect);
            return halfV * 2f * Mathf.Rad2Deg;
        }

        // --------------------------------------------------------------- window

        private static string BuildWindow(
            RenderTexture rt, TextAsset luaScript, Dictionary<string, UnityEngine.Object> levelInjections)
        {
            string path = MapBaker.GeneratedRoot + "/App/DoomWindow.prefab";

            var root = new GameObject("DoomWindow", typeof(RectTransform));
            try
            {
                // Window mode stretches this root over the window's content area.
                var rect = root.GetComponent<RectTransform>();
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = Vector2.one;
                rect.offsetMin = Vector2.zero;
                rect.offsetMax = Vector2.zero;

                var bg = root.AddComponent<Image>();
                bg.color = Color.black;

                var screen = new GameObject("Screen", typeof(RectTransform));
                screen.transform.SetParent(root.transform, false);
                var screenRect = screen.GetComponent<RectTransform>();
                screenRect.anchorMin = Vector2.zero;
                screenRect.anchorMax = Vector2.one;
                screenRect.offsetMin = Vector2.zero;
                screenRect.offsetMax = Vector2.zero;

                var raw = screen.AddComponent<RawImage>();
                raw.texture = rt;
                // Nothing in the window is interactive; the gamepad drives it all.
                raw.raycastTarget = false;

                // The status bar, when one has been baked. It is added as a
                // nested prefab so its textures stay referenced instead of
                // being copied, and it comes after the screen so it draws over
                // the 3D view rather than behind it.
                string hudPath = MapBaker.GeneratedRoot + "/App/DoomHud.prefab";
                var hudPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(hudPath);
                DoomHud hudComponent = null;
                DoomEffects effectsComponent = null;
                if (hudPrefab != null)
                {
                    var hud = (GameObject)PrefabUtility.InstantiatePrefab(hudPrefab);
                    hud.transform.SetParent(root.transform, false);
                    hudComponent = hud.GetComponent<DoomHud>();
                    if (hudComponent == null) hudComponent = hud.GetComponentInChildren<DoomHud>(true);
                    // Baked with the HUD: the window is the only thing the
                    // script is handed, so the effect component travels in it.
                    effectsComponent = hud.GetComponent<DoomEffects>();
                    if (effectsComponent == null)
                        effectsComponent = hud.GetComponentInChildren<DoomEffects>(true);
                }
                else
                {
                    Debug.LogWarning("[WindowPrefabBuilder] no DoomHud.prefab; run Doom/Bake HUD for the status bar");
                }

                var lua = root.AddComponent<LuaBehaviour>();
                SetPrivate(lua, "luaScript", luaScript);
                SetPrivate(lua, "luaScriptName", "doom");
                SetPrivate(lua, "id", "doom");
                SetPrivate(lua, "callUpdate", true);

                // The menus, when they have been baked. Added last so they draw
                // over both the 3D view and the status bar.
                string menuPath = MapBaker.GeneratedRoot + "/App/DoomMenu.prefab";
                var menuPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(menuPath);
                DoomMenu menuComponent = null;
                if (menuPrefab != null)
                {
                    var menu = (GameObject)PrefabUtility.InstantiatePrefab(menuPrefab);
                    menu.transform.SetParent(root.transform, false);
                    menuComponent = menu.GetComponent<DoomMenu>();
                    if (menuComponent == null) menuComponent = menu.GetComponentInChildren<DoomMenu>(true);
                }
                else
                {
                    Debug.LogWarning("[WindowPrefabBuilder] no DoomMenu.prefab; run Doom/Bake Menu");
                }

                // Injections become globals in the Lua script, so the baked
                // level data arrives as `levelData` (and the second map as
                // `levelDataTest`), the status bar as `hud`, the menus as
                // `menu` and the effect sprites as `effects`.
                var injections = new Dictionary<string, UnityEngine.Object>();
                foreach (var kv in levelInjections) injections[kv.Key] = kv.Value;
                if (hudComponent != null) injections.Add("hud", hudComponent);
                if (menuComponent != null) injections.Add("menu", menuComponent);
                if (effectsComponent != null) injections.Add("effects", effectsComponent);
                SetInjections(lua, injections);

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
        /// LuaBehaviour keeps its configuration in private serialised fields, so
        /// they are written through SerializedObject rather than reflection to
        /// keep Unity's serialisation in sync.
        /// </summary>
        private static void SetPrivate(Component target, string field, object value)
        {
            var so = new SerializedObject(target);
            var prop = so.FindProperty(field);
            if (prop == null)
                throw new InvalidOperationException(
                    "LuaBehaviour has no serialised field '" + field + "'");

            if (value is bool) prop.boolValue = (bool)value;
            else if (value is string) prop.stringValue = (string)value;
            else prop.objectReferenceValue = (UnityEngine.Object)value;

            so.ApplyModifiedPropertiesWithoutUndo();
        }

        /// <summary>
        /// Fills LuaBehaviour's injection list. Each entry becomes a global in
        /// the Lua script, named after the injection.
        /// </summary>
        private static void SetInjections(
            Component target, Dictionary<string, UnityEngine.Object> values)
        {
            var so = new SerializedObject(target);
            var list = so.FindProperty("injections");
            if (list == null)
                throw new InvalidOperationException("LuaBehaviour has no 'injections' field");

            list.ClearArray();
            int i = 0;
            foreach (var kv in values)
            {
                list.InsertArrayElementAtIndex(i);
                var element = list.GetArrayElementAtIndex(i);
                element.FindPropertyRelative("name").stringValue = kv.Key;
                element.FindPropertyRelative("value").objectReferenceValue = kv.Value;
                i++;
            }

            so.ApplyModifiedPropertiesWithoutUndo();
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