using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>Outcome of baking one map, reported as numbers for verification.</summary>
    public sealed class BakeResult
    {
        public string MapName;
        public string MeshPath;
        public string PrefabPath;
        public string LevelLuaPath;
        public int OwnerObjects;
        public int MoverObjects;
        /// <summary>Walls that flip texture when their line fires.</summary>
        public int SwitchWalls;
        public int SubMeshes;
        public int Vertices;
        public int Triangles;
        public int DroppedDegenerate;
        public int TexturesCreated;
        public int TexturesReused;
        public int MaterialsCreated;
        public int CutoutMaterials;
        /// <summary>Materials for masked middles (vines, grates), clamped not tiled.</summary>
        public int MaskedMaterials;
        public int ActionLines;
        /// <summary>Item billboards placed in the level (pickups).</summary>
        public int ThingCount;
        /// <summary>Monster billboards placed in the level.</summary>
        public int MonsterCount;
        /// <summary>Invisible collider slabs for impassable lines with no middle.</summary>
        public int InvisibleBlockers;
        public Bounds Bounds;
        public Vector3 PlayerStart;
        public float PlayerAngle;
        public double SecondsElapsed;

        public string Describe()
        {
            var sb = new StringBuilder();
            sb.AppendLine("BAKE " + MapName + "  (" + SecondsElapsed.ToString("F1") + " s)");
            sb.AppendLine("  mesh      : " + MeshPath);
            sb.AppendLine("  prefab    : " + PrefabPath);
            sb.AppendLine("  level lua : " + LevelLuaPath);
            sb.AppendLine("  objects   : " + OwnerObjects + "  (movers " + MoverObjects + ")");
            sb.AppendLine("  switches  : " + SwitchWalls + " walls");
            sb.AppendLine("  submeshes : " + SubMeshes);
            sb.AppendLine("  vertices  : " + Vertices);
            sb.AppendLine("  triangles : " + Triangles + "  (dropped degenerate " + DroppedDegenerate + ")");
            sb.AppendLine("  textures  : " + TexturesCreated + " created, " + TexturesReused + " reused");
            sb.AppendLine("  materials : " + MaterialsCreated + "  (cutout/two-sided " + CutoutMaterials +
                          ", masked middles " + MaskedMaterials + ")");
            sb.AppendLine("  actions   : " + ActionLines + " lines");
            sb.AppendLine("  items     : " + ThingCount + " pickups  (blockers " + InvisibleBlockers + ")");
            sb.AppendLine("  monsters  : " + MonsterCount);
            sb.AppendLine("  bounds    : centre " + Bounds.center.ToString("F2") +
                          "  size " + Bounds.size.ToString("F2"));
            sb.AppendLine("  player    : " + PlayerStart.ToString("F2") + "  angle " + PlayerAngle);
            return sb.ToString();
        }
    }

    /// <summary>
    /// One item placed in the level: a sprite billboard that carries a pickup
    /// definition, so the runtime can both draw it and hand the player its
    /// content when they walk over it.
    /// </summary>
    public sealed class ThingSpawn
    {
        /// <summary>Index in the map's THINGS array; also the object name suffix.</summary>
        public int Index;
        /// <summary>Level child GameObject name, "T&lt;index&gt;".</summary>
        public string Object;
        public string Sprite;
        public PickupDef Def;
        /// <summary>Doom map units.</summary>
        public float X;
        public float Z;
        /// <summary>Floor height under the thing, in map units.</summary>
        public float FloorZ;
        public Material Material;
        public Vector3 LocalScale;
        /// <summary>Set when the thing is a monster instead of a pickup.</summary>
        public MonsterDef Monster;
        /// <summary>
        /// A hidden copy kept only as the template a dead monster clones. It is
        /// not a pickup in the map: the shotgun guy has to leave a shotgun even
        /// where the skill filter removed every shotgun from the floor.
        /// </summary>
        public bool DropOnly;
        /// <summary>Every frame the monster animates through, in state order.</summary>
        public List<MonsterFrame> Frames;
        /// <summary>Facing from the map's THINGS lump, degrees.</summary>
        public float Angle;
    }

    /// <summary>One animation frame: the sprite lump and the quad it scales to.</summary>
    public sealed class MonsterFrame
    {
        public string Sprite;
        public Material Material;
        public Vector3 LocalScale;
        /// <summary>
        /// Where the quad's origin goes so the sprite's own anchor pixel
        /// (leftoffset, topoffset) sits on the body origin, instead of the
        /// texture being centred on it. CPOS walk frames carry the body
        /// ~8 units off-centre; without this the model jumps sideways on
        /// every walk/attack/pain/death change.
        /// </summary>
        public Vector3 LocalPosition;
    }

    /// <summary>
    /// Turns parsed WAD data into Unity assets: textures, materials, meshes and a
    /// prefab holding the level.
    ///
    /// Everything is written as a real project asset rather than created at
    /// runtime, because the ETMR bundle builder only collects prefabs and the
    /// assets they reference. A texture generated in memory would simply not
    /// travel with the bundle.
    ///
    /// The level is split across several GameObjects: "Static" for everything
    /// that never moves, plus one child per sector plane that doors and lifts
    /// animate. Each child carries its own mesh, renderer and collider, so the
    /// runtime moves a door by translating a transform.
    /// </summary>
    public static class MapBaker
    {
        public const string GeneratedRoot = "Assets/Doom/Generated";
        public const string ShaderName = "Doom/Unlit";
        public const string LuaFolder = "Assets/Doom/Lua";

        /// <summary>
        /// Where a map's baked scripting data is written. Named after the WAD
        /// the geometry came from ("doomlevel_freedoom1.lua"), so each level the
        /// app ships keeps its own copy instead of overwriting a single file.
        /// </summary>
        public static string LevelLuaPath(string wadKey)
        {
            return LuaFolder + "/doomlevel_" + wadKey.ToLowerInvariant() + ".lua";
        }

        private const int CutoutRenderQueue = 2450;   // AlphaTest

        public static BakeResult Bake(string wadPath, string mapName, bool buildPrefab = true)
        {
            return Bake(wadPath, mapName, wadPath, buildPrefab);
        }

        /// <summary>
        /// Bakes one map. <paramref name="graphicsWadPath"/> may point at a
        /// different file than <paramref name="mapWadPath"/>: a custom test map
        /// ships geometry only and borrows every texture and sprite from a full
        /// IWAD.
        /// </summary>
        public static BakeResult Bake(string mapWadPath, string mapName, string graphicsWadPath,
                                      bool buildPrefab = true)
        {
            var started = DateTime.UtcNow;

            var wad = new WadFile(mapWadPath);
            var gfxWad = graphicsWadPath == mapWadPath ? wad : new WadFile(graphicsWadPath);
            var gfx = new DoomGraphics(gfxWad);
            var map = DoomMap.Load(wad, mapName);

            var actions = new LevelActions();
            actions.Build(map);

            var geo = new GeometryBuilder().Build(map, gfx, actions);

            string wadKey = Path.GetFileNameWithoutExtension(mapWadPath).ToUpperInvariant();
            string baseName = wadKey + "_" + map.Name;

            var result = new BakeResult
            {
                MapName = map.Name,
                PlayerStart = geo.PlayerStart,
                PlayerAngle = geo.PlayerAngle,
                ActionLines = actions.Lines.Count,
                InvisibleBlockers = geo.InvisibleBlockers
            };

            EnsureFolder(GeneratedRoot);
            EnsureFolder(GeneratedRoot + "/Textures");
            EnsureFolder(GeneratedRoot + "/Textures/" + wadKey);
            EnsureFolder(GeneratedRoot + "/Materials");
            EnsureFolder(GeneratedRoot + "/Materials/" + wadKey);
            EnsureFolder(GeneratedRoot + "/Meshes");
            EnsureFolder(GeneratedRoot + "/Prefabs");
            EnsureFolder(LuaFolder);

            var shader = Shader.Find(ShaderName);
            if (shader == null)
                throw new InvalidOperationException(
                    "Shader '" + ShaderName + "' not found. Has Unity finished importing " +
                    "Assets/Doom/Shaders/DoomUnlit.shader?");

            // ---- one mesh plus a material list per owner object ----
            var owners = geo.GetOwners();
            var meshes = new Dictionary<string, Mesh>(owners.Count);
            var materialsByOwner = new Dictionary<string, Material[]>(owners.Count);

            try
            {
                AssetDatabase.StartAssetEditing();

                foreach (var owner in owners)
                {
                    Material[] mats;
                    var mesh = BuildOwnerMesh(geo, owner, baseName, wadKey, gfx, shader, result, out mats);
                    if (mesh == null) continue;
                    meshes[owner] = mesh;
                    materialsByOwner[owner] = mats;
                }
            }
            finally
            {
                AssetDatabase.StopAssetEditing();
                AssetDatabase.SaveAssets();
            }

            if (meshes.Count == 0)
                throw new InvalidOperationException("Map " + map.Name + " produced no geometry");

            // ---- items: sprite billboards the runtime can draw and collect ----
            var things = BuildThings(map, geo, gfx, wadKey, shader, result);
            Mesh thingQuad = null;
            Mesh monsterQuad = null;
            if (things.Count > 0)
            {
                thingQuad = CreateThingQuad(GeneratedRoot + "/Meshes/" + baseName + "_Thing.asset");
                monsterQuad = CreateMonsterQuad(GeneratedRoot + "/Meshes/" + baseName + "_Monster.asset");
                AssetDatabase.SaveAssets();
            }

            // ---- store every mesh in a single asset file ----
            result.MeshPath = GeneratedRoot + "/Meshes/" + baseName + ".asset";
            SaveMeshes(meshes, result.MeshPath);

            result.OwnerObjects = meshes.Count;
            foreach (var owner in meshes.Keys)
                if (IsMoverOwner(owner)) result.MoverObjects++;
            result.SwitchWalls = geo.Switches.Count;

            var bounds = new Bounds();
            bool first = true;
            foreach (var m in meshes.Values)
            {
                if (first) { bounds = m.bounds; first = false; }
                else bounds.Encapsulate(m.bounds);
                result.SubMeshes += m.subMeshCount;
                result.Vertices += m.vertexCount;
                result.Triangles += m.triangles.Length / 3;
            }
            result.Bounds = bounds;

            // ---- the runtime's copy of the scripting data ----
            // One file per source WAD rather than one shared name: the app
            // ships more than one level, and the level menu picks between them
            // at runtime, so the data of each has to survive the other's bake.
            result.LevelLuaPath = LevelLuaPath(wadKey);
            actions.Switches.AddRange(geo.Switches);
            actions.ExtraLua = BuildGameplayLua(map, geo, things);
            foreach (var t in things) if (!t.DropOnly) result.ThingCount++;
            File.WriteAllText(result.LevelLuaPath, actions.EmitLua());

            if (buildPrefab)
                result.PrefabPath = BuildLevelPrefab(
                    baseName, meshes, materialsByOwner, geo, things, thingQuad, monsterQuad);

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            result.SecondsElapsed = (DateTime.UtcNow - started).TotalSeconds;
            return result;
        }

        // ----------------------------------------------------------- mesh build

        private static Mesh BuildOwnerMesh(
            MapGeometry geo, string owner, string baseName, string wadKey,
            DoomGraphics gfx, Shader shader, BakeResult result, out Material[] materials)
        {
            // Deterministic submesh order keeps rebuilds diffable.
            var keys = new List<string>();
            foreach (var kv in geo.Groups)
                if (kv.Value.Owner == owner) keys.Add(kv.Key);
            keys.Sort(StringComparer.Ordinal);

            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var uvs = new List<Vector2>();
            var colors = new List<Color32>();
            var submeshTriangles = new List<int[]>();
            var mats = new List<Material>();

            foreach (var key in keys)
            {
                var group = geo.Groups[key];
                if (group.Triangles.Count == 0) continue;

                var tex = GetOrCreateTexture(gfx, wadKey, group, result);
                if (tex == null) continue;      // texture missing: skip the whole group

                int baseVertex = vertices.Count;
                vertices.AddRange(group.Vertices);
                normals.AddRange(group.Normals);
                uvs.AddRange(group.Uv);
                colors.AddRange(group.Colors);

                // Degenerate triangles come out of half-plane clipping when a
                // polygon collapses to a sliver. They render as nothing and
                // upset mesh optimisation, so they are dropped here.
                var tris = new List<int>(group.Triangles.Count);
                for (int i = 0; i < group.Triangles.Count; i += 3)
                {
                    int a = group.Triangles[i];
                    int b = group.Triangles[i + 1];
                    int c = group.Triangles[i + 2];

                    Vector3 cross = Vector3.Cross(
                        group.Vertices[b] - group.Vertices[a],
                        group.Vertices[c] - group.Vertices[a]);

                    if (cross.sqrMagnitude < 1e-10f) { result.DroppedDegenerate++; continue; }

                    tris.Add(baseVertex + a);
                    tris.Add(baseVertex + b);
                    tris.Add(baseVertex + c);
                }
                if (tris.Count == 0) continue;

                // Masked middles are always two-sided and clamped; ordinary
                // surfaces only need that treatment when the texture itself
                // has holes.
                bool cutout = group.IsMasked || HasTransparency(tex);
                mats.Add(GetOrCreateMaterial(
                    shader, wadKey, group.TextureName, tex, cutout, group.IsMasked, result));
                submeshTriangles.Add(tris.ToArray());
            }

            if (submeshTriangles.Count == 0) { materials = null; return null; }

            // A switch wall carries its "pressed" material on a
            // second, empty submesh. The mesh keeps a single draw
            // call, and the runtime can reach the on-material
            // through the renderer's material array without a
            // second object or a second prefab dependency.
            string switchPair = null;
            foreach (var key in keys)
            {
                var g = geo.Groups[key];
                if (g.SwitchPair != null) { switchPair = g.SwitchPair; break; }
            }
            if (switchPair != null)
            {
                var onGroup = new SurfaceGroup { TextureName = switchPair };
                var onTex = GetOrCreateTexture(gfx, wadKey, onGroup, result);
                if (onTex != null)
                {
                    submeshTriangles.Add(new int[0]);
                    mats.Add(GetOrCreateMaterial(
                        shader, wadKey, switchPair, onTex, false, false, result));
                }
            }

            var mesh = new Mesh { name = baseName + "_" + owner };

            // A 16-bit index buffer is cheaper on mobile; only widen when forced.
            mesh.indexFormat = vertices.Count > 65535
                ? UnityEngine.Rendering.IndexFormat.UInt32
                : UnityEngine.Rendering.IndexFormat.UInt16;

            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetUVs(0, uvs);
            mesh.SetColors(colors);
            mesh.subMeshCount = submeshTriangles.Count;
            for (int i = 0; i < submeshTriangles.Count; i++)
                mesh.SetTriangles(submeshTriangles[i], i, false);

            mesh.RecalculateBounds();

            materials = mats.ToArray();
            return mesh;
        }

        /// <summary>Mover objects are the moving planes: "F&lt;sector&gt;" and "C&lt;sector&gt;".</summary>
        private static bool IsMoverOwner(string owner)
        {
            return owner.Length > 1 && (owner[0] == 'F' || owner[0] == 'C') &&
                   char.IsDigit(owner[1]);
        }

        /// <summary>
        /// Writes every owner mesh into one asset file. The file is recreated
        /// rather than patched: the number of movers changes between bakes, and
        /// the prefab that references these meshes is rebuilt immediately after,
        /// so a fresh set of sub-asset ids does no harm.
        /// </summary>
        private static void SaveMeshes(Dictionary<string, Mesh> meshes, string path)
        {
            if (AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(path) != null)
                AssetDatabase.DeleteAsset(path);

            // The static body is the main asset so the file reads sensibly.
            Mesh main;
            if (!meshes.TryGetValue(MapGeometry.StaticOwner, out main))
            {
                foreach (var m in meshes.Values) { main = m; break; }
            }

            AssetDatabase.CreateAsset(main, path);
            foreach (var kv in meshes)
            {
                if (kv.Value == main) continue;
                AssetDatabase.AddObjectToAsset(kv.Value, path);
            }
            AssetDatabase.SaveAssets();
            AssetDatabase.ImportAsset(path);
        }

        // ------------------------------------------------------------- textures

        private static Texture2D GetOrCreateTexture(
            DoomGraphics gfx, string wadKey, SurfaceGroup group, BakeResult result)
        {
            // The invisible blocker slab carries a 1x1 transparent image. Its
            // cutout material then discards every pixel, so the slab exists
            // only for its collider.
            if (group.TextureName == MapGeometry.BlockerTexture)
                return GetOrCreateBlockerTexture(wadKey, result);

            string safe = SanitiseName(group.TextureName);
            string path = GeneratedRoot + "/Textures/" + wadKey + "/" +
                          (group.IsFlat ? "F_" : "W_") + safe + ".asset";

            var existing = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (existing != null) { result.TexturesReused++; return existing; }

            var tex = group.IsFlat
                ? gfx.GetFlat(group.TextureName)
                : gfx.GetWallTexture(group.TextureName);
            if (tex == null) return null;

            tex.name = (group.IsFlat ? "F_" : "W_") + group.TextureName;
            var stored = CreateOrReplaceAsset(tex, path);
            result.TexturesCreated++;
            return stored;
        }

        /// <summary>Shared 1x1 transparent image for blocker slabs.</summary>
        private static Texture2D GetOrCreateBlockerTexture(string wadKey, BakeResult result)
        {
            string path = GeneratedRoot + "/Textures/" + wadKey + "/W_blocker.asset";
            var existing = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (existing != null) { result.TexturesReused++; return existing; }

            var tex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            tex.SetPixel(0, 0, new Color(0f, 0f, 0f, 0f));
            tex.Apply();
            tex.name = "W_blocker";

            var stored = CreateOrReplaceAsset(tex, path);
            result.TexturesCreated++;
            return stored;
        }

        /// <summary>
        /// Sprite lump as a texture asset, for the item billboards and the
        /// effect sprites EffectBaker bakes alongside them.
        /// </summary>
        internal static Texture2D GetOrCreateSpriteTexture(
            DoomGraphics gfx, string wadKey, string sprite, BakeResult result)
        {
            string safe = SanitiseName(sprite);
            string path = GeneratedRoot + "/Textures/" + wadKey + "/S_" + safe + ".asset";

            var existing = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (existing != null) { result.TexturesReused++; return existing; }

            var tex = gfx.GetSprite(sprite);
            if (tex == null) return null;

            tex.name = "S_" + sprite;
            var stored = CreateOrReplaceAsset(tex, path);
            result.TexturesCreated++;
            return stored;
        }

        // ----------------------------------------------------------------- items

        /// <summary>
        /// Every THINGS entry the catalog recognises becomes a billboard, so the
        /// level shows its items and the runtime can collect them.
        /// </summary>
        private static List<ThingSpawn> BuildThings(
            DoomMap map, MapGeometry geo, DoomGraphics gfx, string wadKey,
            Shader shader, BakeResult result)
        {
            var list = new List<ThingSpawn>();
            if (map.Things == null) return list;

            float scale = DoomScale.Scale;

            for (int i = 0; i < map.Things.Length; i++)
            {
                // Deathmatch-only things (a chaingun at E1M1's start, extra
                // rocket launchers, BFGs) are not part of the single-player
                // map and used to read as ordinary pickups. The same goes for
                // things that only exist on easy or hard: the port plays the
                // original's default, "Hurt me plenty" (skill 3).
                if (!map.Things[i].IsOnSkill(3)) continue;

                var t = map.Things[i];

                MonsterDef mdef;
                if (MonsterCatalog.TryGet(t.Type, out mdef))
                {
                    var frames = new List<MonsterFrame>();
                    foreach (var lump in mdef.Frames)
                    {
                        if (!gfx.HasSprite(lump)) continue;
                        var ftex = GetOrCreateSpriteTexture(gfx, wadKey, lump, result);
                        if (ftex == null) continue;
                        var pic = gfx.GetPatch(lump);
                        frames.Add(new MonsterFrame
                        {
                            Sprite = lump,
                            Material = GetOrCreateMaterial(shader, wadKey, lump, ftex, true, false, result),
                            LocalScale = new Vector3(ftex.width * scale, ftex.height * scale, ftex.width * scale),
                            // The thing quad stands on its origin (y 0..1) with
                            // x centred, so the anchor pixel sits at
                            // (-w/2+left, h-top) in scaled units; shift the
                            // child by the opposite to put it on the body.
                            LocalPosition = pic == null ? Vector3.zero : new Vector3(
                                (ftex.width * 0.5f - pic.LeftOffset) * scale,
                                -(ftex.height - pic.TopOffset) * scale, 0f)
                        });
                    }
                    if (frames.Count == 0) continue;

                    list.Add(new ThingSpawn
                    {
                        Index = i,
                        Object = "T" + i,
                        Sprite = mdef.Prefix,
                        Monster = mdef,
                        Frames = frames,
                        X = t.X,
                        Z = t.Y,
                        Angle = t.Angle,
                        FloorZ = FloorHeightAt(map, geo, t.X, t.Y),
                        Material = frames[0].Material,
                        LocalScale = frames[0].LocalScale
                    });
                    result.MonsterCount++;
                    continue;
                }

                PickupDef def;
                if (!ThingCatalog.TryGet(map.Things[i].Type, out def)) continue;
                if (!gfx.HasSprite(def.Sprite)) continue;

                var tex = GetOrCreateSpriteTexture(gfx, wadKey, def.Sprite, result);
                if (tex == null) continue;

                var mat = GetOrCreateMaterial(shader, wadKey, def.Sprite, tex, true, false, result);

                list.Add(new ThingSpawn
                {
                    Index = i,
                    Object = "T" + i,
                    Sprite = def.Sprite,
                    Def = def,
                    X = t.X,
                    Z = t.Y,
                    FloorZ = FloorHeightAt(map, geo, t.X, t.Y),
                    Material = mat,
                    LocalScale = new Vector3(tex.width * scale, tex.height * scale, tex.width * scale)
                });
            }

            // The monsters' drop table lives in doom.lua; keep one hidden copy
            // of each drop so a body can clone it even when this map has no
            // such pickup. Freedoom's E1M1 on HMP has no shotgun at all, and
            // without this the shotgun guy fell back to the zombie's clip.
            EnsureDropTemplate(list, 2007, gfx, wadKey, shader, result); // clip
            EnsureDropTemplate(list, 2001, gfx, wadKey, shader, result); // shotgun
            EnsureDropTemplate(list, 2002, gfx, wadKey, shader, result); // chaingun
            return list;
        }

        /// <summary>
        /// Adds a hidden pickup template when the map itself has none of that
        /// kind. The object goes far below the level, is switched off in the
        /// prefab, and is only ever instantiated where a monster falls.
        /// </summary>
        private static void EnsureDropTemplate(
            List<ThingSpawn> list, int type, DoomGraphics gfx, string wadKey,
            Shader shader, BakeResult result)
        {
            PickupDef def;
            if (!ThingCatalog.TryGet(type, out def)) return;
            foreach (var t in list)
                if (t.Def != null && t.Def.Name == def.Name) return;

            if (!gfx.HasSprite(def.Sprite)) return;
            var tex = GetOrCreateSpriteTexture(gfx, wadKey, def.Sprite, result);
            if (tex == null) return;
            var mat = GetOrCreateMaterial(shader, wadKey, def.Sprite, tex, true, false, result);
            float scale = DoomScale.Scale;

            list.Add(new ThingSpawn
            {
                Index = -1,
                Object = "D" + type,
                Sprite = def.Sprite,
                Def = def,
                X = 0f,
                Z = 0f,
                FloorZ = -10000f,
                DropOnly = true,
                Material = mat,
                LocalScale = new Vector3(tex.width * scale, tex.height * scale, tex.width * scale)
            });
        }

        /// <summary>
        /// Floor height under a map point. The BSP decides first, exactly as at
        /// runtime; the leaf polygons are only a fallback for node-less maps.
        /// Scanning the polygons alone used to hand the chainsaw on E1M1 the
        /// floor of another sector (194 instead of -128), which put it above
        /// the room's ceiling: in the map, invisible in play.
        /// </summary>
        private static float FloorHeightAt(DoomMap map, MapGeometry geo, float x, float y)
        {
            if (map.Nodes != null && map.Nodes.Length > 0)
            {
                int node = map.Nodes.Length - 1;   // root is the last node
                int guard = 0;
                while (guard++ <= map.Nodes.Length && !DoomNode.IsSubSector((ushort)node))
                {
                    var n = map.Nodes[node];
                    float side = (x - n.PartitionX) * n.PartitionDY -
                                 (y - n.PartitionY) * n.PartitionDX;
                    ushort child = side <= 0f ? n.LeftChild : n.RightChild;

                    if (DoomNode.IsSubSector(child))
                    {
                        int s = map.GetSubSectorSector(DoomNode.ChildIndex(child));
                        return s >= 0 ? map.Sectors[s].FloorHeight : 0f;
                    }
                    node = DoomNode.ChildIndex(child);
                }
            }
            if (geo.SubSectorPolys != null)
            {
                foreach (var kv in geo.SubSectorPolys)
                {
                    if (!GeometryBuilder.PointInConvex(kv.Value, x, y)) continue;
                    int sec = map.GetSubSectorSector(kv.Key);
                    if (sec >= 0) return map.Sectors[sec].FloorHeight;
                }
            }
            return 0f;
        }

        /// <summary>
        /// Unit-sized crossed pair of quads. Each item scales it to its sprite
        /// size, so the whole level shares one mesh; crossed panels keep the
        /// sprite readable from any approach direction. The effects are drawn
        /// on the same shape, which is why this is shared.
        /// </summary>
        internal static Mesh CreateThingQuad(string path)
        {
            var mesh = new Mesh { name = Path.GetFileNameWithoutExtension(path) };

            var verts = new List<Vector3>
            {
                new Vector3(-0.5f, 0f, 0f), new Vector3(0.5f, 0f, 0f),
                new Vector3(0.5f, 1f, 0f),  new Vector3(-0.5f, 1f, 0f),
                new Vector3(0f, 0f, -0.5f), new Vector3(0f, 0f, 0.5f),
                new Vector3(0f, 1f, 0.5f),  new Vector3(0f, 1f, -0.5f)
            };
            var uvs = new List<Vector2>
            {
                new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f),
                new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f)
            };

            mesh.SetVertices(verts);
            mesh.SetUVs(0, uvs);
            mesh.subMeshCount = 1;
            mesh.SetTriangles(new[] { 0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7 }, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();

            return CreateOrReplaceAsset(mesh, path);
        }

        /// <summary>
        /// One panel instead of the crossed pair, for monsters: the billboard
        /// turns the body to face the eye every frame, so the second panel
        /// only ever showed edge-on - except for its ends, which stuck a
        /// sprite-width to either side of a monster standing by a wall and
        /// sliced through the geometry behind it. Items keep the cross,
        /// because pickups are not billboarded.
        /// </summary>
        internal static Mesh CreateMonsterQuad(string path)
        {
            var mesh = new Mesh { name = Path.GetFileNameWithoutExtension(path) };
            mesh.SetVertices(new List<Vector3>
            {
                new Vector3(-0.5f, 0f, 0f), new Vector3(0.5f, 0f, 0f),
                new Vector3(0.5f, 1f, 0f), new Vector3(-0.5f, 1f, 0f)
            });
            mesh.SetUVs(0, new List<Vector2>
            {
                new Vector2(0f, 0f), new Vector2(1f, 0f),
                new Vector2(1f, 1f), new Vector2(0f, 1f)
            });
            mesh.subMeshCount = 1;
            mesh.SetTriangles(new[] { 0, 1, 2, 0, 2, 3 }, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return CreateOrReplaceAsset(mesh, path);
        }

        /// <summary>
        /// LEVEL.things and LEVEL.damage: what the runtime needs to run the item
        /// and hazard side of the map.
        /// </summary>
        private static string BuildGameplayLua(DoomMap map, MapGeometry geo, List<ThingSpawn> things)
        {
            var sb = new StringBuilder();
            var inv = System.Globalization.CultureInfo.InvariantCulture;

            // Player starts (types 1-4 and the deathmatch-only 11-14): a DM
            // match spawns everyone on these. Ordered by type, then position,
            // so every client assigns the same spawn to the same actor number.
            sb.AppendLine("LEVEL.starts = {");
            var starts = new List<DoomThing>();
            foreach (var th in map.Things)
                if (th.Type >= 1 && th.Type <= 4 || th.Type >= 11 && th.Type <= 14)
                    starts.Add(th);
            starts.Sort((a, b) => a.Type != b.Type ? a.Type.CompareTo(b.Type)
                : a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
            foreach (var s in starts)
                sb.AppendLine(string.Format(inv, "  {{ x={0}, y={1}, angle={2} }},", s.X, s.Y, s.Angle));
            sb.AppendLine("}");

            sb.AppendLine("LEVEL.things = {");
            foreach (var t in things)
            {
                if (t.Monster != null)
                {
                    var m = t.Monster;
                    sb.Append("  { obj=").Append(Quote(t.Object))
                      .Append(", kind=\"monster\", sprite=").Append(Quote(m.Prefix))
                      .Append(", type=").Append(m.Type.ToString(inv))
                      .Append(", angle=").Append(((float)t.Angle).ToString("0.###", inv))
                      .Append(", radius=").Append(m.Radius.ToString("0.###", inv))
                      .Append(", height=").Append(m.Height.ToString("0.###", inv))
                      .Append(", x=").Append(((float)t.X).ToString("0.###", inv))
                      .Append(", y=").Append(((float)t.Z).ToString("0.###", inv))
                      .Append(", frames={");
                    for (int i = 0; i < t.Frames.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        sb.Append(Quote(t.Frames[i].Sprite));
                    }
                    sb.Append("}");
                    AppendIndices(sb, "walk", m.WalkFrames, inv);
                    AppendIndices(sb, "attack", m.AttackFrames, inv);
                    AppendIndices(sb, "pain", m.PainFrames, inv);
                    AppendIndices(sb, "death", m.DeathFrames, inv);
                    sb.AppendLine(" },");
                    continue;
                }

                var d = t.Def;
                sb.Append("  { obj=").Append(Quote(t.Object))
                  .Append(", kind=").Append(Quote(KindName(d.Kind)))
                  .Append(", name=").Append(Quote(d.Name))
                  .Append(", amount=").Append(d.Amount.ToString(inv))
                  .Append(", weapon=").Append(d.Weapon.ToString(inv))
                  .Append(", ammo=").Append(Quote(d.Ammo))
                  .Append(", key=").Append((d.Kind == PickupKind.Key ? d.Key : -1).ToString(inv))
                  .Append(", x=").Append(((float)t.X).ToString("0.###", inv))
                  .Append(", y=").Append(((float)t.Z).ToString("0.###", inv));
                if (t.DropOnly) sb.Append(", dropOnly=true");
                sb.AppendLine(" },");
            }
            sb.AppendLine("}");

            sb.AppendLine("LEVEL.damage = {");
            if (geo.SubSectorPolys != null)
            {
                foreach (var kv in geo.SubSectorPolys)
                {
                    int sec = map.GetSubSectorSector(kv.Key);
                    if (sec < 0) continue;

                    int dmg;
                    if (!ThingCatalog.DamageForSectorSpecial(map.Sectors[sec].Special, out dmg))
                        continue;

                    var poly = kv.Value;
                    if (poly == null || poly.Count < 3) continue;

                    sb.Append("  { dmg=").Append(dmg.ToString(inv)).Append(", poly={");
                    for (int i = 0; i < poly.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        sb.Append(poly[i].x.ToString("0.###", inv)).Append(',')
                          .Append(poly[i].y.ToString("0.###", inv));
                    }
                    sb.AppendLine("} },");
                }
            }
            sb.AppendLine("}");

            return sb.ToString();
        }

        private static void AppendIndices(StringBuilder sb, string name, int[] values, System.Globalization.CultureInfo inv)
        {
            sb.Append(", ").Append(name).Append("={");
            for (int i = 0; i < values.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(values[i].ToString(inv));
            }
            sb.Append("}");
        }

        private static string KindName(PickupKind kind)
        {
            switch (kind)
            {
                case PickupKind.Ammo: return "ammo";
                case PickupKind.Health: return "health";
                case PickupKind.Armor: return "armor";
                case PickupKind.Weapon: return "weapon";
                case PickupKind.Key: return "key";
                case PickupKind.Backpack: return "backpack";
                case PickupKind.Powerup: return "powerup";
                default: return "none";
            }
        }

        private static string Quote(string s)
        {
            return "\"" + (s ?? string.Empty) + "\"";
        }

        /// <summary>
        /// True when any pixel is fully transparent, which means the texture came
        /// from patches that leave gaps: grates, fences, window bars.
        /// </summary>
        private static bool HasTransparency(Texture2D tex)
        {
            var px = tex.GetPixels32();
            for (int i = 0; i < px.Length; i++)
                if (px[i].a < 128) return true;
            return false;
        }

        // ------------------------------------------------------------ materials

        internal static Material GetOrCreateMaterial(
            Shader shader, string wadKey, string textureName,
            Texture2D tex, bool cutout, bool masked, BakeResult result)
        {
            string safe = SanitiseName(textureName);
            string suffix = masked ? "_mask" : (cutout ? "_cut" : "");
            string path = GeneratedRoot + "/Materials/" + wadKey + "/" + safe + suffix + ".mat";

            var existing = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (existing != null) return existing;

            var mat = new Material(shader) { name = safe + suffix };
            mat.SetTexture("_MainTex", tex);

            if (cutout)
            {
                // Holes must be visible from both sides, otherwise a grate seen
                // from behind disappears.
                mat.SetFloat("_Cull", (float)UnityEngine.Rendering.CullMode.Off);
                mat.SetFloat("_Cutoff", 0.5f);
                mat.renderQueue = CutoutRenderQueue;
                result.CutoutMaterials++;
            }
            else
            {
                mat.SetFloat("_Cull", (float)UnityEngine.Rendering.CullMode.Back);
                // Cutoff 0 keeps the clip instruction from discarding solid pixels.
                mat.SetFloat("_Cutoff", 0f);
            }

            if (masked) result.MaskedMaterials++;

            var storedMat = CreateOrReplaceAsset(mat, path);
            result.MaterialsCreated++;
            return storedMat;
        }

        // -------------------------------------------------------------- prefab

        /// <summary>
        /// Level prefab: one child per owner object, each with its own mesh,
        /// renderer and collider, plus an empty marker at the player start.
        /// Mover children sit at the origin and are translated at runtime.
        /// </summary>
        private static string BuildLevelPrefab(
            string baseName, Dictionary<string, Mesh> meshes,
            Dictionary<string, Material[]> materials, MapGeometry geo,
            List<ThingSpawn> things, Mesh thingQuad, Mesh monsterQuad)
        {
            string prefabPath = GeneratedRoot + "/Prefabs/" + baseName + ".prefab";

            var root = new GameObject(baseName);
            try
            {
                var ordered = new List<string>(meshes.Keys);
                ordered.Sort(StringComparer.Ordinal);

                foreach (var owner in ordered)
                {
                    var child = new GameObject(owner);
                    child.transform.SetParent(root.transform, false);

                    child.AddComponent<MeshFilter>().sharedMesh = meshes[owner];

                    var renderer = child.AddComponent<MeshRenderer>();
                    renderer.sharedMaterials = materials[owner];
                    // No real-time lights take part, so skip all the lighting paths.
                    renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    renderer.receiveShadows = false;
                    renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
                    renderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;

                    // The CharacterController needs something solid to stand on,
                    // and moving planes have to block the player as they travel.
                    // Passable masked middles (vines, walkable grates)
                    // are the exception: in Doom those walls are see-through,
                    // so the player walks straight through them and they get
                    // no collider. Impassable ones (bars, grates) sit on their
                    // own "MaskedSolid" owner, which is not excluded here and
                    // so stays solid like any other wall, and invisible blocker
                    // slabs exist purely for the collider they carry.
                    if (owner != MapGeometry.MaskedOwner)
                    {
                        var collider = child.AddComponent<MeshCollider>();
                        collider.sharedMesh = meshes[owner];
                        collider.convex = false;
                    }
                }

                // Items: one billboard each, named "T<thing index>" so the runtime
                // can find, and hide, the one it just collected.
                if (things != null && thingQuad != null)
                {
                    foreach (var t in things)
                    {
                        if (t.Monster != null)
                        {
                            var body = new GameObject(t.Object);
                            body.transform.SetParent(root.transform, false);
                            body.transform.localPosition = DoomScale.ToUnity(t.X, t.FloorZ, t.Z);

                            // One collider on the body: pickups are walked over,
                            // monsters are not, and the shot tests can also use
                            // the capsule instead of a hand-rolled cylinder.
                            var capsule = body.AddComponent<CapsuleCollider>();
                            capsule.radius = t.Monster.Radius * DoomScale.Scale;
                            // A capsule shorter than its own diameter is a
                            // degenerate sphere in PhysX (the demon is 56 units
                            // tall and 30 in radius): keep the collider a valid
                            // upright capsule.
                            capsule.height = Mathf.Max(t.Monster.Height * DoomScale.Scale,
                                                       capsule.radius * 2f);
                            capsule.center = new Vector3(0f, capsule.height * 0.5f, 0f);
                            capsule.direction = 1;

                            for (int f = 0; f < t.Frames.Count; f++)
                            {
                                var frame = t.Frames[f];
                                var quad = new GameObject(frame.Sprite);
                                quad.transform.SetParent(body.transform, false);
                                quad.transform.localPosition = frame.LocalPosition;
                                quad.transform.localScale = frame.LocalScale;
                                quad.AddComponent<MeshFilter>().sharedMesh = monsterQuad != null ? monsterQuad : thingQuad;

                                var fr = quad.AddComponent<MeshRenderer>();
                                fr.sharedMaterial = frame.Material;
                                fr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                                fr.receiveShadows = false;
                                fr.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
                                fr.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;

                                // Only the first frame shows; the script swaps them
                                // as the monster walks, fires and dies.
                                quad.SetActive(f == 0);
                            }
                            continue;
                        }

                        var child = new GameObject(t.Object);
                        child.transform.SetParent(root.transform, false);
                        child.transform.localPosition = DoomScale.ToUnity(t.X, t.FloorZ, t.Z);
                        child.transform.localScale = t.LocalScale;

                        child.AddComponent<MeshFilter>().sharedMesh = thingQuad;

                        var renderer = child.AddComponent<MeshRenderer>();
                        renderer.sharedMaterial = t.Material;
                        renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                        renderer.receiveShadows = false;
                        renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
                        renderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;

                        // A drop template is never seen where it was baked; the
                        // script only clones it under a dead body.
                        if (t.DropOnly) child.SetActive(false);
                    }
                }

                var start = new GameObject("PlayerStart");
                start.transform.SetParent(root.transform, false);
                start.transform.localPosition = geo.PlayerStart;
                // Doom angles run counter-clockwise from east; Unity yaw runs
                // clockwise from north, hence the subtraction.
                start.transform.localRotation = Quaternion.Euler(0f, 90f - geo.PlayerAngle, 0f);

                var prefab = PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
                return prefab != null ? prefabPath : null;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        // -------------------------------------------------------------- helpers

        /// <summary>
        /// Writes an asset at <paramref name="path"/> and returns what ends up
        /// stored there.
        ///
        /// When something already exists the payload is copied into it instead of
        /// deleting and recreating, because deleting drops the GUID and every
        /// prefab that already referenced the asset silently loses the link.
        /// </summary>
        private static T CreateOrReplaceAsset<T>(T obj, string path) where T : UnityEngine.Object
        {
            var existing = AssetDatabase.LoadAssetAtPath<T>(path);
            if (existing != null)
            {
                EditorUtility.CopySerialized(obj, existing);
                EditorUtility.SetDirty(existing);
                if (!AssetDatabase.Contains(obj)) UnityEngine.Object.DestroyImmediate(obj);
                return existing;
            }

            AssetDatabase.CreateAsset(obj, path);
            return obj;
        }

        /// <summary>Doom names may contain characters that are illegal in file names.</summary>
        private static string SanitiseName(string name)
        {
            var sb = new StringBuilder(name.Length);
            foreach (char c in name)
            {
                if (char.IsLetterOrDigit(c) || c == '_' || c == '-') sb.Append(c);
                else sb.Append('$');       // '\' appears in some animated switch names
            }
            return sb.Length > 0 ? sb.ToString() : "unnamed";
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