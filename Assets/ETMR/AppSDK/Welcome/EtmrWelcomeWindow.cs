#if UNITY_EDITOR
using System;
using UnityEditor;
using UnityEngine;

namespace ETMR.AppSDK.Editor
{
    /// <summary>
    /// Окно-приветствие ETMR App SDK. Всплывает один раз после импорта
    /// пакета (как setup-визард в Photon), проверяет наличие XLua и
    /// объясняет, что делать дальше. Открыть снова: ETMR → Welcome.
    /// </summary>
    [InitializeOnLoad]
    public class EtmrWelcomeWindow : EditorWindow
    {
        private const string ShownKey = "ETMR_Welcome_Shown_v1";
        private const string DocsHint = "Assets/ETMR/AppSDK/README.md";

        static EtmrWelcomeWindow()
        {
            // Откладываем до завершения загрузки редактора, иначе окно может не открыться.
            EditorApplication.delayCall += MaybeShowOnce;
        }

        private static void MaybeShowOnce()
        {
            if (!EditorPrefs.GetBool(ShownKey, false))
            {
                EditorPrefs.SetBool(ShownKey, true);
                Open();
            }
        }

        [MenuItem("ETMR/Welcome")]
        public static void Open()
        {
            var w = GetWindow<EtmrWelcomeWindow>(true, "ETMR · App SDK");
            w.minSize = new Vector2(460, 420);
            w.maxSize = new Vector2(460, 620);
        }

        private static bool XLuaInstalled()
        {
            // Ищем тип XLua.LuaEnv в любой загруженной сборке.
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try { if (asm.GetType("XLua.LuaEnv") != null) return true; }
                catch { }
            }
            return false;
        }

        private Vector2 _scroll;

        private void OnGUI()
        {
            _scroll = EditorGUILayout.BeginScrollView(_scroll);

            EditorGUILayout.Space(8);
            var title = new GUIStyle(EditorStyles.boldLabel) { fontSize = 18 };
            EditorGUILayout.LabelField("ETMR App SDK", title);
            EditorGUILayout.LabelField("Создание Unity-приложений для EnjoyTheMR", EditorStyles.miniLabel);
            EditorGUILayout.Space(10);

            // --- Проверка зависимостей ---
            EditorGUILayout.LabelField("Требования", EditorStyles.boldLabel);
            bool xlua = XLuaInstalled();
            var box = new GUIStyle(EditorStyles.helpBox);
            using (new EditorGUILayout.VerticalScope(box))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField(xlua ? "✅" : "❌", GUILayout.Width(22));
                    EditorGUILayout.LabelField("XLua", EditorStyles.boldLabel, GUILayout.Width(60));
                    EditorGUILayout.LabelField(xlua ? "установлен" : "НЕ найден — SDK не скомпилируется");
                }
                if (!xlua)
                {
                    EditorGUILayout.Space(4);
                    EditorGUILayout.LabelField(
                        "Установи XLua до использования SDK:\n" +
                        "• GitHub: Tencent/xLua → импортируй как .unitypackage,\n" +
                        "  либо через UPM (если настроен реестр).",
                        EditorStyles.wordWrappedMiniLabel);
                    if (GUILayout.Button("Открыть страницу XLua (GitHub)"))
                        Application.OpenURL("https://github.com/Tencent/xLua");
                }
            }

            EditorGUILayout.Space(12);
            EditorGUILayout.LabelField("С чего начать", EditorStyles.boldLabel);
            EditorGUILayout.LabelField(
                "1. Создай префаб приложения, повесь компонент LuaBehaviour\n" +
                "    и укажи Lua-скрипт (например main).\n\n" +
                "2. Тест в редакторе: на пустой сцене создай GameObject и\n" +
                "    повесь EtmrSimulatorHost. Перетащи префаб на сцену → Play.\n" +
                "    Увидишь работу приложения с мок-EMRAPI (Scene/UI — реальные).\n\n" +
                "3. Сборка: меню ETMR → Build App Bundle. Получишь папку с\n" +
                "    файлами bundle + app.json.",
                EditorStyles.wordWrappedLabel);

            EditorGUILayout.Space(10);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Build App Bundle", GUILayout.Height(28)))
                    EditorApplication.ExecuteMenuItem("ETMR/Build App Bundle");
                if (GUILayout.Button("README", GUILayout.Height(28)))
                {
                    var obj = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(DocsHint);
                    if (obj != null) AssetDatabase.OpenAsset(obj);
                    else EditorUtility.DisplayDialog("ETMR", "README не найден по пути:\n" + DocsHint, "OK");
                }
            }

            EditorGUILayout.Space(14);
            if (GUILayout.Button("Понятно, закрыть"))
                Close();

            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField("Открыть снова: меню ETMR → Welcome", EditorStyles.centeredGreyMiniLabel);

            EditorGUILayout.EndScrollView();
        }
    }
}
#endif