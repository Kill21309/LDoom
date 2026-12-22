#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace ETMR.AppSDK.Editor
{
    /// <summary>
    /// Экспорт SDK в .unitypackage для раздачи разработчикам.
    /// ETMR → Export SDK Package.
    /// Может вложить РОВНО ту версию XLua, что в этом проекте (без папки Gen —
    /// она содержит обёртки под типы основного проекта). Тогда у получателя
    /// всё компилируется сразу, без ручной установки XLua.
    /// </summary>
    public static class EtmrSdkExporter
    {
        private const string SdkPath    = "Assets/ETMR/AppSDK";
        private const string DevAppPath = "Assets/ETMR/DevApp";
        private const string XLuaRoot   = "Assets/XLua";

        // Нативные бинарники XLua (берём только те, что реально есть).
        private static readonly string[] XLuaPlugins =
        {
            "Assets/Plugins/Android/libs/arm64-v8a/libxlua.so",
            "Assets/Plugins/Android/libs/armeabi-v7a/libxlua.so",
            "Assets/Plugins/Android/libs/x86/libxlua.so",
            "Assets/Plugins/arm64/libxlua.dylib",
            "Assets/Plugins/iOS/libxlua.a",
            "Assets/Plugins/x86_64/libxlua.so",
            "Assets/Plugins/x86_64/xlua.dll",
            "Assets/Plugins/xlua.bundle",
        };

        [MenuItem("ETMR/Export SDK Package")]
        public static void Export()
        {
            bool withSample = EditorUtility.DisplayDialog(
                "ETMR · Export SDK (1/2)",
                "Включить папку-пример DevApp (main.lua)?",
                "Да, с примером", "Только SDK");

            bool withXLua = EditorUtility.DisplayDialog(
                "ETMR · Export SDK (2/2)",
                "Вложить XLua в пакет?\n\n" +
                "• ДА — у получателя всё компилируется сразу (рекомендуется,\n" +
                "  если у него ещё нет XLua).\n" +
                "• НЕТ — пакет только с SDK (XLua получатель ставит сам).",
                "Да, вложить XLua", "Без XLua");

            string suffix = withXLua ? "_withXLua" : "";
            string defName = "ETMR_AppSDK" + suffix + "_" +
                             System.DateTime.Now.ToString("yyyyMMdd") + ".unitypackage";
            string outPath = EditorUtility.SaveFilePanel("Сохранить .unitypackage", "", defName, "unitypackage");
            if (string.IsNullOrEmpty(outPath)) return;

            var roots = new List<string> { SdkPath };
            if (withSample && AssetExists(DevAppPath)) roots.Add(DevAppPath);

            if (withXLua)
            {
                // Всё из Assets/XLua, КРОМЕ папки Gen (там обёртки под основной проект).
                if (Directory.Exists(XLuaRoot))
                {
                    foreach (var entry in Directory.GetFileSystemEntries(XLuaRoot))
                    {
                        string p = entry.Replace('\\', '/');
                        string name = Path.GetFileName(p);
                        if (name == "Gen" || name.EndsWith(".meta")) continue;
                        roots.Add(p);
                    }
                }
                else
                {
                    Debug.LogWarning("[ETMR] XLua не найден по пути " + XLuaRoot + " — пакет будет без XLua.");
                }

                foreach (var plug in XLuaPlugins)
                    if (AssetExists(plug)) roots.Add(plug);
            }

            AssetDatabase.ExportPackage(
                roots.ToArray(), outPath,
                ExportPackageOptions.Recurse);

            Debug.Log("[ETMR] SDK exported → " + outPath + "  (XLua: " + withXLua + ")");
            EditorUtility.RevealInFinder(outPath);
            EditorUtility.DisplayDialog("ETMR",
                "Готово!\n\n" + outPath +
                (withXLua
                    ? "\n\nXLua вложен (без папки Gen). У получателя скомпилируется сразу.\nЕсли у него уже есть XLua — пусть НЕ импортирует папку Assets/XLua, чтобы избежать дубля."
                    : "\n\nБез XLua — получателю нужен XLua в проекте."),
                "OK");
        }

        private static bool AssetExists(string path)
        {
            return File.Exists(path) || Directory.Exists(path);
        }
    }
}
#endif
