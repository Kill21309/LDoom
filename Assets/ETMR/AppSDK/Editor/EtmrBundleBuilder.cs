#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace ETMR.AppSDK.Editor
{
    /// <summary>
    /// Сборщик ETMR-приложения (Unity-режим) → папка с bundle + app.json (+ icon.png,
    /// + опц. Lua-файлы). Меню: ETMR → Build App Bundle. БЕЗ EMR-шифрования.
    ///
    /// Возможности:
    ///  • несколько сцен = несколько префабов в ОДНОМ бандле (грузятся из Lua
    ///    через EMRAPI.Bundle.Instantiate("ИмяПрефаба"));
    ///  • иконка приложения (icon.png);
    ///  • разрешения (permissions[] в app.json): network, unsafe_execution, multiplayer;
    ///  • мультиплеер: photonAppId / photonVoiceAppId / photonRegion (Photon Realtime + Voice);
    ///  • папка доп. Lua-файлов (для скриптов, грузимых по имени, а не как TextAsset).
    /// </summary>
    public class EtmrBundleBuilder : EditorWindow
    {
        private const string BundleAssetName = "bundle";
        private const string SdkVersion = "0.1.0";

        // --- контент ---
        private GameObject _entryPrefab;
        private readonly List<GameObject> _extraPrefabs = new List<GameObject>(); // доп. сцены в том же бандле
        private int _displayMode = 0; // 0 scene, 1 window
        private int _winW = 500; // window-режим: ширина окна (UI-единицы)
        private int _winH = 400; // window-режим: высота окна (UI-единицы)
        private static readonly string[] DisplayModes = { "scene (3D в пространстве)", "window (плоское окно)" };

        // --- метаданные ---
        private string _appId = "com.author.myapp";
        private string _appName = "My App";
        private string _appVersion = "1.0.0";
        private string _author = "";
        private string _description = "";
        private int _minApiVersion = 1;
        private string _entryLua = ""; // опц. Lua-entry (folder-стиль), обычно пусто для Unity-приложений

        // --- иконка / разрешения / скрипты ---
        private Texture2D _icon;
        private bool _permNetwork = false;
        private bool _permUnsafe = false;
        private DefaultAsset _luaFolder; // папка с .lua / .lua.txt файлами (опц.)

        // --- мультиплеер (Photon) ---
        private bool _multiplayer = false;   // флаг: включает EMRLAPI.Multiplayer + голос
        private string _photonAppId = "";    // Photon Realtime AppId (dashboard → Create App → Realtime)
        private string _photonVoiceAppId = ""; // Photon Voice AppId (Create App → Voice); пусто = голос недоступен
        private int _photonRegion = 0;       // индекс в PhotonRegions (0 = eu)
        private static readonly string[] PhotonRegions = { "eu", "us", "asia", "jp", "sa", "kr", "in" };

        private string _outputRoot = "";
        private Vector2 _scroll;

        [MenuItem("ETMR/Build App Bundle")]
        public static void Open()
        {
            var w = GetWindow<EtmrBundleBuilder>(true, "ETMR · Build App Bundle");
            w.minSize = new Vector2(460, 560);
        }

        private void OnGUI()
        {
            _scroll = EditorGUILayout.BeginScrollView(_scroll);

            EditorGUILayout.LabelField("Контент", EditorStyles.boldLabel);
            _entryPrefab = (GameObject)EditorGUILayout.ObjectField(
                new GUIContent("Entry Prefab", "Стартовый префаб (первая сцена). scene: любой 3D-префаб. window: UI-префаб (RectTransform)."),
                _entryPrefab, typeof(GameObject), false);

            // Доп. префабы (мульти-сцена)
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField(new GUIContent("Доп. сцены (префабы в том же бандле)",
                "Грузятся из Lua: EMRAPI.Bundle.Instantiate(\"ИмяПрефаба\")."));
            for (int i = 0; i < _extraPrefabs.Count; i++)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    _extraPrefabs[i] = (GameObject)EditorGUILayout.ObjectField(_extraPrefabs[i], typeof(GameObject), false);
                    if (GUILayout.Button("−", GUILayout.Width(24))) { _extraPrefabs.RemoveAt(i); i--; }
                }
            }
            if (GUILayout.Button("+ добавить сцену", GUILayout.Width(160))) _extraPrefabs.Add(null);

            EditorGUILayout.Space(6);
            _displayMode = EditorGUILayout.Popup(new GUIContent("Display Mode"), _displayMode, DisplayModes);
            if (_displayMode == 1)
            {
                EditorGUILayout.HelpBox("window: Entry Prefab — UI-префаб (корень RectTransform), растянется на Content окна.", MessageType.None);
                using (new EditorGUILayout.HorizontalScope())
                {
                    _winW = EditorGUILayout.IntField(new GUIContent("Размер окна  W"), _winW);
                    _winH = EditorGUILayout.IntField(new GUIContent("H"), _winH);
                }
                EditorGUILayout.HelpBox("Габарит окна в UI-единицах (по умолч. 500×400). Заголовок ~40 и отступы ~5 уменьшают видимую зону Content. Любые пропорции: широкое 800×400, вертикальное 400×700 и т.д.", MessageType.None);
            }

            EditorGUILayout.Space(10);
            EditorGUILayout.LabelField("Метаданные", EditorStyles.boldLabel);
            _appId      = EditorGUILayout.TextField("App Id", _appId);
            _appName    = EditorGUILayout.TextField("Name", _appName);
            _appVersion = EditorGUILayout.TextField("Version", _appVersion);
            _author     = EditorGUILayout.TextField("Author", _author);
            _minApiVersion = EditorGUILayout.IntField(new GUIContent("Min API Version"), _minApiVersion);
            EditorGUILayout.LabelField("Description");
            _description = EditorGUILayout.TextArea(_description, GUILayout.Height(40));
            _entryLua = EditorGUILayout.TextField(new GUIContent("Entry Lua (опц.)",
                "Имя Lua-entry для folder-стиля. Для Unity-приложений оставь пустым (логика в LuaBehaviour)."), _entryLua);

            EditorGUILayout.Space(10);
            EditorGUILayout.LabelField("Иконка", EditorStyles.boldLabel);
            _icon = (Texture2D)EditorGUILayout.ObjectField(
                new GUIContent("Icon (PNG)", "Сохранится как icon.png в папке приложения."),
                _icon, typeof(Texture2D), false);

            EditorGUILayout.Space(10);
            EditorGUILayout.LabelField("Разрешения", EditorStyles.boldLabel);
            _permNetwork = EditorGUILayout.ToggleLeft("network — доступ к сети", _permNetwork);
            _permUnsafe  = EditorGUILayout.ToggleLeft("unsafe_execution — небезопасное выполнение", _permUnsafe);
            _multiplayer = EditorGUILayout.ToggleLeft(new GUIContent("multiplayer — онлайн (Photon Realtime + Voice)",
                "Добавляет право multiplayer и поля photonAppId/photonVoiceAppId/photonRegion в app.json."), _multiplayer);

            if (_multiplayer)
            {
                EditorGUILayout.Space(4);
                EditorGUILayout.LabelField("Photon (dashboard.photonengine.com)", EditorStyles.boldLabel);
                _photonAppId = EditorGUILayout.TextField(new GUIContent("Realtime AppId",
                    "App типа Realtime (создаётся отдельно в дашборде). Без него мультиплеер не подключится."), _photonAppId);
                _photonVoiceAppId = EditorGUILayout.TextField(new GUIContent("Voice AppId (опц.)",
                    "App типа Voice для голосового чата. Пусто — голос недоступен, EMRAPI.Multiplayer:SetVoiceEnabled вернёт ошибку."), _photonVoiceAppId);
                _photonRegion = EditorGUILayout.Popup(new GUIContent("Region",
                    "Должен быть ОДИНАКОВЫМ у всех игроков (и Realtime, и Voice), иначе они не найдут друг друга."), _photonRegion, PhotonRegions);
                EditorGUILayout.HelpBox("Голос ходит в отдельную комнату <имя>_voice_ с отдельным Voice AppId. Регион фиксируется, чтобы комната была одна у всех.", MessageType.None);
            }

            EditorGUILayout.Space(10);
            EditorGUILayout.LabelField("Доп. Lua-файлы (опц.)", EditorStyles.boldLabel);
            _luaFolder = (DefaultAsset)EditorGUILayout.ObjectField(
                new GUIContent("Lua Scripts Folder", "Папка с .lua/.lua.txt — скопируется в приложение для загрузки по имени (require/entry). Скрипты, прикреплённые к LuaBehaviour как TextAsset, и так уже в бандле."),
                _luaFolder, typeof(DefaultAsset), false);

            EditorGUILayout.Space(10);
            using (new EditorGUILayout.HorizontalScope())
            {
                _outputRoot = EditorGUILayout.TextField("Output Folder", _outputRoot);
                if (GUILayout.Button("...", GUILayout.Width(30)))
                {
                    var picked = EditorUtility.OpenFolderPanel("Куда сложить приложение", _outputRoot, "");
                    if (!string.IsNullOrEmpty(picked)) _outputRoot = picked;
                }
            }

            EditorGUILayout.Space(6);
            EditorGUILayout.HelpBox(
                "В РЕДАКТОРЕ приложения сканируются ТОЛЬКО из <проект>/TestApps.\n" +
                "Этот проект: " + System.IO.Path.GetFullPath(System.IO.Path.Combine(Application.dataPath, "..")) + "\n" +
                "Target: " + EditorUserBuildSettings.activeBuildTarget + " · Unity: " + Application.unityVersion,
                MessageType.Info);

            GUI.enabled = _entryPrefab != null && !string.IsNullOrEmpty(_appId) && !string.IsNullOrEmpty(_outputRoot);
            if (GUILayout.Button("Build", GUILayout.Height(34))) Build();
            GUI.enabled = true;

            EditorGUILayout.EndScrollView();
        }

        private void Build()
        {
            string entryPath = AssetDatabase.GetAssetPath(_entryPrefab);
            if (string.IsNullOrEmpty(entryPath))
            {
                EditorUtility.DisplayDialog("ETMR", "Entry Prefab должен быть ассетом в проекте.", "OK");
                return;
            }

            string appDir = Path.Combine(_outputRoot, _appId);
            Directory.CreateDirectory(appDir);

            // 1) собираем имена ассетов: entry + доп. префабы (все в один бандл)
            var assetNames = new List<string> { entryPath };
            foreach (var p in _extraPrefabs)
            {
                if (p == null) continue;
                string ap = AssetDatabase.GetAssetPath(p);
                if (!string.IsNullOrEmpty(ap) && !assetNames.Contains(ap)) assetNames.Add(ap);
            }

            // 2) сборка бандла во временную папку
            string tmp = FileUtil.GetUniqueTempPathInProject();
            Directory.CreateDirectory(tmp);
            var build = new AssetBundleBuild
            {
                assetBundleName = BundleAssetName,
                assetNames = assetNames.ToArray()
            };
            BuildPipeline.BuildAssetBundles(tmp, new[] { build },
                BuildAssetBundleOptions.ChunkBasedCompression,
                EditorUserBuildSettings.activeBuildTarget);

            string srcBundle = Path.Combine(tmp, BundleAssetName);
            if (!File.Exists(srcBundle))
            {
                EditorUtility.DisplayDialog("ETMR", "Сборка бандла не удалась.", "OK");
                return;
            }
            File.Copy(srcBundle, Path.Combine(appDir, "bundle"), true);

            // 3) иконка → icon.png
            if (_icon != null) CopyIcon(appDir);

            // 4) доп. Lua-файлы → в корень приложения (.lua.txt -> .lua)
            int luaCopied = 0;
            if (_luaFolder != null) luaCopied = CopyLuaFolder(appDir);

            // 5) permissions[]
            var perms = new List<string>();
            if (_permNetwork) perms.Add("network");
            if (_permUnsafe)  perms.Add("unsafe_execution");
            if (_multiplayer) perms.Add("multiplayer");

            // 6) app.json
            File.WriteAllText(Path.Combine(appDir, "app.json"), BuildJson(perms));

            try { Directory.Delete(tmp, true); } catch { }

            Debug.Log("[ETMR] App built: " + appDir + " | scenes: " + assetNames.Count + " | lua-files: " + luaCopied);
            EditorUtility.RevealInFinder(appDir);
            EditorUtility.DisplayDialog("ETMR",
                "Готово!\n\n" + appDir +
                "\nСцен в бандле: " + assetNames.Count +
                "\nИконка: " + (_icon != null ? "да" : "нет") +
                "\nLua-файлов скопировано: " + luaCopied +
                "\nРазрешения: " + (perms.Count > 0 ? string.Join(", ", perms) : "—"),
                "OK");
        }

        private void CopyIcon(string appDir)
        {
            string iconSrc = AssetDatabase.GetAssetPath(_icon);
            string dst = Path.Combine(appDir, "icon.png");
            if (!string.IsNullOrEmpty(iconSrc) && iconSrc.ToLowerInvariant().EndsWith(".png"))
            {
                File.Copy(iconSrc, dst, true); // прямой копир — без требований к Read/Write
            }
            else
            {
                try { File.WriteAllBytes(dst, _icon.EncodeToPNG()); }
                catch { Debug.LogWarning("[ETMR] Не удалось кодировать иконку. Включи Read/Write у текстуры или дай PNG."); }
            }
        }

        private int CopyLuaFolder(string appDir)
        {
            string folder = AssetDatabase.GetAssetPath(_luaFolder);
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return 0;
            int n = 0;
            foreach (var f in Directory.GetFiles(folder))
            {
                string name = Path.GetFileName(f);
                string lower = name.ToLowerInvariant();
                if (lower.EndsWith(".meta")) continue;
                if (!lower.EndsWith(".lua") && !lower.EndsWith(".lua.txt")) continue;
                // spawner.lua.txt -> spawner.lua
                string outName = name.EndsWith(".txt") ? name.Substring(0, name.Length - 4) : name;
                File.Copy(f, Path.Combine(appDir, outName), true);
                n++;
            }
            return n;
        }

        private string BuildJson(List<string> perms)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"id\": ").Append(Q(_appId)).Append(",\n");
            sb.Append("  \"name\": ").Append(Q(_appName)).Append(",\n");
            sb.Append("  \"version\": ").Append(Q(_appVersion)).Append(",\n");
            sb.Append("  \"author\": ").Append(Q(_author)).Append(",\n");
            sb.Append("  \"description\": ").Append(Q(_description)).Append(",\n");
            sb.Append("  \"display\": ").Append(Q(_displayMode == 1 ? "window" : "scene")).Append(",\n");
            sb.Append("  \"type\": \"bundle\",\n");
            sb.Append("  \"entry\": ").Append(Q(_entryLua)).Append(",\n");
            sb.Append("  \"entryPrefab\": ").Append(Q(_entryPrefab.name)).Append(",\n");
            sb.Append("  \"windowWidth\": ").Append(_displayMode == 1 ? _winW : 0).Append(",\n");
            sb.Append("  \"windowHeight\": ").Append(_displayMode == 1 ? _winH : 0).Append(",\n");
            sb.Append("  \"minApiVersion\": ").Append(_minApiVersion).Append(",\n");
            // permissions array
            sb.Append("  \"permissions\": [");
            for (int i = 0; i < perms.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(Q(perms[i]));
            }
            sb.Append("],\n");
            sb.Append("  \"sdkVersion\": ").Append(Q(SdkVersion)).Append(",\n");
            sb.Append("  \"unityVersion\": ").Append(Q(Application.unityVersion)).Append(",\n");
            // Photon-поля: только при включённом мультиплеере.
            if (_multiplayer)
            {
                sb.Append("  \"photonAppId\": ").Append(Q(_photonAppId)).Append(",\n");
                if (!string.IsNullOrWhiteSpace(_photonVoiceAppId))
                    sb.Append("  \"photonVoiceAppId\": ").Append(Q(_photonVoiceAppId)).Append(",\n");
                sb.Append("  \"photonRegion\": ").Append(Q(PhotonRegions[_photonRegion])).Append(",\n");
            }
            sb.Append("  \"buildTarget\": ").Append(Q(EditorUserBuildSettings.activeBuildTarget.ToString())).Append("\n");
            sb.Append("}\n");
            return sb.ToString();
        }

        private static string Q(string s)
        {
            if (s == null) s = "";
            s = s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "");
            return "\"" + s + "\"";
        }
    }
}
#endif
