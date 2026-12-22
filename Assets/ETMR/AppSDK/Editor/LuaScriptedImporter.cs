#if UNITY_EDITOR
using System.IO;
using UnityEngine;
using UnityEditor.AssetImporters;

namespace ETMR.AppSDK.Editor
{
    /// <summary>
    /// Импортирует файлы .lua как TextAsset.
    /// Благодаря этому:
    ///   • .lua-файлы открываются в редакторе с подсветкой Lua (это настоящий .lua);
    ///   • их можно перетащить в поле "Lua Script" компонента LuaBehaviour;
    ///   • они автоматически попадают в AssetBundle вместе с префабом.
    ///
    /// Unity 2020+: namespace UnityEditor.AssetImporters.
    /// </summary>
    [ScriptedImporter(1, "lua")]
    public class LuaScriptedImporter : ScriptedImporter
    {
        public override void OnImportAsset(AssetImportContext ctx)
        {
            string text = File.ReadAllText(ctx.assetPath);
            var asset = new TextAsset(text);
            ctx.AddObjectToAsset("text", asset);
            ctx.SetMainObject(asset);
        }
    }
}
#endif
