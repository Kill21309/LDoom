using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>
    /// Builds DoomRtTemplates: the two materials a level made at runtime is
    /// painted with (Lua/rt/rtbuild.lua).
    ///
    /// A level read from a WAD on the phone has its own textures but no shader of
    /// its own: Shader.Find does not see the project's shaders in the player, so
    /// the script cannot make a material from scratch. It copies one of these
    /// instead and puts the texture on the copy. "Solid" is the shader as the
    /// baker sets it for an ordinary wall (back faces culled); "Cutout" is the one
    /// for textures with holes, grates and vines (both faces, alpha test).
    /// </summary>
    public static class RtTemplateBuilder
    {
        public const string PrefabName = "DoomRtTemplates";
        private const int CutoutRenderQueue = 2450;     // AlphaTest, as MapBaker sets it

        [MenuItem("Doom/VR/Bake Runtime Templates", false, 32)]
        public static void BakeMenu()
        {
            Debug.Log("[RtTemplates] " + Build());
        }

        public static string Build()
        {
            var shader = Shader.Find(MapBaker.ShaderName);
            if (shader == null)
                throw new InvalidOperationException(
                    "Shader '" + MapBaker.ShaderName + "' not found. Has Unity finished importing it?");

            string folder = MapBaker.GeneratedRoot + "/Materials/Rt";
            EnsureFolder(folder);
            EnsureFolder(MapBaker.GeneratedRoot + "/App");

            var solid = Template(shader, folder + "/RtSolid.mat", false);
            var cutout = Template(shader, folder + "/RtCutout.mat", true);

            var quad = Resources.GetBuiltinResource<Mesh>("Quad.fbx");
            var root = new GameObject(PrefabName);
            try
            {
                Child(root.transform, "Solid", quad, solid);
                Child(root.transform, "Cutout", quad, cutout);

                string path = MapBaker.GeneratedRoot + "/App/" + PrefabName + ".prefab";
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, path);
                if (prefab == null) throw new InvalidOperationException("Failed to save " + path);
                AssetDatabase.SaveAssets();
                return path;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        private static Material Template(Shader shader, string path, bool cutout)
        {
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat == null)
            {
                mat = new Material(shader) { name = Path.GetFileNameWithoutExtension(path) };
                AssetDatabase.CreateAsset(mat, path);
            }
            mat.shader = shader;
            if (cutout)
            {
                // Holes must be visible from both sides, or a grate seen from
                // behind disappears.
                mat.SetFloat("_Cull", (float)UnityEngine.Rendering.CullMode.Off);
                mat.SetFloat("_Cutoff", 0.5f);
                mat.renderQueue = CutoutRenderQueue;
            }
            else
            {
                mat.SetFloat("_Cull", (float)UnityEngine.Rendering.CullMode.Back);
                // Cutoff 0 keeps the clip instruction from discarding solid pixels.
                mat.SetFloat("_Cutoff", 0f);
            }
            EditorUtility.SetDirty(mat);
            return mat;
        }

        private static void Child(Transform parent, string name, Mesh quad, Material mat)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.AddComponent<MeshFilter>().sharedMesh = quad;
            go.AddComponent<MeshRenderer>().sharedMaterial = mat;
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
