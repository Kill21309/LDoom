using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>
    /// Bakes the room the launcher opens in, out of the WAD's own textures.
    ///
    /// The first lobby built its room at runtime from Unity primitives coloured
    /// by Scene:SetColor: it read as a grey box, not as Doom. This one is a real
    /// prefab — six quads with Freedoom wall and flat textures, a door on the
    /// back wall and a screen on the front one — so the lobby looks like a room
    /// from the game it starts.
    ///
    /// Textures are the ones E1M1 itself uses: the wall texture of its first
    /// solid line, and the floor and ceiling flats of that line's sector, with
    /// the familiar tech-base names as a fallback. Tiling follows Doom's scale
    /// (64 pixels = 64 map units = 2 m), so a 10 m wall repeats a 128 px texture
    /// five times the way the level would.
    ///
    /// Every material uses Doom/SceneUnlit with culling off: the room is walked
    /// around, and a quad seen from behind must not vanish.
    ///
    /// Lua/launcher.lua instantiates "DoomHub"; if the prefab is missing it falls
    /// back to the primitive room it used to build.
    /// </summary>
    public static class HubBuilder
    {
        public const string PrefabName = "DoomHub";

        private const string Folder = MapBaker.GeneratedRoot + "/Hub";
        private const string TextureFolder = Folder + "/Textures";
        private const string MaterialFolder = Folder + "/Materials";
        private const string ShaderName = "Doom/SceneUnlit";

        // Room in metres: 10 x 10. The height is E1M1's: its starting sector is
        // 128 map units tall (4 m) and the Doom eye sits 41 units above the
        // floor (1.28 m), which puts the ceiling 2.72 m over the head.
        private const float HalfWidth = 5f;
        private const float FloorY = -1.28f;
        private const float CeilingY = 2.72f;
        private const float WallHeight = CeilingY - FloorY;

        // Doom's texture scale: 64 px cover 64 map units, and 32 units are a metre.
        private const float PixelsPerMetre = 32f;

        [MenuItem("Doom/Launcher/Bake Hub Room", false, 39)]
        public static void BakeMenu()
        {
            Debug.Log("[Hub] " + Build());
        }

        public static string Build()
        {
            string wadPath = HudBuilder.DefaultWadPath;
            if (!File.Exists(wadPath)) throw new FileNotFoundException("WAD not found: " + wadPath);

            var shader = Shader.Find(ShaderName);
            if (shader == null)
                throw new InvalidOperationException("Shader '" + ShaderName + "' not found");
            var quad = Resources.GetBuiltinResource<Mesh>("Quad.fbx");
            if (quad == null) throw new InvalidOperationException("Built-in Quad mesh not found");

            EnsureFolder(MapBaker.GeneratedRoot);
            EnsureFolder(Folder);
            EnsureFolder(TextureFolder);
            EnsureFolder(MaterialFolder);
            EnsureFolder(MapBaker.GeneratedRoot + "/App");

            var wad = new WadFile(wadPath);
            var gfx = new DoomGraphics(wad);
            PickStartRoom(gfx, wad, out string wallName, out string floorName, out string ceilingName);

            var wallTex = Import(gfx.GetWallTexture(wallName), wallName, TextureFolder);
            var floorTex = Import(gfx.GetFlat(floorName), floorName, TextureFolder);
            var ceilTex = Import(gfx.GetFlat(ceilingName), ceilingName, TextureFolder);

            string doorName = Pick(gfx, "BIGDOOR1", "DOORSTOP", wallName);
            var doorTex = Import(gfx.GetWallTexture(doorName), doorName, TextureFolder);

            // The screen: Freedoom's title art, the picture the game itself opens on.
            var titleTex = Import(gfx.GetGraphic("TITLEPIC"), "TITLEPIC", TextureFolder);

            var wallMat = Material(shader, "HubWall", wallTex, Tiling(HalfWidth * 2f, WallHeight, wallTex));
            var floorMat = Material(shader, "HubFloor", floorTex, Tiling(HalfWidth * 2f, HalfWidth * 2f, floorTex));
            var ceilMat = Material(shader, "HubCeiling", ceilTex, Tiling(HalfWidth * 2f, HalfWidth * 2f, ceilTex));
            var doorMat = Material(shader, "HubDoor", doorTex, Tiling(1.8f, 2.6f, doorTex));
            var plateMat = Material(shader, "HubScreenPlate", null, Vector2.one);
            plateMat.color = new Color(0.02f, 0.02f, 0.03f, 1f);
            EditorUtility.SetDirty(plateMat);
            var titleMat = Material(shader, "HubScreen", titleTex, Vector2.one);

            var root = new GameObject(PrefabName);
            try
            {
                var t = root.transform;

                // Floors and ceilings: the quad's face is turned so it looks into
                // the room (culling is off anyway, but the uv runs the right way).
                Surface(quad, t, "Floor", floorMat, new Vector3(0f, FloorY, 0f),
                        new Vector3(90f, 0f, 0f), HalfWidth * 2f, HalfWidth * 2f);
                Surface(quad, t, "Ceiling", ceilMat, new Vector3(0f, CeilingY, 0f),
                        new Vector3(-90f, 0f, 0f), HalfWidth * 2f, HalfWidth * 2f);

                Surface(quad, t, "WallNorth", wallMat, new Vector3(0f, (FloorY + CeilingY) * 0.5f, HalfWidth),
                        Vector3.zero, HalfWidth * 2f, WallHeight);
                Surface(quad, t, "WallSouth", wallMat, new Vector3(0f, (FloorY + CeilingY) * 0.5f, -HalfWidth),
                        new Vector3(0f, 180f, 0f), HalfWidth * 2f, WallHeight);
                Surface(quad, t, "WallEast", wallMat, new Vector3(HalfWidth, (FloorY + CeilingY) * 0.5f, 0f),
                        new Vector3(0f, 90f, 0f), HalfWidth * 2f, WallHeight);
                Surface(quad, t, "WallWest", wallMat, new Vector3(-HalfWidth, (FloorY + CeilingY) * 0.5f, 0f),
                        new Vector3(0f, -90f, 0f), HalfWidth * 2f, WallHeight);

                // A door behind the player, a little proud of the wall so it reads
                // as a door frame rather than a picture painted on it. Unity's
                // quad faces -Z, so the south wall and the door turn to face in.
                Surface(quad, t, "Door", doorMat, new Vector3(0f, FloorY + 1.3f, -HalfWidth + 0.02f),
                        new Vector3(0f, 180f, 0f), 1.8f, 2.6f);

                // The screen on the front wall: title art over a dark plate, high
                // enough to clear the launcher panel hung 0.75 m from the eyes.
                // No turn: the quad already looks into the room from there.
                Surface(quad, t, "ScreenPlate", plateMat, new Vector3(0f, 1.30f, HalfWidth - 0.04f),
                        Vector3.zero, 3.5f, 2.3f);
                if (titleTex != null)
                    Surface(quad, t, "Screen", titleMat, new Vector3(0f, 1.30f, HalfWidth - 0.06f),
                            Vector3.zero, 3.2f, 2.0f);

                string path = MapBaker.GeneratedRoot + "/App/" + PrefabName + ".prefab";
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, path);
                if (prefab == null) throw new InvalidOperationException("Failed to save " + path);

                return path + " (" + root.GetComponentsInChildren<MeshRenderer>(true).Length +
                       " quads; wall " + wallName + ", floor " + floorName +
                       ", ceiling " + ceilingName + ", door " + doorName + ")";
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        // ------------------------------------------------------------ textures

        /// <summary>
        /// E1M1's start-room look: the flats of the sector the player 1 start
        /// stands in and the wall texture most of that sector's solid lines use.
        /// Falls back to the familiar tech-base set.
        /// </summary>
        private static bool PickStartRoom(DoomGraphics gfx, WadFile wad,
            out string wall, out string floor, out string ceiling)
        {
            wall = null;
            floor = "CEIL5_1";
            ceiling = "CEIL3_5";

            try
            {
                var map = DoomMap.Load(wad, "E1M1");
                int index = StartSector(map);
                if (index >= 0 && index < map.Sectors.Length)
                {
                    var sector = map.Sectors[index];
                    if (gfx.HasFlat(sector.FloorTexture)) floor = sector.FloorTexture;
                    // A sky ceiling is no texture at all; the room still needs one.
                    if (gfx.HasFlat(sector.CeilingTexture)) ceiling = sector.CeilingTexture;
                    wall = MostCommonWall(map, gfx, index);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Hub] E1M1 did not read (" + e.Message + "); using the default textures");
            }

            if (string.IsNullOrEmpty(wall) || !gfx.HasTexture(wall))
                wall = Pick(gfx, "STARTAN3", "STARTAN2", "BROWN1");

            if (!gfx.HasFlat(floor)) floor = "CEIL5_1";
            if (!gfx.HasFlat(ceiling)) ceiling = "CEIL3_5";
            return true;
        }

        /// <summary>
        /// The sector the player 1 start stands in, found by walking the BSP from
        /// the root node down to a subsector, the way Doom itself does.
        /// </summary>
        private static int StartSector(DoomMap map)
        {
            if (map.Nodes.Length == 0 || map.SubSectors.Length == 0 || map.Segs.Length == 0)
                return -1;

            DoomThing start = default(DoomThing);
            bool found = false;
            for (int i = 0; i < map.Things.Length; i++)
            {
                if (map.Things[i].Type != DoomThing.Player1Start) continue;
                start = map.Things[i];
                found = true;
                break;
            }
            if (!found) return -1;

            int node = map.Nodes.Length - 1;
            for (int guard = 0; guard < map.Nodes.Length + 1; guard++)
            {
                var n = map.Nodes[node];
                float dx = start.X - n.PartitionX;
                float dy = start.Y - n.PartitionY;
                bool right = (dx * n.PartitionDY - dy * n.PartitionDX) <= 0f;
                ushort child = right ? n.RightChild : n.LeftChild;

                if (DoomNode.IsSubSector(child))
                {
                    int sub = DoomNode.ChildIndex(child);
                    if (sub < 0 || sub >= map.SubSectors.Length) return -1;

                    var ss = map.SubSectors[sub];
                    for (int s = 0; s < ss.SegCount; s++)
                    {
                        var seg = map.Segs[ss.FirstSeg + s];
                        var line = map.Linedefs[seg.Linedef];
                        ushort sidedef = seg.Side == 0 ? line.RightSidedef : line.LeftSidedef;
                        if (sidedef == DoomLinedef.NoSidedef) continue;
                        return map.Sidedefs[sidedef].Sector;
                    }
                    return -1;
                }

                node = DoomNode.ChildIndex(child);
                if (node < 0 || node >= map.Nodes.Length) return -1;
            }
            return -1;
        }

        /// <summary>
        /// The wall texture used by most of a sector's solid lines — the walls the
        /// player actually sees when spawned there.
        /// </summary>
        private static string MostCommonWall(DoomMap map, DoomGraphics gfx, int sectorIndex)
        {
            var counts = new Dictionary<string, int>();
            for (int i = 0; i < map.Linedefs.Length; i++)
            {
                var line = map.Linedefs[i];
                if (line.IsTwoSided || line.RightSidedef == DoomLinedef.NoSidedef) continue;

                var side = map.Sidedefs[line.RightSidedef];
                if (side.Sector != sectorIndex) continue;

                string name = side.MiddleTexture;
                if (string.IsNullOrEmpty(name) || name == "-" || !gfx.HasTexture(name)) continue;

                int count;
                counts.TryGetValue(name, out count);
                counts[name] = count + 1;
            }

            string best = null;
            int bestCount = 0;
            foreach (var pair in counts)
                if (pair.Value > bestCount) { best = pair.Key; bestCount = pair.Value; }
            return best;
        }

        private static string Pick(DoomGraphics gfx, params string[] names)
        {
            foreach (var name in names)
                if (gfx.HasTexture(name)) return name;
            return names[names.Length - 1];
        }

        private static Texture2D Import(Texture2D source, string name, string folder)
        {
            if (source == null) return null;

            int w = source.width, h = source.height;
            var pixels = source.GetPixels32();
            UnityEngine.Object.DestroyImmediate(source);

            string path = folder + "/" + name + ".asset";
            var existing = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (existing != null && existing.width == w && existing.height == h)
            {
                existing.SetPixels32(pixels);
                existing.Apply(false, false);
                EditorUtility.SetDirty(existing);
                return existing;
            }
            if (existing != null) AssetDatabase.DeleteAsset(path);

            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false)
            {
                name = name,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Repeat,   // walls repeat, they do not clamp
                anisoLevel = 0
            };
            tex.SetPixels32(pixels);
            tex.Apply(false, false);
            AssetDatabase.CreateAsset(tex, path);
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        private static Vector2 Tiling(float width, float height, Texture2D tex)
        {
            if (tex == null) return Vector2.one;
            return new Vector2(width * PixelsPerMetre / tex.width, height * PixelsPerMetre / tex.height);
        }

        private static Material Material(Shader shader, string name, Texture2D texture, Vector2 tiling)
        {
            string path = MaterialFolder + "/" + name + ".mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat == null)
            {
                mat = new Material(shader) { name = name };
                AssetDatabase.CreateAsset(mat, path);
            }
            mat.shader = shader;
            mat.mainTexture = texture;
            mat.mainTextureScale = tiling;
            mat.mainTextureOffset = Vector2.zero;
            mat.color = Color.white;
            mat.renderQueue = 2000;
            mat.SetFloat("_Cull", 0f);            // seen from both sides
            EditorUtility.SetDirty(mat);
            return mat;
        }

        // ------------------------------------------------------------ geometry

        private static void Surface(Mesh quad, Transform parent, string name, Material mat,
            Vector3 position, Vector3 euler, float width, float height)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = position;
            go.transform.localEulerAngles = euler;
            go.transform.localScale = new Vector3(width, height, 1f);

            go.AddComponent<MeshFilter>().sharedMesh = quad;
            var renderer = go.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = mat;
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            renderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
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
