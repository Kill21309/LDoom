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
    /// Builds the one package the project ships: a launcher, then the game.
    ///
    /// The app opens in display "scene", so there is no window to put a menu in.
    /// The launcher is therefore a room built at runtime out of primitives, with
    /// a panel of baked quads hung in front of the eyes (Lua/launcher.lua does the
    /// room; this class bakes the panel and the flat screen). From it the player
    /// picks VR — the level drawn around the head — or SCREEN — the level on a
    /// flat quad in front of it, the old windowed picture — and START.
    ///
    /// Nothing here is a C# MonoBehaviour on purpose. On the device IL2CPP keeps
    /// only ETMR.AppSDK types (Assets/ETMR/AppSDK/link.xml), so the project's own
    /// DoomHud/DoomMenu/DoomEffects never ran there: the menu was visible (prefab
    /// state) but Lua got no menu object, so input died, and the status bar never
    /// received its textures, so face and ammo came out as white squares. The VR
    /// replacements (VrHudBuilder, VrFxBuilder) are already plain quads driven
    /// from Lua, and both modes use them.
    ///
    /// Run Doom/Bake All, Doom/VR/Bake VR HUD, Doom/VR/Bake VR Effects and
    /// Doom/VR/Bake Runtime Templates first; this reads their output.
    /// </summary>
    public static class LauncherBuilder
    {
        public const string LauncherName = "DoomLauncher";
        public const string PanelName = "DoomLauncherPanel";
        public const string ScreenName = "DoomFlatScreen";

        public const string AndroidAppId = "com.kill21309.doom";
        public const string IosAppId = "com.kill21309.doom_ios";
        /// <summary>
        /// Photon Realtime AppId for deathmatch (dashboard.photonengine.com →
        /// Create a New App → type Realtime → copy the App ID). Empty keeps the
        /// field out of app.json and DM stays offline until an id is pasted here.
        /// </summary>
        public const string PhotonAppId = "";

        /// <summary>The script the launcher prefab runs.</summary>
        public const string LauncherLuaPath = "Assets/Doom/Lua/launcher.lua";

        private const string SceneShaderName = "Doom/SceneUnlit";
        private const string HudShaderName = "Doom/HudUnlit";
        private const string BundleAssetName = "bundle";

        // The panel and the flat screen both live on Doom's 320 x 200 screen.
        private const float Px = 1f / 320f;

        // Render queues: the screen has to be behind the bar (4000+) but in
        // front of the room, which draws in the Geometry queue.
        private const int QueueScreen = 3100;
        private const int QueueDim = 4020;
        private const int QueueMenu = 4021;
        private const int QueueCursor = 4022;

        // Panel layout, in Doom screen units (top counted from the top row).
        private const float PlateLeft = 40f, PlateTop = 20f, PlateWidth = 240f, PlateHeight = 160f;
        private const float TitleTop = 26f;
        private const float SubtitleTop = 78f;
        private const float RowLeft = 96f;
        private const float RowFirstTop = 96f, RowStep = 20f;
        private const float CursorLeft = 76f;
        private const float HintTop = 158f;

        // The gamepad notice: the card the game's own menu draws
        // (VrHudBuilder.NoticeChrome), laid out inside this panel instead.
        private const float NoticeLeft = 44f, NoticeTop = 30f;
        private const float NoticeWidth = 232f, NoticeHeight = 118f;
        private const float NoticeTitleTop = 34f, NoticeRuleTop = 52f;
        private const float NoticeBodyTop = 60f, NoticeBodyStep = 16f;
        private const float NoticeButtonTop = 124f;
        // A line wider than this would run over the card's frame.
        private const float NoticeTextWidth = 196f;

        [MenuItem("Doom/Launcher/Bake Launcher", false, 40)]
        public static void BakeMenu()
        {
            Debug.Log("[Launcher] " + Build());
        }

        [MenuItem("Doom/Launcher/Build Package (iOS)", false, 41)]
        public static void BuildIosMenu()
        {
            Debug.Log("[Launcher] " + Pack(@"EtmrApps/build", IosAppId, BuildTarget.iOS));
        }

        [MenuItem("Doom/Launcher/Build Package (Android)", false, 42)]
        public static void BuildAndroidMenu()
        {
            Debug.Log("[Launcher] " + Pack(@"EtmrApps/build", AndroidAppId, BuildTarget.Android));
        }

        // ------------------------------------------------------------ prefabs

        /// <summary>Bakes the three launcher prefabs and returns what was written.</summary>
        public static string Build()
        {
            string wadPath = HudBuilder.DefaultWadPath;
            if (!File.Exists(wadPath)) throw new FileNotFoundException("WAD not found: " + wadPath);

            var sceneShader = Shader.Find(SceneShaderName);
            if (sceneShader == null)
                throw new InvalidOperationException(
                    "Shader '" + SceneShaderName + "' not found. Has Unity finished importing it?");
            var hudShader = Shader.Find(HudShaderName);
            if (hudShader == null)
                throw new InvalidOperationException(
                    "Shader '" + HudShaderName + "' not found. Run Doom/VR/Bake VR HUD first.");

            string textureFolder = MapBaker.GeneratedRoot + "/Hud/" + HudBuilder.DefaultWadKey;
            string materialFolder = textureFolder + "/Vr";
            string screenTexture = MapBaker.GeneratedRoot + "/App/DoomScreen.renderTexture";

            if (!AssetDatabase.IsValidFolder(textureFolder))
                throw new DirectoryNotFoundException(
                    textureFolder + " missing. Run Doom/Bake All first.");
            EnsureFolder(materialFolder);
            EnsureFolder(MapBaker.GeneratedRoot + "/App");

            var gfx = new DoomGraphics(new WadFile(wadPath));
            var quad = Resources.GetBuiltinResource<Mesh>("Quad.fbx");
            if (quad == null) throw new InvalidOperationException("Built-in Quad mesh not found");

            var c = new Context
            {
                Quad = quad,
                HudShader = hudShader,
                SceneShader = sceneShader,
                TextureFolder = textureFolder,
                MaterialFolder = materialFolder,
            };

            // The room the launcher opens in: E1M1's own walls and flats.
            string hub = HubBuilder.Build();

            // The music: one prefab per track, each with a looping AudioSource.
            // The platform's own audio call cannot loop, stop or set a volume,
            // which is why the game drives these sources from Lua.
            string music = MusicBaker.BuildPrefabs(wadPath);

            // Labels the panel needs that no other builder bakes. They are
            // pictures, not text: the panel is the same kind of quad wall the
            // menu is, and the device has no font machinery. The face is the
            // same Inter the VR menu uses, because these words are Russian.
            var labels = new Dictionary<string, string>
            {
                { "TXT_LAUNCH_MODE_VR", "РЕЖИМ: VR" },
                { "TXT_LAUNCH_MODE_SCREEN", "РЕЖИМ: ЭКРАН" },
                { "TXT_LAUNCH_START", "СТАРТ" },
                { "TXT_LAUNCH_QUIT", "ВЫХОД" },
                { "TXT_LAUNCH_SUBTITLE", "LDOOM E1M1" },
                { "TXT_LAUNCH_HINT", "СТИК ВЫБОР  A СТАРТ" },

                // The controls notice. It is the first page of the app, shown
                // before the player chooses VR or SCREEN, and the lobby has no
                // font prefab to write with — so each language is baked as its
                // own page and the script shows the one the settings ask for.
                // Gestures work in VR now, so the notice says how to play
                // either way instead of claiming a gamepad is the only way.
                { "TXT_NOTICE_TITLE_EN", "CONTROLS" },
                { "TXT_NOTICE_LINE1_EN", "GAMEPAD OR VR GESTURES:" },
                { "TXT_NOTICE_LINE2_EN", "LEFT PALM - WALK/RUN;" },
                { "TXT_NOTICE_LINE3_EN", "RIGHT FIST - FIRE;" },
                { "TXT_NOTICE_LINE4_EN", "OK - USE. HOLD OK - WEAPON." },
                { "TXT_NOTICE_OK_EN", "OK" },
                { "TXT_NOTICE_TITLE_RU", "УПРАВЛЕНИЕ" },
                { "TXT_NOTICE_LINE1_RU", "ГЕЙМПАД ИЛИ ЖЕСТЫ VR:" },
                { "TXT_NOTICE_LINE2_RU", "ЛЕВАЯ ЛАДОНЬ - ХОД/БЕГ;" },
                { "TXT_NOTICE_LINE3_RU", "ПРАВЫЙ КУЛАК - ОГОНЬ;" },
                { "TXT_NOTICE_LINE4_RU", "OK - ДЕЙСТВИЕ, ДЕРЖАТЬ - ОРУЖИЕ." },
                { "TXT_NOTICE_OK_RU", "ПОНЯТНО" },
            };

            // The notice's title is set larger than its lines, as in the menu.
            var caps = new Dictionary<string, float>
            {
                { "TXT_NOTICE_TITLE_EN", 11f },
                { "TXT_NOTICE_TITLE_RU", 11f },
            };

            var scales = new Dictionary<string, float>();
            foreach (var pair in labels)
            {
                float scale;
                float cap;
                caps.TryGetValue(pair.Key, out cap);
                var tex = VrFontBuilder.Compose(pair.Value, out scale, cap > 0f ? cap : 9f);

                // A notice line is the widest text the panel carries: one that
                // would poke through the frame is set smaller instead.
                if (pair.Key.StartsWith("TXT_NOTICE_") && tex.width * scale > NoticeTextWidth)
                    scale = NoticeTextWidth / tex.width;

                HudBuilder.ImportTexture(tex, pair.Key, textureFolder);
                scales[pair.Key] = scale;

                // Text is anti-aliased; the WAD pictures keep their pixel edges.
                var asset = AssetDatabase.LoadAssetAtPath<Texture2D>(
                    textureFolder + "/" + pair.Key + ".asset");
                if (asset != null)
                {
                    asset.filterMode = FilterMode.Bilinear;
                    asset.wrapMode = TextureWrapMode.Clamp;
                    EditorUtility.SetDirty(asset);
                }
            }
            AssetDatabase.SaveAssets();

            string panel = BuildPanel(c, scales);
            string screen = BuildScreen(c, screenTexture);
            string launcher = BuildLauncher(c);
            AssetDatabase.SaveAssets();
            return launcher + " | " + panel + " | " + screen + " | " + hub + " | " + music;
        }

        private static string BuildPanel(Context c, Dictionary<string, float> scales)
        {
            var root = new GameObject(PanelName);
            try
            {
                var panel = new GameObject("Panel").transform;
                panel.SetParent(root.transform, false);

                // A plate rather than a full-screen dim: the room stays visible
                // round the edges, which is the point of having one.
                var plate = Material(c, "LauncherPlate", null, QueueDim, new Color(0.05f, 0.06f, 0.09f, 0.88f));
                Quad(c, panel, "Plate", plate, PlateLeft, PlateTop, PlateWidth, PlateHeight, 0f, true);

                Title(c, panel, "M_DOOM", TitleTop);
                Label(c, panel, "Subtitle", "TXT_LAUNCH_SUBTITLE", SubtitleTop, true, true, scales["TXT_LAUNCH_SUBTITLE"]);

                // The mode row is two pictures; the script shows the armed one.
                // VR is armed when the app opens, so that picture is the one baked
                // visible — the other would otherwise be drawn on top of it.
                Row(c, panel, "ModeVr", "TXT_LAUNCH_MODE_VR", 0, scales["TXT_LAUNCH_MODE_VR"]);
                Row(c, panel, "ModeScreen", "TXT_LAUNCH_MODE_SCREEN", 0, scales["TXT_LAUNCH_MODE_SCREEN"], false, false);
                Row(c, panel, "Start", "TXT_LAUNCH_START", 1, scales["TXT_LAUNCH_START"]);
                Row(c, panel, "Quit", "TXT_LAUNCH_QUIT", 2, scales["TXT_LAUNCH_QUIT"]);

                Label(c, panel, "Hint", "TXT_LAUNCH_HINT", HintTop, true, true, scales["TXT_LAUNCH_HINT"]);

                // Shown first, before the mode list: the headset and the hands
                // are not a controller, and the player should know that before
                // choosing how to play.
                BuildNotice(c, panel, scales);

                string path = MapBaker.GeneratedRoot + "/App/" + PanelName + ".prefab";
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, path);
                if (prefab == null) throw new InvalidOperationException("Failed to save " + path);
                return path + " (" + root.GetComponentsInChildren<MeshRenderer>(true).Length + " quads)";
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        /// <summary>
        /// The controls notice as a card of its own, one page per language.
        /// The card and its frame sit in QueueDim, under the labels in QueueMenu,
        /// so their translucency can never draw over a word whatever the distance.
        /// Hidden at bake time: the script raises it as the lobby's first page
        /// and lowers it when the player has read it, so the mode list is never
        /// reached before the warning.
        /// </summary>
private static void BuildNotice(Context c, Transform panel, Dictionary<string, float> scales)
        {
            var notice = new GameObject("Notice").transform;
            notice.SetParent(panel, false);

            var white = WhiteTexture(c);
            var card = Material(c, "LauncherCard", white, QueueDim,
                new Color(0.04f, 0.035f, 0.03f, 0.93f));
            Quad(c, notice, "Card", card, NoticeLeft, NoticeTop, NoticeWidth, NoticeHeight, 0f, true);

            var edge = Material(c, "LauncherEdge", white, QueueDim,
                new Color(0.74f, 0.58f, 0.24f, 0.95f));
            const float t = 3f;
            Quad(c, notice, "EdgeTop", edge, NoticeLeft, NoticeTop, NoticeWidth, t, 0f, true);
            Quad(c, notice, "EdgeBottom", edge, NoticeLeft, NoticeTop + NoticeHeight - t,
                 NoticeWidth, t, 0f, true);
            Quad(c, notice, "EdgeLeft", edge, NoticeLeft, NoticeTop + t,
                 t, NoticeHeight - 2f * t, 0f, true);
            Quad(c, notice, "EdgeRight", edge, NoticeLeft + NoticeWidth - t, NoticeTop + t,
                 t, NoticeHeight - 2f * t, 0f, true);
            Quad(c, notice, "Rule", edge, NoticeLeft + 22f, NoticeRuleTop,
                 NoticeWidth - 44f, 1.5f, 0f, true);

            foreach (var lang in new[] { "EN", "RU" })
            {
                var page = new GameObject(lang).transform;
                page.SetParent(notice, false);

                Label(c, page, "Title", "TXT_NOTICE_TITLE_" + lang, NoticeTitleTop,
                      true, true, scales["TXT_NOTICE_TITLE_" + lang]);
                for (int i = 0; i < 4; i++)
                {
                    string line = "TXT_NOTICE_LINE" + (i + 1) + "_" + lang;
                    Label(c, page, "Line" + (i + 1), line,
                          NoticeBodyTop + i * NoticeBodyStep, true, true, scales[line]);
                }
                Label(c, page, "Ok", "TXT_NOTICE_OK_" + lang, NoticeButtonTop,
                      true, true, scales["TXT_NOTICE_OK_" + lang]);

                // Both pages are baked; the script shows exactly one of them.
                page.gameObject.SetActive(lang == "EN");
            }

            notice.gameObject.SetActive(false);
        }

        /// <summary>
        /// One white picture: the base the flat colours are tinted over. A
        /// material with no texture samples as fully transparent on the device,
        /// which is why the card and its frame cannot simply be plain colours.
        /// </summary>
        private static Texture2D WhiteTexture(Context c)
        {
            string path = c.TextureFolder + "/VrWhite.asset";
            var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (tex != null) return tex;

            var source = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            var pixels = new Color32[16];
            for (int i = 0; i < pixels.Length; i++) pixels[i] = new Color32(255, 255, 255, 255);
            source.SetPixels32(pixels);
            source.Apply(false, false);
            return HudBuilder.ImportTexture(source, "VrWhite", c.TextureFolder);
        }

        /// <summary>The flat screen: one quad showing the level camera's render texture.</summary>
        private static string BuildScreen(Context c, string renderTexturePath)
        {
            var rt = AssetDatabase.LoadAssetAtPath<RenderTexture>(renderTexturePath);
            if (rt == null)
                throw new FileNotFoundException(
                    renderTexturePath + " missing. Run WindowPrefabBuilder.BuildApp first.");

            var mat = Material(c, "LauncherScreen", rt, QueueScreen, Color.white);

            var root = new GameObject(ScreenName);
            try
            {
                root.transform.localScale = new Vector3(1f, 0.625f, 1f);
                root.AddComponent<MeshFilter>().sharedMesh = c.Quad;
                Configure(root.AddComponent<MeshRenderer>(), mat);

                string path = MapBaker.GeneratedRoot + "/App/" + ScreenName + ".prefab";
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, path);
                if (prefab == null) throw new InvalidOperationException("Failed to save " + path);
                return path;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        private static string BuildLauncher(Context c)
        {
            var lua = AssetDatabase.LoadAssetAtPath<TextAsset>(LauncherLuaPath);
            if (lua == null)
                throw new FileNotFoundException(
                    LauncherLuaPath + " is not imported as a TextAsset. Refresh the asset database.");

            var root = new GameObject(LauncherName);
            try
            {
                var lb = root.AddComponent<LuaBehaviour>();
                lb.luaScript = lua;
                lb.luaScriptName = "launcher";
                lb.id = "launcher";
                lb.callUpdate = true;

                // The kit quad is not drawn: the launcher copies its material
                // for the room's boxes, which is the only way to give a runtime
                // primitive a shader the device is known to carry (the probe
                // showed Shader.Find cannot see the project's own shaders).
                var kit = new GameObject("Kit");
                kit.transform.SetParent(root.transform, false);
                kit.AddComponent<MeshFilter>().sharedMesh = c.Quad;
                var color = Material(c, "LauncherColor", null, 2000, Color.white);
                Configure(kit.AddComponent<MeshRenderer>(), color);
                kit.SetActive(false);

                string path = MapBaker.GeneratedRoot + "/App/" + LauncherName + ".prefab";
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, path);
                if (prefab == null) throw new InvalidOperationException("Failed to save " + path);
                return path;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        // ------------------------------------------------------------ package

        /// <summary>
        /// Packs everything into outputRoot/appId: one bundle holding the
        /// launcher, both modes' quads and both levels, the manifest the platform
        /// reads, the scripts, the sounds and the level's music.
        /// </summary>
        public static string Pack(string outputRoot, string appId, BuildTarget buildTarget)
        {
            Build();

            var assets = new List<string>
            {
                MapBaker.GeneratedRoot + "/App/" + LauncherName + ".prefab",
                MapBaker.GeneratedRoot + "/App/" + PanelName + ".prefab",
                MapBaker.GeneratedRoot + "/App/" + ScreenName + ".prefab",
                MapBaker.GeneratedRoot + "/App/" + HubBuilder.PrefabName + ".prefab",
                VrAppBuilder.BuildPrefab(),
            };

            // The worlds, the bar, the menu, the font, the runtime templates and
            // the effects: the same set the VR package carried, because the game
            // is the same script and now runs in both modes.
            string[] required =
            {
                MapBaker.GeneratedRoot + "/App/" + WindowPrefabBuilder.MainWorldName + ".prefab",
            };
            foreach (string path in required)
                if (AssetDatabase.LoadAssetAtPath<GameObject>(path) == null)
                    throw new FileNotFoundException(
                        "Prefab missing: " + path + ". Run WindowPrefabBuilder.BuildApp first.");
            assets.AddRange(required);

            foreach (string extra in new[]
                     {
                         WindowPrefabBuilder.TestWorldName,
                         WindowPrefabBuilder.DmWorldName,
                         VrHudBuilder.HudName,
                         VrHudBuilder.MenuName,
                         VrHudBuilder.FontName,
                         RtTemplateBuilder.PrefabName,
                     })
            {
                string path = MapBaker.GeneratedRoot + "/App/" + extra + ".prefab";
                if (AssetDatabase.LoadAssetAtPath<GameObject>(path) != null) assets.Add(path);
                else Debug.LogWarning("[Launcher] no " + path + "; that part will be missing");
            }

            foreach (string fx in VrFxBuilder.PrefabNames)
            {
                string path = MapBaker.GeneratedRoot + "/App/" + fx + ".prefab";
                if (AssetDatabase.LoadAssetAtPath<GameObject>(path) != null) assets.Add(path);
                else Debug.LogWarning("[Launcher] no " + path + "; run Doom/VR/Bake VR Effects");
            }

            // The music prefabs drag their AudioClips in as dependencies.
            // Both engines travel: DoomMusic_<lump> (FM) and
            // DoomMusicSoft_<lump> (the options page picks between them).
            foreach (string lump in MusicBaker.Tracks)
            {
                string path = MapBaker.GeneratedRoot + "/App/" +
                              MusicBaker.PrefabName(lump) + ".prefab";
                if (AssetDatabase.LoadAssetAtPath<GameObject>(path) != null) assets.Add(path);
                else Debug.LogWarning("[Launcher] no " + path + "; the track will be silent");

                string softPath = MapBaker.GeneratedRoot + "/App/DoomMusicSoft_" + lump + ".prefab";
                if (AssetDatabase.LoadAssetAtPath<GameObject>(softPath) != null) assets.Add(softPath);
                else Debug.LogWarning("[Launcher] no " + softPath + "; the soft engine falls back to FM");
            }

            string appDir = Path.Combine(outputRoot, appId);
            Directory.CreateDirectory(appDir);

            var build = new AssetBundleBuild
            {
                assetBundleName = BundleAssetName,
                assetNames = assets.ToArray(),
            };

            string tmp = FileUtil.GetUniqueTempPathInProject();
            Directory.CreateDirectory(tmp);
            try
            {
                var manifest = BuildPipeline.BuildAssetBundles(
                    tmp, new[] { build }, BuildAssetBundleOptions.ChunkBasedCompression, buildTarget);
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

            // Both scripts loose as well as inside the bundle: cheap, and it is
            // how the window package always shipped doom.lua.
            File.Copy("Assets/Doom/Lua/doom.lua", Path.Combine(appDir, "doom.lua"), true);
            File.Copy(LauncherLuaPath, Path.Combine(appDir, "launcher.lua"), true);

            File.WriteAllText(Path.Combine(appDir, "app.json"), BuildManifest(appId, buildTarget));
            string sounds = SoundBaker.Export(HudBuilder.DefaultWadPath, Path.Combine(appDir, "sounds"));
            // Music travels inside the bundle now (AudioClip inside the prefab);
            // the old music/ folder of raw WAVs is no longer written.
            string music = "music in bundle: " + string.Join(", ", MusicBaker.Tracks);

            long bundleBytes = new FileInfo(Path.Combine(appDir, "bundle")).Length;
            return appDir + "|" + bundleBytes + "|" + sounds + "|" + music;
        }

        private static string BuildManifest(string appId, BuildTarget buildTarget)
        {
            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine("  \"id\": \"" + appId + "\",");
            sb.AppendLine("  \"name\": \"LDoom\",");
            sb.AppendLine("  \"version\": \"1.0.0\",");
            sb.AppendLine("  \"author\": \"DoomETMR\",");
            sb.AppendLine("  \"description\": \"LDoom - Knee-Deep in Lua. Freedoom Phase 1 with its rules in Lua: a lobby picks VR or the flat screen; the old windowed picture is the SCREEN mode.\",");
            sb.AppendLine("  \"type\": \"bundle\",");
            sb.AppendLine("  \"display\": \"scene\",");
            sb.AppendLine("  \"entry\": \"\",");
            sb.AppendLine("  \"entryPrefab\": \"" + LauncherName + "\",");
            sb.AppendLine("  \"minApiVersion\": 2,");
            if (!string.IsNullOrEmpty(PhotonAppId))
                sb.AppendLine("  \"photonAppId\": \"" + PhotonAppId + "\",");
            // scene: the room, the level and the screen quad round the head.
            // input: the head pose and the gamepad. audio: the sounds.
            // multiplayer: Photon deathmatch. unsafe_execution: CS.UnityEngine.Input and the file write.
            sb.AppendLine("  \"permissions\": [\"scene\", \"input\", \"audio\", \"multiplayer\", \"unsafe_execution\"],");
            sb.AppendLine("  \"sdkVersion\": \"0.1.0\",");
            sb.AppendLine("  \"unityVersion\": \"" + Application.unityVersion + "\",");
            sb.AppendLine("  \"buildTarget\": \"" + buildTarget + "\"");
            sb.AppendLine("}");
            return sb.ToString();
        }

        // ------------------------------------------------------------ pieces

        private static void Title(Context c, Transform parent, string texture, float top)
        {
            var mat = Textured(c, texture, QueueMenu);
            if (mat == null || mat.mainTexture == null) return;
            float w = mat.mainTexture.width;
            float h = mat.mainTexture.height;
            Quad(c, parent, "Title", mat, 160f - w * 0.5f, top, w, h, 0f, true);
        }

        /// <summary>
        /// A composed label centred on the screen; its object name is the row's.
        /// <paramref name="active"/> false bakes it hidden: the mode row has two
        /// pictures in one slot and the script shows the armed one.
        /// </summary>
        private static GameObject Label(
            Context c, Transform parent, string name, string texture, float top, bool centred,
            bool active = true, float screenScale = 1f)
        {
            var mat = Textured(c, texture, QueueMenu);
            if (mat == null || mat.mainTexture == null) return null;
            float w = mat.mainTexture.width * screenScale;
            float h = mat.mainTexture.height * screenScale;
            float x = centred ? 160f - w * 0.5f : RowLeft;
            return Quad(c, parent, name, mat, x, top, w, h, 0f, active);
        }

        /// <summary>
        /// One selectable row, with its skull cursor as a separate quad. The mode
        /// row is two rows in one slot, so its second picture sets
        /// <paramref name="cursor"/> false — one skull serves both.
        /// </summary>
        private static void Row(
            Context c, Transform parent, string name, string texture, int index,
            float screenScale, bool active = true, bool cursor = true)
        {
            float top = RowFirstTop + index * RowStep;
            Label(c, parent, name, texture, top, false, active, screenScale);

            if (!cursor) return;
            var skull = Textured(c, "M_SKULL1", QueueCursor);
            if (skull == null || skull.mainTexture == null) return;
            float sw = skull.mainTexture.width;
            float sh = skull.mainTexture.height;
            Quad(c, parent, "Cursor" + index, skull,
                CursorLeft - sw * 0.5f, top + 8f - sh * 0.5f, sw, sh, 0f, index == 0);
        }

        private static GameObject Quad(
            Context c, Transform parent, string name, Material mat,
            float x, float top, float w, float h, float z, bool active)
        {
            if (mat == null || w <= 0f || h <= 0f) return null;

            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = new Vector3(
                (x + w * 0.5f - 160f) * Px, (100f - (top + h * 0.5f)) * Px, z);
            go.transform.localScale = new Vector3(w * Px, h * Px, 1f);
            go.AddComponent<MeshFilter>().sharedMesh = c.Quad;
            Configure(go.AddComponent<MeshRenderer>(), mat);
            go.SetActive(active);
            return go;
        }

        /// <summary>
        /// One material for one texture. A null texture is a flat colour. The
        /// room material uses Doom/SceneUnlit (depth-tested, tinted); everything
        /// on the panel uses Doom/HudUnlit, which draws over the level.
        /// </summary>
        private static Material Material(
            Context c, string name, Texture texture, int queue, Color color)
        {
            bool scene = name == "LauncherColor";
            string path = c.MaterialFolder + "/" + name + ".mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat == null)
            {
                mat = new Material(scene ? c.SceneShader : c.HudShader) { name = name };
                AssetDatabase.CreateAsset(mat, path);
            }
            mat.shader = scene ? c.SceneShader : c.HudShader;
            mat.mainTexture = texture;
            mat.color = color;
            mat.renderQueue = queue;
            EditorUtility.SetDirty(mat);
            return mat;
        }

        /// <summary>One material for one baked texture, by name.</summary>
        private static Material Textured(Context c, string textureName, int queue)
        {
            if (string.IsNullOrEmpty(textureName)) return null;

            string texturePath = c.TextureFolder + "/" + textureName + ".asset";
            var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(texturePath);
            if (tex == null)
            {
                Debug.LogWarning("[Launcher] texture '" + texturePath + "' missing; that slot stays empty");
                return null;
            }
            return Material(c, textureName, tex, queue, Color.white);
        }

        private static void Configure(MeshRenderer r, Material mat)
        {
            r.sharedMaterial = mat;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
            r.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            r.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
        }

        private static void EnsureFolder(string assetPath)
        {
            if (AssetDatabase.IsValidFolder(assetPath)) return;
            string parent = Path.GetDirectoryName(assetPath).Replace('\\', '/');
            string leaf = Path.GetFileName(assetPath);
            if (!AssetDatabase.IsValidFolder(parent)) EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, leaf);
        }

        private sealed class Context
        {
            public Mesh Quad;
            public Shader HudShader;
            public Shader SceneShader;
            public string TextureFolder;
            public string MaterialFolder;
        }
    }
}