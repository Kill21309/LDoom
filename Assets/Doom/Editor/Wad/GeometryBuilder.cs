using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>
    /// Doom-to-Unity coordinate conversion. Doom uses X/Y as the horizontal
    /// plane with a separate height axis; Unity uses X/Z horizontal and Y up.
    /// The player is 56 map units tall, so 1/32 puts him at a believable 1.75 m.
    /// </summary>
    public static class DoomScale
    {
        public const float Scale = 1f / 32f;

        /// <summary>Doom map position plus a height into Unity world space.</summary>
        public static Vector3 ToUnity(float doomX, float height, float doomY)
        {
            return new Vector3(doomX * Scale, height * Scale, doomY * Scale);
        }

        /// <summary>
        /// Set to -1 if it turns out Unity's front-face winding is the opposite
        /// of what the builder assumes. Determined empirically by a render test,
        /// not by guesswork.
        /// </summary>
        public static int WindingSign = 1;
    }

    /// <summary>Which part of a two-sided line a wall segment belongs to.</summary>
    public enum WallPart { Middle, Upper, Lower }

    /// <summary>
    /// Accumulates geometry for one texture inside one owner object. Each group
    /// becomes a submesh, which keeps the material count equal to the number of
    /// distinct textures instead of one material per surface.
    /// </summary>
    public sealed class SurfaceGroup
    {
        /// <summary>
        /// Name of the GameObject this geometry ends up on: "Static" for the
        /// level body, or "F12"/"C34" for a sector plane that has to move.
        /// </summary>
        public string Owner;

        public string TextureName;
        public bool IsFlat;
        /// <summary>
        /// Masked middle texture of a two-sided line (vines, grates, fences).
        /// Drawn once and clamped instead of tiled, and visible from both sides.
        /// </summary>
        public bool IsMasked;
        /// <summary>
        /// The "pressed" partner texture when this group is a switch wall
        /// (an "SW&lt;line&gt;" owner), null otherwise.
        /// </summary>
        public string SwitchPair;

        public readonly List<Vector3> Vertices = new List<Vector3>();
        public readonly List<Vector3> Normals = new List<Vector3>();
        public readonly List<Vector2> Uv = new List<Vector2>();
        public readonly List<Color32> Colors = new List<Color32>();
        public readonly List<int> Triangles = new List<int>();

        public int TriangleCount { get { return Triangles.Count / 3; } }

        /// <summary>
        /// Appends a triangle, choosing the winding so that the geometric normal
        /// agrees with <paramref name="expected"/>. Doom's left/right sidedef
        /// convention flips handedness when Y maps to Z, so relying on a fixed
        /// vertex order would silently produce inside-out walls.
        /// </summary>
        public void AddTriangle(int a, int b, int c, Vector3 expected)
        {
            Vector3 n = Vector3.Cross(Vertices[b] - Vertices[a], Vertices[c] - Vertices[a]);
            bool flip = Vector3.Dot(n, expected) * DoomScale.WindingSign < 0f;

            Triangles.Add(a);
            if (flip) { Triangles.Add(c); Triangles.Add(b); }
            else { Triangles.Add(b); Triangles.Add(c); }
        }

        public int AddVertex(Vector3 pos, Vector3 normal, Vector2 uv, Color32 color)
        {
            Vertices.Add(pos);
            Normals.Add(normal);
            Uv.Add(uv);
            Colors.Add(color);
            return Vertices.Count - 1;
        }
    }

    /// <summary>Baked geometry of one map, grouped by owner object and texture.</summary>
    public sealed class MapGeometry
    {
        /// <summary>Owner name of everything that never moves.</summary>
        public const string StaticOwner = "Static";

        /// <summary>
        /// Owner of masked middle textures that sit on passable lines
        /// (vines, walkable grates). They render, but carry no collider:
        /// in Doom those walls are see-through and the player walks
        /// straight through them.
        /// </summary>
        public const string MaskedOwner = "Masked";

        /// <summary>
        /// Owner of masked middle textures that sit on impassable lines
        /// (bars, grates). They render AND block the player, so like any
        /// other wall they get a collider.
        /// </summary>
        public const string MaskedSolidOwner = "MaskedSolid";

        /// <summary>
        /// Impassable two-sided lines that carry no middle texture are
        /// invisible walls in Doom: nothing is drawn, but the player cannot
        /// cross them. Their slab renders with a transparent texture and
        /// exists only to carry a collider.
        /// </summary>
        public const string BlockerOwner = "Blocker";

        /// <summary>Sentinel texture name for <see cref="BlockerOwner"/> slabs.</summary>
        public const string BlockerTexture = "\u0001BLOCK";

        /// <summary>Switch walls, one entry per linedef that carries one.</summary>
        public readonly List<SwitchWall> Switches = new List<SwitchWall>();

        /// <summary>
        /// Convex polygon of every reconstructed BSP leaf, keyed by subsector
        /// index. Populated during the bake; used to find the sector (and so
        /// the floor height) under an arbitrary point, such as a thing's spawn.
        /// </summary>
        public Dictionary<int, List<Vector2>> SubSectorPolys;

        public string MapName;
        public readonly Dictionary<string, SurfaceGroup> Groups =
            new Dictionary<string, SurfaceGroup>(StringComparer.Ordinal);

        // Diagnostics, reported after a bake so problems surface as numbers.
        public int WallQuads;
        /// <summary>Masked middle textures: vines, grates, fences.</summary>
        public int MaskedMiddles;
        public int FloorTriangles;
        public int CeilingTriangles;
        public int SkippedDegenerate;
        public int SkippedMissingTexture;
        public int SkippedSkyCeilings;
        public int OpenSubSectors;
        /// <summary>Wall quads that belong to a moving plane, such as a door slab.</summary>
        public int MovingWalls;
        /// <summary>Wall quads stretched to cover a mover's whole travel range.</summary>
        public int StretchedWalls;
        /// <summary>Invisible collider slabs for impassable lines with no middle.</summary>
        public int InvisibleBlockers;

        public Vector3 PlayerStart;
        public float PlayerAngle;
        public bool HasPlayerStart;

        public int TotalVertices
        {
            get
            {
                int n = 0;
                foreach (var g in Groups.Values) n += g.Vertices.Count;
                return n;
            }
        }

        public int TotalTriangles
        {
            get
            {
                int n = 0;
                foreach (var g in Groups.Values) n += g.TriangleCount;
                return n;
            }
        }

        /// <summary>Distinct owner objects present in this geometry.</summary>
        public List<string> GetOwners()
        {
            var seen = new List<string>();
            foreach (var g in Groups.Values)
                if (!seen.Contains(g.Owner)) seen.Add(g.Owner);
            seen.Sort(StringComparer.Ordinal);
            return seen;
        }

        /// <summary>
        /// Groups are keyed by owner, texture and surface class. Masked middles
        /// need their own group even when they share a texture with a solid wall,
        /// because they must be clamped rather than tiled and drawn two-sided.
        /// </summary>
        public SurfaceGroup GetGroup(string owner, string textureName, bool isFlat, bool isMasked = false)
        {
            string key = owner + "|" + (isFlat ? "F:" : (isMasked ? "M:" : "W:")) + textureName;
            SurfaceGroup g;
            if (!Groups.TryGetValue(key, out g))
            {
                g = new SurfaceGroup
                {
                    Owner = owner,
                    TextureName = textureName,
                    IsFlat = isFlat,
                    IsMasked = isMasked
                };
                Groups[key] = g;
            }
            return g;
        }

        public string Describe()
        {
            var owners = GetOwners();
            var sb = new StringBuilder();
            sb.AppendLine("GEOMETRY " + MapName);
            sb.AppendLine("  owner objects      : " + owners.Count);
            sb.AppendLine("  groups (submeshes) : " + Groups.Count);
            sb.AppendLine("  vertices           : " + TotalVertices);
            sb.AppendLine("  triangles          : " + TotalTriangles);
            sb.AppendLine("  wall quads         : " + WallQuads);
            sb.AppendLine("  masked middles     : " + MaskedMiddles);
            sb.AppendLine("  moving walls       : " + MovingWalls);
            sb.AppendLine("  stretched walls    : " + StretchedWalls);
            sb.AppendLine("  floor triangles    : " + FloorTriangles);
            sb.AppendLine("  ceiling triangles  : " + CeilingTriangles);
            sb.AppendLine("  skipped degenerate : " + SkippedDegenerate);
            sb.AppendLine("  skipped no texture : " + SkippedMissingTexture);
            sb.AppendLine("  sky ceilings       : " + SkippedSkyCeilings);
            sb.AppendLine("  open subsectors    : " + OpenSubSectors);
            sb.AppendLine("  player start       : " + (HasPlayerStart
                ? (PlayerStart.ToString("F2") + " angle " + PlayerAngle)
                : "MISSING"));
            return sb.ToString();
        }
    }

    /// <summary>
    /// Converts a parsed Doom map into Unity meshes.
    ///
    /// Walls come from linedefs: a one-sided line is a single full-height quad,
    /// a two-sided line yields up to three parts (upper step, lower step and an
    /// optional see-through middle such as a grate).
    ///
    /// Floors and ceilings come from BSP subsectors rather than from sector
    /// outlines, and each leaf's polygon is reconstructed by clipping the map
    /// bounds against the partition half-planes on the way down the tree. This
    /// sidesteps polygon-with-holes triangulation entirely.
    ///
    /// When a <see cref="LevelActions"/> is supplied, sector planes that move at
    /// runtime are split into their own owner objects so the runtime can just
    /// translate a transform:
    ///
    ///   * A moving ceiling takes its own flat and, crucially, the upper wall
    ///     segments that hang from it on neighbouring lines. That upper wall is
    ///     the door slab you actually see, so it has to travel with the ceiling.
    ///   * A moving floor takes only its flat. The walls beside it are instead
    ///     stretched to cover the plane's whole travel range and left static,
    ///     which reveals shaft walls as a lift descends without needing the
    ///     geometry to be rebuilt.
    /// </summary>
    public sealed class GeometryBuilder
    {
        private DoomMap _map;
        private DoomGraphics _gfx;
        private LevelActions _actions;
        /// <summary>SW1xxx texture name to its SW2xxx "pressed" partner.</summary>
        private Dictionary<string, string> _switchPairs;
        private MapGeometry _geo;

        /// <summary>Exact polygon per BSP leaf, keyed by subsector index.</summary>
        private Dictionary<int, List<Vector2>> _subSectorPolys;

        public MapGeometry Build(DoomMap map, DoomGraphics gfx, LevelActions actions = null)
        {
            if (map == null) throw new ArgumentNullException("map");
            if (gfx == null) throw new ArgumentNullException("gfx");

            _map = map;
            _gfx = gfx;
            _actions = actions;
            _geo = new MapGeometry { MapName = map.Name };

            BuildSwitchPairs();
            BuildWalls();
            BuildFlats();
            _geo.SubSectorPolys = _subSectorPolys;
            ResolvePlayerStart();
            CollectSwitches();

            return _geo;
        }

        /// <summary>
        /// Doom's SW1xxx/SW2xxx texture pairs: the ordinary look of a
        /// switch and the "pressed" look it flips to when the line
        /// fires. Pairs come from the WAD's own texture set, so a WAD
        /// without the partner texture simply has no animated switch.
        /// </summary>
        private void BuildSwitchPairs()
        {
            _switchPairs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string name in _gfx.AllTextureNames)
            {
                if (name == null || !name.StartsWith("SW1") || name.Length < 4) continue;
                string on = "SW2" + name.Substring(3);
                if (_gfx.HasTexture(on)) _switchPairs[name] = on;
            }
        }

        /// <summary>
        /// Records one entry per linedef whose wall carries a switch
        /// texture. The walls themselves are already sitting in their
        /// own "SW&lt;line&gt;" groups; this is the runtime's index
        /// onto them.
        /// </summary>
        private void CollectSwitches()
        {
            foreach (var kv in _geo.Groups)
            {
                string owner = kv.Value.Owner;
                if (owner == null || owner.Length < 3 || !owner.StartsWith("SW")) continue;
                int lineIndex;
                if (!int.TryParse(owner.Substring(2), out lineIndex)) continue;
                string on;
                if (!_switchPairs.TryGetValue(kv.Value.TextureName, out on)) continue;
                _geo.Switches.Add(new SwitchWall
                {
                    LineIndex = lineIndex,
                    OffTexture = kv.Value.TextureName,
                    OnTexture = on
                });
            }
            _geo.Switches.Sort((a, b) => a.LineIndex.CompareTo(b.LineIndex));
        }

        // -------------------------------------------------------- mover lookup

        private MoverSector Mover(int sectorIndex)
        {
            if (_actions == null) return null;
            MoverSector m;
            return _actions.Movers.TryGetValue(sectorIndex, out m) ? m : null;
        }

        private MoverSector CeilingMover(int sectorIndex)
        {
            var m = Mover(sectorIndex);
            return (m != null && m.MovesCeiling) ? m : null;
        }

        private MoverSector FloorMover(int sectorIndex)
        {
            var m = Mover(sectorIndex);
            return (m != null && m.MovesFloor) ? m : null;
        }

        // ---------------------------------------------------------------- walls

        private void BuildWalls()
        {
            for (int i = 0; i < _map.Linedefs.Length; i++)
            {
                var ld = _map.Linedefs[i];

                var v1 = _map.Vertices[ld.StartVertex];
                var v2 = _map.Vertices[ld.EndVertex];
                var p1 = new Vector2(v1.X, v1.Y);
                var p2 = new Vector2(v2.X, v2.Y);

                float length = Vector2.Distance(p1, p2);
                if (length < 0.01f) { _geo.SkippedDegenerate++; continue; }

                // Right side faces along (dy, -dx) in Doom space, which becomes
                // (dy, 0, -dx) once Y maps to Z.
                Vector2 d = p2 - p1;
                var rightNormal = new Vector3(d.y, 0f, -d.x).normalized;

                if (ld.HasRight)
                    BuildSide(ld, i, p1, p2, length, rightNormal, true);
                if (ld.HasLeft)
                    BuildSide(ld, i, p2, p1, length, -rightNormal, false);
            }
        }

        /// <summary>
        /// Emits the wall parts for one side of a linedef. Points are given in
        /// the walking direction of that side so the horizontal texture offset
        /// runs the correct way.
        /// </summary>
        private void BuildSide(DoomLinedef ld, int lineIndex,
                               Vector2 from, Vector2 to, float length,
                               Vector3 facing, bool isRight)
        {
            ushort sdIndex = isRight ? ld.RightSidedef : ld.LeftSidedef;
            var sd = _map.Sidedefs[sdIndex];
            int sectorIndex = sd.Sector;
            var sector = _map.Sectors[sectorIndex];

            bool twoSided = ld.IsTwoSided;
            if (!twoSided)
            {
                // Solid wall: the middle texture spans the whole sector height.
                // If either plane of this sector travels, stretch to cover it so
                // no gap can open up behind a moving floor or ceiling.
                float bottom = sector.FloorHeight;
                float top = sector.CeilingHeight;

                var fm = FloorMover(sectorIndex);
                if (fm != null) { bottom = Math.Min(bottom, fm.MinFloor); _geo.StretchedWalls++; }
                var cm = CeilingMover(sectorIndex);
                if (cm != null) { top = Math.Max(top, cm.MaxCeiling); _geo.StretchedWalls++; }

                AddWall(MapGeometry.StaticOwner, sd.MiddleTexture, from, to, length,
                        bottom, top, sd, ld, lineIndex, WallPart.Middle, facing, sector, sector);
                return;
            }

            ushort otherIndex = isRight ? ld.LeftSidedef : ld.RightSidedef;
            var otherSd = _map.Sidedefs[otherIndex];
            int otherSectorIndex = otherSd.Sector;
            var other = _map.Sectors[otherSectorIndex];

            // Upper step: this ceiling is higher than the neighbour's. The quad
            // hangs from the NEIGHBOUR's ceiling, so a moving neighbour ceiling
            // is what carries it — this is the door slab case.
            if (sector.CeilingHeight > other.CeilingHeight)
            {
                // Two sky sectors meeting need no upper wall; Doom leaves the
                // opening so the sky shows through.
                if (!(sector.IsSky && other.IsSky))
                {
                    string owner = MapGeometry.StaticOwner;
                    float bottom = other.CeilingHeight;
                    float top = sector.CeilingHeight;

                    var otherCm = CeilingMover(otherSectorIndex);
                    var ownCm = CeilingMover(sectorIndex);

                    if (otherCm != null)
                    {
                        // Travels with the neighbour's ceiling.
                        owner = "C" + otherSectorIndex;
                        _geo.MovingWalls++;
                    }
                    else if (ownCm != null)
                    {
                        // Our own ceiling is the moving edge at the top; stretch
                        // so the wall still reaches when it rises.
                        top = Math.Max(top, ownCm.MaxCeiling);
                        _geo.StretchedWalls++;
                    }

                    AddWall(owner, sd.UpperTexture, from, to, length,
                            bottom, top, sd, ld, lineIndex, WallPart.Upper, facing, sector, other);
                }
            }

            // Lower step: the shaft wall between this floor and the neighbour's.
            //
            // A lift at rest sits flush with the floor around it, so comparing
            // the two heights finds nothing and the shaft ends up with no walls
            // at all once the lift descends — no texture and, worse, no collider
            // to keep the player in. The wall therefore has to be emitted
            // whenever the near floor can move, sized down to the lowest point
            // it ever reaches.
            //
            // When the neighbour's floor sits below this mover's rest
            // floor, the wall above the neighbour's floor has to
            // TRAVEL with the mover. At the mover's lowest point its
            // top edge lands exactly on the neighbour's floor, so the
            // player can step off — baked as a static wall it would
            // still block the exit down there. The part below the
            // neighbour's floor stays static and stretches down to the
            // mover's lowest position, keeping the shaft sealed while
            // the lift is above.
            //
            // Only downward stretching is safe. Extending the top up to a rising
            // neighbour's highest position would seal the space above that
            // neighbour's resting floor, and that space is open ground the player
            // is supposed to walk through.
            {
                var ownFm = FloorMover(sectorIndex);
                var otherFm = FloorMover(otherSectorIndex);
                float ownRest = sector.FloorHeight;
                float ownLow = ownFm != null
                    ? Math.Min(ownRest, ownFm.MinFloor)
                    : ownRest;

                if (ownFm != null && otherFm == null && other.FloorHeight < ownRest)
                {
                    // Static base: from the mover's lowest position up
                    // to the neighbour's floor.
                    if (other.FloorHeight > ownLow)
                    {
                        AddWall(MapGeometry.StaticOwner, sd.LowerTexture, from, to, length,
                                ownLow, other.FloorHeight, sd, ld, lineIndex,
                                WallPart.Lower, facing, sector, other);
                        _geo.StretchedWalls++;
                    }

                    // Travelling top: from the neighbour's floor (or the
                    // mover's lowest position, whichever is higher) up to
                    // the mover's rest floor. Rides with the lift, so at
                    // the bottom it is flush with the neighbour's floor.
                    float travelBottom = Math.Max(other.FloorHeight, ownLow);
                    if (ownRest > travelBottom)
                    {
                        AddWall("F" + sectorIndex, sd.LowerTexture, from, to, length,
                                travelBottom, ownRest, sd, ld, lineIndex,
                                WallPart.Lower, facing, sector, other);
                        _geo.MovingWalls++;
                    }
                }
                else if (ownFm == null && otherFm != null && other.FloorHeight > ownRest)
                {
                    // This side is static ground and the neighbour is the
                    // mover: the same travelling wall, seen from the
                    // neighbour's side of the line.
                    AddWall("F" + otherSectorIndex, sd.LowerTexture, from, to, length,
                            ownRest, other.FloorHeight, sd, ld, lineIndex,
                            WallPart.Lower, facing, sector, other);
                    _geo.MovingWalls++;
                }
                else
                {
                    float bottom = ownLow;
                    float top = other.FloorHeight;

                    if (ownFm != null && bottom < ownRest) _geo.StretchedWalls++;

                    if (top > bottom)
                    {
                        AddWall(MapGeometry.StaticOwner, sd.LowerTexture, from, to, length,
                                bottom, top, sd, ld, lineIndex, WallPart.Lower, facing, sector, other);
                    }
                }
            }

            // Middle texture on a portal: grates, fences, vines, transparent bars.
            //
            // Both sidedefs of a two-sided line normally name the same middle
            // texture, and the masked material is already drawn two-sided, so
            // emitting it per side stacks two coplanar copies. Their sidedef Y
            // offsets rarely agree, which reads as one vine sitting slightly
            // below its own duplicate. Emit once from the right side, unless
            // only the left side carries a texture.
            bool otherHasMiddle = !string.IsNullOrEmpty(otherSd.MiddleTexture) &&
                                  otherSd.MiddleTexture != "-";

            if ((isRight || !otherHasMiddle) &&
                !string.IsNullOrEmpty(sd.MiddleTexture) && sd.MiddleTexture != "-")
            {
                int bottom = Math.Max(sector.FloorHeight, other.FloorHeight);
                int top = Math.Min(sector.CeilingHeight, other.CeilingHeight);
                if (top > bottom)
                {
                    AddMaskedMiddle(sd.MiddleTexture, from, to, length,
                                    bottom, top, sd, ld, facing, sector);
                }
            }

            // An impassable two-sided line that carries no middle texture is an
            // invisible wall in Doom: nothing is drawn, yet the player cannot
            // cross it (the vanilla check is `ld->flags & ML_BLOCKING`). Give it
            // a transparent slab so it collides while staying unseen.
            bool selfHasMiddle = !string.IsNullOrEmpty(sd.MiddleTexture) &&
                                 sd.MiddleTexture != "-";
            if (ld.BlocksMovement && !selfHasMiddle && !otherHasMiddle)
            {
                int bottom = Math.Max(sector.FloorHeight, other.FloorHeight);
                int top = Math.Min(sector.CeilingHeight, other.CeilingHeight);
                if (top > bottom) AddBlocker(from, to, facing, bottom, top);
            }
        }

        /// <summary>
        /// A collider-only slab for an impassable two-sided line with no middle
        /// texture. It is textured with a 1x1 transparent image (see
        /// MapBaker.GetOrCreateTexture) so the cutout material draws nothing,
        /// while the mesh still blocks the CharacterController.
        /// </summary>
        private void AddBlocker(Vector2 from, Vector2 to, Vector3 facing,
                                float zBottom, float zTop)
        {
            var group = _geo.GetGroup(MapGeometry.BlockerOwner, MapGeometry.BlockerTexture, false, true);
            var color = new Color32(255, 255, 255, 255);

            Vector3 bl = DoomScale.ToUnity(from.x, zBottom, from.y);
            Vector3 br = DoomScale.ToUnity(to.x, zBottom, to.y);
            Vector3 tl = DoomScale.ToUnity(from.x, zTop, from.y);
            Vector3 tr = DoomScale.ToUnity(to.x, zTop, to.y);

            AddSolidSlab(group, bl, br, tl, tr, facing, 0f, 1f, 0f, 1f, color);
            _geo.InvisibleBlockers++;
        }

        private void AddWall(string owner, string texName, Vector2 from, Vector2 to, float length,
                             float zBottom, float zTop,
                             DoomSidedef sd, DoomLinedef ld, int lineIndex, WallPart part,
                             Vector3 facing, DoomSector sector, DoomSector other)
        {
            if (string.IsNullOrEmpty(texName) || texName == "-") return;
            if (zTop <= zBottom) { _geo.SkippedDegenerate++; return; }

            var def = _gfx.GetTextureDef(texName);
            if (def == null || def.Width <= 0 || def.Height <= 0)
            {
                _geo.SkippedMissingTexture++;
                return;
            }

            // A switch texture on an action line becomes its own
            // per-linedef object: the runtime swaps that object's
            // material to the "pressed" texture when the line
            // fires, which a submesh shared with other walls
            // could not do. Walls of a moving plane keep their
            // mover owner, so they still travel with it.
            string groupOwner = owner;
            if (owner == MapGeometry.StaticOwner && ld.Special != 0 &&
                _switchPairs.ContainsKey(texName))
            {
                groupOwner = "SW" + lineIndex;
            }

            var group = _geo.GetGroup(groupOwner, texName, false);
            if (groupOwner != owner && group.SwitchPair == null)
                group.SwitchPair = _switchPairs[texName];

            float texW = def.Width;
            float texH = def.Height;

            // Horizontal: texture pixels along the wall, offset by the sidedef.
            float u0 = sd.OffsetX / texW;
            float u1 = (sd.OffsetX + length) / texW;

            // Vertical: texture Y at the top edge, measured downward from the
            // top of the image in Doom's convention.
            float tyTop = VerticalPeg(part, ld.Flags, zBottom, zTop, texH, sector, other);
            tyTop += sd.OffsetY;

            // BuildTexture flipped rows for Unity, so V=1 is the image top.
            float vTop = 1f - tyTop / texH;
            float vBottom = 1f - (tyTop + (zTop - zBottom)) / texH;

            var color = LightColor(sector.LightLevel);

            Vector3 bl = DoomScale.ToUnity(from.x, zBottom, from.y);
            Vector3 br = DoomScale.ToUnity(to.x, zBottom, to.y);
            Vector3 tl = DoomScale.ToUnity(from.x, zTop, from.y);
            Vector3 tr = DoomScale.ToUnity(to.x, zTop, to.y);

            int i0 = group.AddVertex(bl, facing, new Vector2(u0, vBottom), color);
            int i1 = group.AddVertex(br, facing, new Vector2(u1, vBottom), color);
            int i2 = group.AddVertex(tr, facing, new Vector2(u1, vTop), color);
            int i3 = group.AddVertex(tl, facing, new Vector2(u0, vTop), color);

            group.AddTriangle(i0, i1, i2, facing);
            group.AddTriangle(i0, i2, i3, facing);
            _geo.WallQuads++;
        }

        /// <summary>
        /// Masked middle texture of a two-sided line: vines, grates, fences.
        ///
        /// Unlike an ordinary wall, this one is drawn exactly once and clipped to
        /// the opening — it never tiles vertically. Treating it as a tiling wall
        /// pushes V outside 0..1, and with a repeating sampler the top of the
        /// image reappears below the bottom, which reads as the texture being cut
        /// in half and swapped.
        ///
        /// The unpegged flag decides which edge it hangs from: by default the top
        /// of the image sits at the top of the opening, and LowerUnpegged instead
        /// rests its bottom on the floor.
        /// </summary>
        private void AddMaskedMiddle(string texName, Vector2 from, Vector2 to, float length,
                                     float zBottom, float zTop,
                                     DoomSidedef sd, DoomLinedef ld,
                                     Vector3 facing, DoomSector sector)
        {
            var def = _gfx.GetTextureDef(texName);
            if (def == null || def.Width <= 0 || def.Height <= 0)
            {
                _geo.SkippedMissingTexture++;
                return;
            }

            float texW = def.Width;
            float texH = def.Height;

            bool lowerUnpegged = (ld.Flags & LinedefFlags.LowerUnpegged) != 0;

            // World-space span the image occupies before clipping. Vanilla
            // computes the row-0 height as opening + rowoffset, so a positive
            // sidedef Y offset lifts the image up — the same direction the
            // ordinary wall path uses. Getting the sign the wrong way here
            // pushes the vines a couple of map units clear of the ceiling they
            // are supposed to hang from.
            float texTop, texBottom;
            if (lowerUnpegged)
            {
                texBottom = zBottom + sd.OffsetY;
                texTop = texBottom + texH;
            }
            else
            {
                texTop = zTop + sd.OffsetY;
                texBottom = texTop - texH;
            }

            // Clip to the opening; anything outside simply is not drawn.
            float drawTop = Mathf.Min(texTop, zTop);
            float drawBottom = Mathf.Max(texBottom, zBottom);
            if (drawTop - drawBottom < 0.01f) { _geo.SkippedDegenerate++; return; }

            // V runs 0 at the image bottom to 1 at its top, because the texture
            // rows were flipped when it was built for Unity.
            float vTop = (drawTop - texBottom) / texH;
            float vBottom = (drawBottom - texBottom) / texH;

            float u0 = sd.OffsetX / texW;
            float u1 = (sd.OffsetX + length) / texW;

            // Doom blocks a two-sided line only when its linedef
            // is flagged impassable (or its opening is too small
            // to fit through). Bars and grates carry that flag
            // and must stop the player; vines do not and stay
            // walkable, so the two go to different owners.
            string owner = ld.BlocksMovement
                ? MapGeometry.MaskedSolidOwner
                : MapGeometry.MaskedOwner;
            var group = _geo.GetGroup(owner, texName, false, true);
            var color = LightColor(sector.LightLevel);

            Vector3 bl = DoomScale.ToUnity(from.x, drawBottom, from.y);
            Vector3 br = DoomScale.ToUnity(to.x, drawBottom, to.y);
            Vector3 tl = DoomScale.ToUnity(from.x, drawTop, from.y);
            Vector3 tr = DoomScale.ToUnity(to.x, drawTop, to.y);

            if (owner == MapGeometry.MaskedSolidOwner)
            {
                // A zero-thickness quad is not enough for Unity's
                // CharacterController: its step-up probe tunnels
                // through a two-sided plane and lands on the floor
                // beyond, so the player "climbs" onto bars. Extrude
                // the quad into a thin closed slab so the step probe
                // meets real volume and the wall stays solid.
                AddSolidSlab(group, bl, br, tl, tr, facing,
                             u0, u1, vBottom, vTop, color);
            }
            else
            {
                int i0 = group.AddVertex(bl, facing, new Vector2(u0, vBottom), color);
                int i1 = group.AddVertex(br, facing, new Vector2(u1, vBottom), color);
                int i2 = group.AddVertex(tr, facing, new Vector2(u1, vTop), color);
                int i3 = group.AddVertex(tl, facing, new Vector2(u0, vTop), color);

                group.AddTriangle(i0, i1, i2, facing);
                group.AddTriangle(i0, i2, i3, facing);
            }
            _geo.MaskedMiddles++;
        }

        /// <summary>
        /// Extrudes a masked middle quad into a thin closed box so the
        /// CharacterController cannot step-tunnel through it. The front
        /// and back faces carry the texture; the four rim faces reuse
        /// the corner UVs and show only a sliver, which a cutout
        /// texture hides anyway.
        /// </summary>
        private static void AddSolidSlab(
            SurfaceGroup group, Vector3 bl, Vector3 br, Vector3 tl, Vector3 tr,
            Vector3 facing, float u0, float u1, float vBottom, float vTop, Color32 color)
        {
            // A few map units is far thinner than the player's capsule
            // (radius 0.5 m), so collision stays reliable while the rim
            // is barely visible.
            float half = DoomScale.Scale * 4f * 0.5f;

            Vector3 n = facing;                       // outward wall normal
            Vector3 blB = bl - n * half, brB = br - n * half,
                    tlB = tl - n * half, trB = tr - n * half;
            Vector3 blF = bl + n * half, brF = br + n * half,
                    tlF = tl + n * half, trF = tr + n * half;

            // Direction along the wall, for the two end rims.
            Vector3 along = br - bl; along.y = 0f;
            if (along.sqrMagnitude > 1e-8f) along.Normalize();

            Vector2 uvBL = new Vector2(u0, vBottom), uvBR = new Vector2(u1, vBottom);
            Vector2 uvTR = new Vector2(u1, vTop),    uvTL = new Vector2(u0, vTop);

            int aBLB = group.AddVertex(blB, -n, uvBL, color);
            int aBRB = group.AddVertex(brB, -n, uvBR, color);
            int aTLB = group.AddVertex(tlB, -n, uvTL, color);
            int aTRB = group.AddVertex(trB, -n, uvTR, color);
            int aBLF = group.AddVertex(blF, n, uvBL, color);
            int aBRF = group.AddVertex(brF, n, uvBR, color);
            int aTLF = group.AddVertex(tlF, n, uvTL, color);
            int aTRF = group.AddVertex(trF, n, uvTR, color);

            // Front (+n) and back (-n) faces carry the texture.
            group.AddTriangle(aBLF, aBRF, aTRF, n);
            group.AddTriangle(aBLF, aTRF, aTLF, n);
            group.AddTriangle(aBRB, aBLB, aTLB, -n);
            group.AddTriangle(aBRB, aTLB, aTRB, -n);

            // Top and bottom rims.
            group.AddTriangle(aTLB, aTRB, aTRF, Vector3.up);
            group.AddTriangle(aTLB, aTRF, aTLF, Vector3.up);
            group.AddTriangle(aBLB, aBRB, aBRF, Vector3.down);
            group.AddTriangle(aBLB, aBRF, aBLF, Vector3.down);

            // End rims at each end of the segment.
            group.AddTriangle(aBLB, aBLF, aTLF, -along);
            group.AddTriangle(aBLB, aTLF, aTLB, -along);
            group.AddTriangle(aBRB, aBRF, aTRF, along);
            group.AddTriangle(aBRB, aTRF, aTRB, along);
        }

        /// <summary>
        /// Doom's peg flags decide whether a texture hangs from the top of a
        /// wall segment or sits on its bottom. Getting this wrong makes doors
        /// and steps look like the texture slides as heights change.
        /// </summary>
        private static float VerticalPeg(WallPart part, LinedefFlags flags,
                                         float zBottom, float zTop, float texH,
                                         DoomSector sector, DoomSector other)
        {
            bool lowerUnpegged = (flags & LinedefFlags.LowerUnpegged) != 0;
            bool upperUnpegged = (flags & LinedefFlags.UpperUnpegged) != 0;
            float height = zTop - zBottom;

            switch (part)
            {
                case WallPart.Upper:
                    // Pegged by default to the bottom of the upper section.
                    return upperUnpegged ? 0f : texH - height;

                case WallPart.Lower:
                    // Unpegged continues the alignment of the ceiling above.
                    return lowerUnpegged ? (sector.CeilingHeight - zTop) : 0f;

                default: // Middle
                    return lowerUnpegged ? texH - height : 0f;
            }
        }

        // ---------------------------------------------------------------- flats

        private void BuildFlats()
        {
            if (_map.SubSectors.Length == 0) return;

            BuildSubSectorPolygons();

            for (int ssi = 0; ssi < _map.SubSectors.Length; ssi++)
            {
                List<Vector2> poly;
                if (!_subSectorPolys.TryGetValue(ssi, out poly) || poly.Count < 3)
                {
                    _geo.OpenSubSectors++;
                    continue;
                }

                int sectorIndex = _map.GetSubSectorSector(ssi);
                if (sectorIndex < 0 || sectorIndex >= _map.Sectors.Length) continue;

                var sector = _map.Sectors[sectorIndex];
                var color = LightColor(sector.LightLevel);

                string floorOwner = FloorMover(sectorIndex) != null
                    ? "F" + sectorIndex : MapGeometry.StaticOwner;
                AddFlat(floorOwner, poly, sector.FloorHeight, sector.FloorTexture,
                        Vector3.up, color, true);

                if (sector.IsSky)
                {
                    _geo.SkippedSkyCeilings++;
                }
                else
                {
                    string ceilOwner = CeilingMover(sectorIndex) != null
                        ? "C" + sectorIndex : MapGeometry.StaticOwner;
                    AddFlat(ceilOwner, poly, sector.CeilingHeight, sector.CeilingTexture,
                            Vector3.down, color, false);
                }
            }
        }

        private void AddFlat(string owner, List<Vector2> hull, float height, string flatName,
                             Vector3 normal, Color32 color, bool isFloor)
        {
            if (string.IsNullOrEmpty(flatName) || flatName == "-") return;
            if (string.Equals(flatName, DoomGraphics.SkyFlat, StringComparison.OrdinalIgnoreCase))
                return;
            if (!_gfx.HasFlat(flatName)) { _geo.SkippedMissingTexture++; return; }

            var group = _geo.GetGroup(owner, flatName, true);

            // Flats tile on a fixed 64-unit world grid, which is why aligned
            // floor patterns run continuously across sector boundaries.
            int baseIndex = group.Vertices.Count;
            for (int i = 0; i < hull.Count; i++)
            {
                var p = hull[i];
                group.AddVertex(
                    DoomScale.ToUnity(p.x, height, p.y),
                    normal,
                    new Vector2(p.x / 64f, p.y / 64f),
                    color);
            }

            // Fan triangulation is valid because the polygon is convex.
            for (int i = 1; i < hull.Count - 1; i++)
            {
                group.AddTriangle(baseIndex, baseIndex + i, baseIndex + i + 1, normal);
                if (isFloor) _geo.FloorTriangles++; else _geo.CeilingTriangles++;
            }
        }

        // ------------------------------------------------- subsector polygons

        /// <summary>
        /// Exact polygon of every BSP leaf.
        ///
        /// A subsector's boundary is made of two different things: its own segs,
        /// which lie on real linedefs, and the BSP partition lines inherited from
        /// its ancestors, for which no vertices exist anywhere in the WAD. So the
        /// region is reconstructed by starting from the map bounding box and
        /// clipping it against every partition half-plane on the way down, then
        /// against each seg half-plane at the leaf. Both sets are needed: the
        /// partitions alone leave the region unbounded where a seg should close
        /// it, and the segs alone leave gaps where a partition should.
        /// </summary>
        private void BuildSubSectorPolygons()
        {
            _subSectorPolys = new Dictionary<int, List<Vector2>>(_map.SubSectors.Length);

            var start = BoundsPolygon();

            if (_map.Nodes.Length == 0)
            {
                // No BSP: every subsector is a convex region that its own segs
                // close on their own, so clipping the map bounds against those
                // seg half-planes reconstructs it exactly. That is what a
                // node-less test map relies on.
                for (int ssi = 0; ssi < _map.SubSectors.Length; ssi++)
                {
                    var poly = ClipBySegs(start, ssi);
                    if (poly != null && poly.Count >= 3 && PolygonArea(poly) > 1f)
                        _subSectorPolys[ssi] = poly;
                }
                return;
            }

            // The root is the last node, per the WAD format.
            DescendNode(_map.Nodes.Length - 1, start, 0);
        }

        private void DescendNode(int nodeIndex, List<Vector2> poly, int depth)
        {
            if (poly == null || poly.Count < 3) return;
            if (depth > 512) return;                     // guard against a cyclic tree
            if (nodeIndex < 0 || nodeIndex >= _map.Nodes.Length) return;

            var n = _map.Nodes[nodeIndex];

            // Half-plane of the partition line: s = dy*(x-px) - dx*(y-py).
            // s >= 0 is Doom's right/front side.
            float a = n.PartitionDY;
            float b = -(float)n.PartitionDX;
            float c = (float)n.PartitionDX * n.PartitionY - (float)n.PartitionDY * n.PartitionX;

            HandleChild(n.RightChild, ClipHalfPlane(poly, a, b, c), depth);
            HandleChild(n.LeftChild, ClipHalfPlane(poly, -a, -b, -c), depth);
        }

        private void HandleChild(ushort child, List<Vector2> poly, int depth)
        {
            if (poly == null || poly.Count < 3) return;

            if (DoomNode.IsSubSector(child))
            {
                int ssi = DoomNode.ChildIndex(child);
                if (ssi >= _map.SubSectors.Length) return;

                var clipped = ClipBySegs(poly, ssi);
                if (clipped != null && clipped.Count >= 3 && PolygonArea(clipped) > 1f)
                    _subSectorPolys[ssi] = clipped;
            }
            else
            {
                DescendNode(DoomNode.ChildIndex(child), poly, depth + 1);
            }
        }

        /// <summary>
        /// Clips against each seg of the subsector. Segs are stored already
        /// oriented for their side, so the interior always lies on the right of
        /// the seg direction — the same sign convention as the partitions.
        /// </summary>
        private List<Vector2> ClipBySegs(List<Vector2> poly, int subSectorIndex)
        {
            var ss = _map.SubSectors[subSectorIndex];

            for (int i = 0; i < ss.SegCount; i++)
            {
                if (poly == null || poly.Count < 3) return poly;

                var seg = _map.Segs[ss.FirstSeg + i];
                var v1 = _map.Vertices[seg.StartVertex];
                var v2 = _map.Vertices[seg.EndVertex];

                float dx = v2.X - v1.X;
                float dy = v2.Y - v1.Y;
                if (dx == 0f && dy == 0f) continue;

                float a = dy;
                float b = -dx;
                float c = dx * (float)v1.Y - dy * (float)v1.X;

                poly = ClipHalfPlane(poly, a, b, c);
            }
            return poly;
        }

        /// <summary>
        /// Sutherland-Hodgman clip of a convex polygon, keeping the side where
        /// a*x + b*y + c >= 0. The plane is normalised first so the tolerance is
        /// a real distance in map units rather than an arbitrary scale.
        /// </summary>
        private static List<Vector2> ClipHalfPlane(List<Vector2> poly, float a, float b, float c)
        {
            float len = Mathf.Sqrt(a * a + b * b);
            if (len < 1e-6f) return poly;
            a /= len; b /= len; c /= len;

            const float eps = 0.02f;        // map units
            int n = poly.Count;
            var result = new List<Vector2>(n + 4);

            for (int i = 0; i < n; i++)
            {
                Vector2 p = poly[i];
                Vector2 q = poly[(i + 1) % n];

                float sp = a * p.x + b * p.y + c;
                float sq = a * q.x + b * q.y + c;

                bool inP = sp >= -eps;
                bool inQ = sq >= -eps;

                if (inP) AddUnique(result, p);

                if (inP != inQ)
                {
                    float denom = sp - sq;
                    if (Mathf.Abs(denom) > 1e-9f)
                    {
                        float t = sp / denom;
                        if (t > 0f && t < 1f) AddUnique(result, p + (q - p) * t);
                    }
                }
            }
            return result;
        }

        private static void AddUnique(List<Vector2> list, Vector2 p)
        {
            if (list.Count > 0)
            {
                var last = list[list.Count - 1];
                if (Mathf.Abs(last.x - p.x) < 0.01f && Mathf.Abs(last.y - p.y) < 0.01f) return;
            }
            list.Add(p);
        }

        /// <summary>Counter-clockwise box covering the whole map with slack.</summary>
        private List<Vector2> BoundsPolygon()
        {
            int minX, minY, maxX, maxY;
            _map.GetBounds(out minX, out minY, out maxX, out maxY);

            const float pad = 256f;
            float x0 = minX - pad, y0 = minY - pad;
            float x1 = maxX + pad, y1 = maxY + pad;

            return new List<Vector2>(4)
            {
                new Vector2(x0, y0),
                new Vector2(x1, y0),
                new Vector2(x1, y1),
                new Vector2(x0, y1)
            };
        }

        private static float PolygonArea(List<Vector2> poly)
        {
            float sum = 0f;
            for (int i = 0; i < poly.Count; i++)
            {
                Vector2 p = poly[i];
                Vector2 q = poly[(i + 1) % poly.Count];
                sum += p.x * q.y - q.x * p.y;
            }
            return Mathf.Abs(sum) * 0.5f;
        }

        // -------------------------------------------------------------- helpers

        /// <summary>
        /// Sector light level becomes vertex colour. Doom's light ramp is not
        /// linear, so a mild curve keeps dark rooms from turning pure black.
        /// </summary>
        private static Color32 LightColor(int lightLevel)
        {
            float l = Mathf.Clamp01(lightLevel / 255f);
            l = Mathf.Lerp(0.12f, 1f, Mathf.Pow(l, 0.85f));
            byte b = (byte)Mathf.RoundToInt(l * 255f);
            return new Color32(b, b, b, 255);
        }

        private void ResolvePlayerStart()
        {
            DoomThing t;
            if (!_map.TryGetPlayerStart(out t)) return;

            int sectorHeight = FindFloorHeightAt(t.X, t.Y);
            _geo.PlayerStart = DoomScale.ToUnity(t.X, sectorHeight + 41, t.Y); // 41 = eye height
            _geo.PlayerAngle = t.Angle;
            _geo.HasPlayerStart = true;
        }

        /// <summary>
        /// Floor height under a point. When the leaf polygons are available
        /// (both node and node-less maps) they settle it exactly; otherwise the
        /// BSP is walked the way the runtime will.
        /// </summary>
        private int FindFloorHeightAt(float x, float y)
        {
            int sec = SectorAtPoint(x, y);
            if (sec >= 0) return _map.Sectors[sec].FloorHeight;

            if (_map.Nodes.Length == 0) return 0;

            int node = _map.Nodes.Length - 1;   // root is the last node
            while (!DoomNode.IsSubSector((ushort)node))
            {
                var n = _map.Nodes[node];
                float side = (x - n.PartitionX) * n.PartitionDY -
                             (y - n.PartitionY) * n.PartitionDX;
                ushort child = side <= 0f ? n.LeftChild : n.RightChild;

                if (DoomNode.IsSubSector(child))
                {
                    int s = _map.GetSubSectorSector(DoomNode.ChildIndex(child));
                    return s >= 0 ? _map.Sectors[s].FloorHeight : 0;
                }
                node = DoomNode.ChildIndex(child);
            }
            return 0;
        }

        /// <summary>
        /// Sector under a map point, or -1 when it lands outside.
        ///
        /// The BSP is walked first: it names exactly one leaf, the way the
        /// runtime does. Scanning the leaf polygons instead was not exact — a
        /// degenerate leaf (collinear or duplicate vertices, which real maps
        /// do contain) has no half-plane of its own, so it answered "inside"
        /// for every point and the first such leaf in the dictionary won. A
        /// thing then borrowed a stranger's floor and floated out of its room.
        /// </summary>
        private int SectorAtPoint(float x, float y)
        {
            if (_map.Nodes != null && _map.Nodes.Length > 0)
            {
                int node = _map.Nodes.Length - 1;   // root is the last node
                int guard = 0;
                while (guard++ <= _map.Nodes.Length && !DoomNode.IsSubSector((ushort)node))
                {
                    var n = _map.Nodes[node];
                    float side = (x - n.PartitionX) * n.PartitionDY -
                                 (y - n.PartitionY) * n.PartitionDX;
                    ushort child = side <= 0f ? n.LeftChild : n.RightChild;

                    if (DoomNode.IsSubSector(child))
                    {
                        return _map.GetSubSectorSector(DoomNode.ChildIndex(child));
                    }
                    node = DoomNode.ChildIndex(child);
                }
            }
            if (_subSectorPolys == null) return -1;
            foreach (var kv in _subSectorPolys)
            {
                if (PointInConvex(kv.Value, x, y))
                {
                    int sec = _map.GetSubSectorSector(kv.Key);
                    if (sec >= 0) return sec;
                }
            }
            return -1;
        }

        /// <summary>True when (x,y) is inside a convex polygon's half-planes.</summary>
        public static bool PointInConvex(List<Vector2> poly, float x, float y)
        {
            if (poly == null || poly.Count < 3) return false;
            // A leaf with no area covers nothing. Its edges are collinear, so
            // every cross product is zero and the old test said "inside" for
            // any point at all.
            if (PolygonArea(poly) < 0.5f) return false;

            float area = 0f;
            for (int i = 0; i < poly.Count; i++)
            {
                Vector2 p = poly[i];
                Vector2 q = poly[(i + 1) % poly.Count];
                area += p.x * q.y - q.x * p.y;
            }
            float sign = area < 0f ? -1f : 1f;   // clockwise leaves count too

            for (int i = 0; i < poly.Count; i++)
            {
                Vector2 p = poly[i];
                Vector2 q = poly[(i + 1) % poly.Count];
                float cross = (q.x - p.x) * (y - p.y) - (q.y - p.y) * (x - p.x);
                if (cross * sign < -0.05f) return false;
            }
            return true;
        }
    }
}