using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>
    /// Writes a small PWAD of its own and bakes it, so the port can be exercised
    /// on geometry whose behaviour is known rather than on E1M1's 3000 lines.
    ///
    /// The map is deliberately built from axis-aligned rectangles. A rectangle is
    /// convex, and a convex sector needs no BSP: the region of a subsector is just
    /// its own outline, so the WAD can ship SEGS and SSECTORS without any NODES
    /// lump at all. GeometryBuilder already rebuilds a leaf polygon by clipping
    /// the map bounds against the leaf's segs, which is exactly this case. See
    /// "node-less" in BuildSubSectorPolygons.
    ///
    /// Linedefs are not authored by hand either. Every sector contributes its
    /// four boundary edges, oriented so the sector is on their right, and a
    /// shared edge - the same pair of vertices appearing twice, once from each
    /// side - becomes one two-sided line. Edges that no neighbour claims stay
    /// one-sided. Edges are also split wherever another sector's corner lands in
    /// their middle, which is what keeps T-junctions from leaving gaps.
    ///
    /// No textures live here: the map is geometry only and borrows every wall,
    /// flat and sprite from freedoom1.wad through the two-WAD overload of
    /// MapBaker.Bake. That is the same arrangement a custom user level gets.
    ///
    /// The layout is a start room, a corridor with a manual door, a hall with a
    /// nukage pit (sector special 7) beside a lift, and an exit switch - enough
    /// to walk through the pieces the port needs to get right.
    /// </summary>
    public static class TestMapBuilder
    {
        /// <summary>Next to the IWADs, outside Assets, so Unity never imports it.</summary>
        public const string WadPath = "DoomWads/doomtest.wad";

        public const string MapName = "MAP01";

        /// <summary>Matches MapBaker's naming: file name without extension, uppercased.</summary>
        public const string WadKey = "DOOMTEST";

        private const int LightLevel = 160;

        // ------------------------------------------------------------ the layout

        private sealed class SectorSpec
        {
            public string Name;
            public int X0, Y0, X1, Y1;
            public int Floor, Ceiling;
            public string FloorTex, CeilTex, WallTex;
            public int Special, Tag;
        }

        /// <summary>Per-edge override: which texture a sector puts on one of its sides.</summary>
        private sealed class EdgeSpec
        {
            public int Sector;
            /// <summary>0 west, 1 north, 2 east, 3 south - the sector's own boundary order.</summary>
            public int Edge;
            public string Wall;
            public string Upper;
            public string Lower;
        }

        /// <summary>A special pinned to one line, found by its endpoints in either order.</summary>
        private sealed class LineSpec
        {
            public int X1, Y1, X2, Y2;
            public int Special;
            public int Tag;
            /// <summary>
            /// Forces this sector onto the left of the line, which is where a
            /// manual door looks for the sector it operates on.
            /// </summary>
            public int SectorOnLeft = -1;
        }

        private sealed class ThingSpec
        {
            public int Type, X, Y, Angle;
            public int Flags = 7;                     // all three skills
        }

        private static List<SectorSpec> DefaultSectors()
        {
            return new List<SectorSpec>
            {
                new SectorSpec { Name = "start",    X0 =   0, Y0 =  0, X1 = 128, Y1 = 128,
                                 Floor =   0, Ceiling = 128, FloorTex = "FLOOR4_8", CeilTex = "CEIL3_5",
                                 WallTex = "STARTAN3" },
                new SectorSpec { Name = "corridor", X0 = 128, Y0 = 48, X1 = 224, Y1 =  80,
                                 Floor =   0, Ceiling = 128, FloorTex = "FLOOR4_8", CeilTex = "CEIL3_5",
                                 WallTex = "STARTAN2" },
                // A shut door: ceiling resting on the floor, tag 1 for the two
                // lines the player uses.
                new SectorSpec { Name = "door",     X0 = 224, Y0 = 48, X1 = 248, Y1 =  80,
                                 Floor =   0, Ceiling =   0, FloorTex = "FLOOR4_8", CeilTex = "CEIL3_5",
                                 WallTex = "BIGDOOR1", Tag = 1 },
                new SectorSpec { Name = "hall",     X0 = 248, Y0 = 48, X1 = 384, Y1 = 112,
                                 Floor =   0, Ceiling = 160, FloorTex = "FLOOR4_8", CeilTex = "CEIL1_1",
                                 WallTex = "BROWNGRN" },
                // The lift sits flush with the hall and next to the pit, so using
                // it drops the platform to the pit floor and brings it back.
                new SectorSpec { Name = "lift",     X0 = 288, Y0 =  0, X1 = 320, Y1 =  48,
                                 Floor =   0, Ceiling = 160, FloorTex = "FLOOR0_1", CeilTex = "CEIL1_1",
                                 WallTex = "METAL1", Tag = 2 },
                // 5% nukage, 32 units down: deep enough that the lift is the way
                // back out.
                new SectorSpec { Name = "pit",      X0 = 320, Y0 =  0, X1 = 384, Y1 =  48,
                                 Floor = -32, Ceiling = 160, FloorTex = "NUKAGE1", CeilTex = "CEIL1_1",
                                 WallTex = "GSTONE1", Special = 7 },
            };
        }

        private static List<EdgeSpec> DefaultEdges()
        {
            return new List<EdgeSpec>
            {
                // The door face is drawn from whichever side has the taller
                // ceiling, so both openings carry the door texture themselves.
                new EdgeSpec { Sector = 1, Edge = 2, Upper = "BIGDOOR1" },
                new EdgeSpec { Sector = 3, Edge = 0, Upper = "BIGDOOR1" },
                // Exit switch on the hall's east wall.
                new EdgeSpec { Sector = 3, Edge = 2, Wall = "SW1EXIT" },
            };
        }

        private static List<LineSpec> DefaultLines()
        {
            return new List<LineSpec>
            {
                // Manual doors (special 1) act on the sector behind the line,
                // which is the left one, so the door sector is forced left.
                new LineSpec { X1 = 224, Y1 = 48, X2 = 224, Y2 = 80, Special = 1, SectorOnLeft = 2 },
                new LineSpec { X1 = 248, Y1 = 48, X2 = 248, Y2 = 80, Special = 1, SectorOnLeft = 2 },
                // Lift, tag 2, callable from the hall and from the pit.
                new LineSpec { X1 = 288, Y1 = 48, X2 = 320, Y2 = 48, Special = 62, Tag = 2 },
                new LineSpec { X1 = 320, Y1 =  0, X2 = 320, Y2 = 48, Special = 62, Tag = 2 },
                // Exit switch, fired by use.
                new LineSpec { X1 = 384, Y1 = 48, X2 = 384, Y2 = 112, Special = 51 },
            };
        }

        private static List<ThingSpec> DefaultThings()
        {
            return new List<ThingSpec>
            {
                new ThingSpec { Type = 1,    X =  48, Y =  64, Angle = 0 },    // player 1 start, facing east
                new ThingSpec { Type = 2001, X =  80, Y =  32, Angle = 90 },   // shotgun
                new ThingSpec { Type = 2019, X =  80, Y =  96, Angle = 270 },  // blue armor
                new ThingSpec { Type = 2007, X = 112, Y =  64 },               // clip
                new ThingSpec { Type = 5,    X =  24, Y = 110 },               // blue keycard
                new ThingSpec { Type = 2049, X = 300, Y =  72 },               // box of shells
                new ThingSpec { Type = 2012, X = 270, Y = 104 },               // medikit
                new ThingSpec { Type = 2002, X = 368, Y =  32 },               // chaingun, out in the nukage
                new ThingSpec { Type = 2025, X = 352, Y =  24 },               // radiation suit, beside it
                new ThingSpec { Type = 2015, X = 304, Y =  24 },               // armor bonus, on the lift
            };
        }

        // ------------------------------------------------------------- the build

        /// <summary>One piece of a sector's boundary, always with the sector on its right.</summary>
        private struct SubEdge
        {
            public int Sector;
            public int Edge;
            public int V1, V2;
        }

        private sealed class LineRec
        {
            public int Start, End;
            public int RightSector, RightEdge;
            public int LeftSector = -1, LeftEdge = -1;
            public int Special, Tag;
        }

        /// <summary>Writes the PWAD to disk and returns its path.</summary>
        public static string BuildWad()
        {
            var sectors = DefaultSectors();
            var edgeSpecs = DefaultEdges();
            var lineSpecs = DefaultLines();

            // -- vertices: every corner of every rectangle, shared where equal --
            var vertKey = new Dictionary<long, int>();
            var vx = new List<int>();
            var vy = new List<int>();

            Func<int, int, int> Vert = (x, y) =>
            {
                long k = ((long)(x + 32768) << 16) | (uint)(y + 32768);
                int i;
                if (vertKey.TryGetValue(k, out i)) return i;
                i = vx.Count;
                vertKey[k] = i;
                vx.Add(x);
                vy.Add(y);
                return i;
            };

            foreach (var s in sectors)
            {
                Vert(s.X0, s.Y0); Vert(s.X0, s.Y1); Vert(s.X1, s.Y1); Vert(s.X1, s.Y0);
            }

            // -- sector boundary edges, split at every other sector's corner --
            // Corners in this order walk the rectangle clockwise, which puts the
            // interior on the right of each edge - the orientation the baker's
            // seg clipping expects.
            var subEdges = new List<SubEdge>();

            for (int si = 0; si < sectors.Count; si++)
            {
                var s = sectors[si];
                int[] cx = { s.X0, s.X0, s.X1, s.X1 };
                int[] cy = { s.Y0, s.Y1, s.Y1, s.Y0 };

                for (int e = 0; e < 4; e++)
                {
                    int x1 = cx[e], y1 = cy[e];
                    int x2 = cx[(e + 1) % 4], y2 = cy[(e + 1) % 4];
                    int v1 = Vert(x1, y1), v2 = Vert(x2, y2);

                    int dx = x2 - x1, dy = y2 - y1;
                    int len2 = dx * dx + dy * dy;

                    var inside = new List<int>();
                    for (int vi = 0; vi < vx.Count; vi++)
                    {
                        if (vi == v1 || vi == v2) continue;
                        int px = vx[vi] - x1, py = vy[vi] - y1;
                        if (dx * py - dy * px != 0) continue;          // off the line
                        int dot = px * dx + py * dy;
                        if (dot <= 0 || dot >= len2) continue;         // not between
                        inside.Add(vi);
                    }

                    inside.Sort((a, b) =>
                    {
                        int da = (vx[a] - x1) * dx + (vy[a] - y1) * dy;
                        int db = (vx[b] - x1) * dx + (vy[b] - y1) * dy;
                        return da.CompareTo(db);
                    });

                    int prev = v1;
                    foreach (int vi in inside)
                    {
                        subEdges.Add(new SubEdge { Sector = si, Edge = e, V1 = prev, V2 = vi });
                        prev = vi;
                    }
                    subEdges.Add(new SubEdge { Sector = si, Edge = e, V1 = prev, V2 = v2 });
                }
            }

            // -- pair the edges up into linedefs --
            // A shared edge arrives twice, once from each side and in opposite
            // directions; whichever copy comes first sets the direction the line
            // is stored in, and its sector is the right (front) side.
            var bySeg = new Dictionary<long, List<int>>();
            for (int i = 0; i < subEdges.Count; i++)
            {
                var se = subEdges[i];
                int lo = Math.Min(se.V1, se.V2), hi = Math.Max(se.V1, se.V2);
                long k = ((long)lo << 32) | (uint)hi;

                List<int> list;
                if (!bySeg.TryGetValue(k, out list)) { list = new List<int>(2); bySeg[k] = list; }
                list.Add(i);
            }

            var lines = new List<LineRec>();
            var lineOfSeg = new Dictionary<long, int>();

            foreach (var kv in bySeg)
            {
                if (kv.Value.Count > 2)
                    throw new InvalidOperationException(
                        "test map: " + kv.Value.Count + " sectors share one edge; only rectangles meeting edge to edge are supported");

                var first = subEdges[kv.Value[0]];
                var rec = new LineRec
                {
                    Start = first.V1,
                    End = first.V2,
                    RightSector = first.Sector,
                    RightEdge = first.Edge
                };

                if (kv.Value.Count == 2)
                {
                    var other = subEdges[kv.Value[1]];
                    rec.LeftSector = other.Sector;
                    rec.LeftEdge = other.Edge;
                }

                var spec = FindLine(lineSpecs, vx, vy, rec.Start, rec.End);
                if (spec != null)
                {
                    rec.Special = spec.Special;
                    rec.Tag = spec.Tag;

                    // Reverse the stored direction when the caller wants a
                    // particular sector on the left - a manual door finds its
                    // target there.
                    if (spec.SectorOnLeft >= 0 && rec.RightSector == spec.SectorOnLeft)
                    {
                        int t = rec.Start; rec.Start = rec.End; rec.End = t;
                        t = rec.RightSector; rec.RightSector = rec.LeftSector; rec.LeftSector = t;
                        t = rec.RightEdge; rec.RightEdge = rec.LeftEdge; rec.LeftEdge = t;
                    }
                }

                lineOfSeg[kv.Key] = lines.Count;
                lines.Add(rec);
            }

            // -- sidedefs, one per line side --
            var side = new List<string[]>();                // upper, lower, middle, sector
            var lineRightSide = new List<int>();
            var lineLeftSide = new List<int>();

            for (int i = 0; i < lines.Count; i++)
            {
                var l = lines[i];

                lineRightSide.Add(side.Count);
                side.Add(MakeSide(sectors, edgeSpecs, l.RightSector, l.RightEdge, l.LeftSector));

                if (l.LeftSector >= 0)
                {
                    lineLeftSide.Add(side.Count);
                    side.Add(MakeSide(sectors, edgeSpecs, l.LeftSector, l.LeftEdge, l.RightSector));
                }
                else
                {
                    lineLeftSide.Add(-1);
                }
            }

            // -- segs: one subsector per sector, its four sides in order --
            var segs = new List<int[]>();                   // start, end, angle, line, side
            var ssFirst = new List<int>();
            var ssCount = new List<int>();

            for (int si = 0; si < sectors.Count; si++)
            {
                ssFirst.Add(segs.Count);

                for (int i = 0; i < subEdges.Count; i++)
                {
                    var se = subEdges[i];
                    if (se.Sector != si) continue;

                    int lo = Math.Min(se.V1, se.V2), hi = Math.Max(se.V1, se.V2);
                    int lineIndex = lineOfSeg[((long)lo << 32) | (uint)hi];
                    var l = lines[lineIndex];

                    // Side 0 when the seg runs the way the line is stored, 1 when
                    // it runs against it. The baker reads the sector off the first
                    // seg of a subsector, so this has to be right.
                    int sgSide = (se.V1 == l.Start && se.V2 == l.End) ? 0 : 1;

                    double ang = Math.Atan2(vy[se.V2] - vy[se.V1], vx[se.V2] - vx[se.V1]);
                    short bam = (short)Math.Round(ang * 65536.0 / (Math.PI * 2.0));

                    segs.Add(new int[] { se.V1, se.V2, bam, lineIndex, sgSide });
                }

                ssCount.Add(segs.Count - ssFirst[si]);
            }

            // -- serialise --
            byte[] lumpThings = ThingsLump(DefaultThings());
            byte[] lumpLinedefs = LinedefsLump(lines, lineRightSide, lineLeftSide, vx, vy);
            byte[] lumpSidedefs = SidedefsLump(side);
            byte[] lumpVertexes = VertexesLump(vx, vy);
            byte[] lumpSegs = SegsLump(segs);
            byte[] lumpSsectors = SsectorsLump(ssFirst, ssCount);
            byte[] lumpSectors = SectorsLump(sectors);

            var lumps = new List<KeyValuePair<string, byte[]>>
            {
                new KeyValuePair<string, byte[]>(MapName, new byte[0]),
                new KeyValuePair<string, byte[]>("THINGS", lumpThings),
                new KeyValuePair<string, byte[]>("LINEDEFS", lumpLinedefs),
                new KeyValuePair<string, byte[]>("SIDEDEFS", lumpSidedefs),
                new KeyValuePair<string, byte[]>("VERTEXES", lumpVertexes),
                new KeyValuePair<string, byte[]>("SEGS", lumpSegs),
                new KeyValuePair<string, byte[]>("SSECTORS", lumpSsectors),
                new KeyValuePair<string, byte[]>("SECTORS", lumpSectors),
            };

            string path = System.IO.Path.GetFullPath(WadPath);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            WriteWad(path, lumps);

            return WadPath;
        }

        /// <summary>Textures and sector for one side of a line.</summary>
        private static string[] MakeSide(
            List<SectorSpec> sectors, List<EdgeSpec> specs, int sector, int edge, int otherSector)
        {
            if (otherSector < 0)
            {
                // Solid wall: the middle texture spans the whole height.
                return new string[] { "-", "-", Wall(sectors, specs, sector, edge), sector.ToString() };
            }

            var mine = sectors[sector];
            var theirs = sectors[otherSector];

            // The baker draws the step above from the side whose ceiling is
            // higher and the step below from the side whose floor is lower, so
            // only those carry a texture at all.
            string upper = mine.Ceiling > theirs.Ceiling ? Upper(sectors, specs, sector, edge) : "-";
            string lower = mine.Floor < theirs.Floor ? Lower(sectors, specs, sector, edge) : "-";

            return new string[] { upper, lower, "-", sector.ToString() };
        }

        private static string Wall(List<SectorSpec> sectors, List<EdgeSpec> specs, int sector, int edge)
        {
            foreach (var e in specs)
                if (e.Sector == sector && e.Edge == edge && e.Wall != null) return e.Wall;
            return sectors[sector].WallTex;
        }

        private static string Upper(List<SectorSpec> sectors, List<EdgeSpec> specs, int sector, int edge)
        {
            foreach (var e in specs)
                if (e.Sector == sector && e.Edge == edge && e.Upper != null) return e.Upper;
            return sectors[sector].WallTex;
        }

        private static string Lower(List<SectorSpec> sectors, List<EdgeSpec> specs, int sector, int edge)
        {
            foreach (var e in specs)
                if (e.Sector == sector && e.Edge == edge && e.Lower != null) return e.Lower;
            return sectors[sector].WallTex;
        }

        private static LineSpec FindLine(List<LineSpec> specs, List<int> vx, List<int> vy, int a, int b)
        {
            foreach (var s in specs)
            {
                bool fwd = vx[a] == s.X1 && vy[a] == s.Y1 && vx[b] == s.X2 && vy[b] == s.Y2;
                bool rev = vx[a] == s.X2 && vy[a] == s.Y2 && vx[b] == s.X1 && vy[b] == s.Y1;
                if (fwd || rev) return s;
            }
            return null;
        }

        // ---------------------------------------------------------- lump writers

        private static byte[] ThingsLump(List<ThingSpec> things)
        {
            return WithWriter(w =>
            {
                foreach (var t in things)
                {
                    w.Write((short)t.X);
                    w.Write((short)t.Y);
                    w.Write((short)t.Angle);
                    w.Write((ushort)t.Type);
                    w.Write((ushort)t.Flags);
                }
            });
        }

        private static byte[] LinedefsLump(List<LineRec> lines, List<int> right, List<int> left,
                                           List<int> vx, List<int> vy)
        {
            return WithWriter(w =>
            {
                for (int i = 0; i < lines.Count; i++)
                {
                    var l = lines[i];
                    // Two-sided lines are portals; they need no explicit blocking
                    // flag to stop the player. One-sided ones are solid walls.
                    int flags = l.LeftSector >= 0 ? 0x0004 : 0x0041;   // TwoSided / Impassable|BlockSound

                    w.Write((ushort)l.Start);
                    w.Write((ushort)l.End);
                    w.Write((ushort)flags);
                    w.Write((ushort)l.Special);
                    w.Write((ushort)l.Tag);
                    w.Write((ushort)right[i]);
                    w.Write((ushort)(left[i] < 0 ? 0xFFFF : left[i]));
                }
            });
        }

        private static byte[] SidedefsLump(List<string[]> sides)
        {
            return WithWriter(w =>
            {
                foreach (var s in sides)
                {
                    w.Write((short)0);          // X offset
                    w.Write((short)0);          // Y offset
                    WriteName(w, s[0]);         // upper
                    WriteName(w, s[1]);         // lower
                    WriteName(w, s[2]);         // middle
                    w.Write((ushort)int.Parse(s[3], CultureInfo.InvariantCulture));
                }
            });
        }

        private static byte[] VertexesLump(List<int> vx, List<int> vy)
        {
            return WithWriter(w =>
            {
                for (int i = 0; i < vx.Count; i++)
                {
                    w.Write((short)vx[i]);
                    w.Write((short)vy[i]);
                }
            });
        }

        private static byte[] SegsLump(List<int[]> segs)
        {
            return WithWriter(w =>
            {
                foreach (var s in segs)
                {
                    w.Write((ushort)s[0]);      // start vertex
                    w.Write((ushort)s[1]);      // end vertex
                    w.Write((short)s[2]);       // angle, BAM
                    w.Write((ushort)s[3]);      // linedef
                    w.Write((ushort)s[4]);      // side
                    w.Write((short)0);          // offset
                }
            });
        }

        private static byte[] SsectorsLump(List<int> first, List<int> count)
        {
            return WithWriter(w =>
            {
                for (int i = 0; i < first.Count; i++)
                {
                    w.Write((ushort)count[i]);
                    w.Write((ushort)first[i]);
                }
            });
        }

        private static byte[] SectorsLump(List<SectorSpec> sectors)
        {
            return WithWriter(w =>
            {
                foreach (var s in sectors)
                {
                    w.Write((short)s.Floor);
                    w.Write((short)s.Ceiling);
                    WriteName(w, s.FloorTex);
                    WriteName(w, s.CeilTex);
                    w.Write((short)LightLevel);
                    w.Write((ushort)s.Special);
                    w.Write((ushort)s.Tag);
                }
            });
        }

        private static byte[] WithWriter(Action<BinaryWriter> body)
        {
            using (var ms = new MemoryStream())
            {
                using (var w = new BinaryWriter(ms, Encoding.ASCII, true)) body(w);
                return ms.ToArray();
            }
        }

        private static void WriteName(BinaryWriter w, string name)
        {
            var bytes = new byte[8];
            if (!string.IsNullOrEmpty(name))
            {
                string up = name.ToUpperInvariant();
                if (up.Length > 8) up = up.Substring(0, 8);
                for (int i = 0; i < up.Length; i++) bytes[i] = (byte)up[i];
            }
            w.Write(bytes);
        }

        /// <summary>
        /// Straight PWAD: magic, lump count, directory offset, the lumps, then the
        /// directory of offset/size/name triples.
        /// </summary>
        private static void WriteWad(string path, List<KeyValuePair<string, byte[]>> lumps)
        {
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (var w = new BinaryWriter(fs, Encoding.ASCII))
            {
                w.Write(new[] { (byte)'P', (byte)'W', (byte)'A', (byte)'D' });
                w.Write(lumps.Count);
                w.Write(0);                                     // patched once the offset is known

                var offsets = new int[lumps.Count];
                var sizes = new int[lumps.Count];

                for (int i = 0; i < lumps.Count; i++)
                {
                    offsets[i] = (int)fs.Position;
                    w.Write(lumps[i].Value);
                    sizes[i] = lumps[i].Value.Length;
                }

                int dirOffset = (int)fs.Position;
                for (int i = 0; i < lumps.Count; i++)
                {
                    w.Write(offsets[i]);
                    w.Write(sizes[i]);
                    WriteName(w, lumps[i].Key);
                }

                fs.Position = 8;
                w.Write(dirOffset);
            }
        }

        // ----------------------------------------------------------- bake helpers

        /// <summary>Writes the WAD and bakes it against freedoom1.wad's artwork.</summary>
        public static BakeResult Bake()
        {
            string wad = BuildWad();
            return MapBaker.Bake(wad, MapName, HudBuilder.DefaultWadPath);
        }

        [MenuItem("Doom/Bake Test Map (MAP01)", false, 30)]
        public static void BakeTestMapMenu()
        {
            var result = Bake();
            Debug.Log(result.Describe());
            EditorUtility.DisplayDialog("Doom", result.Describe(), "OK");
        }

        /// <summary>
        /// Bakes the test map and rebuilds the app with both levels in it, which
        /// is what the level menu offers. E1M1's own bake is left untouched: it
        /// keeps its own prefab and its own level data.
        /// </summary>
        [MenuItem("Doom/Bake Test Map + App", false, 31)]
        public static void BakeTestMapWindowMenu()
        {
            var result = Bake();
            string app = WindowPrefabBuilder.BuildApp();

            var sb = new StringBuilder();
            sb.Append(result.Describe());
            sb.AppendLine("  app       : " + app);

            Debug.Log(sb.ToString());
            EditorUtility.DisplayDialog("Doom", sb.ToString(), "OK");
        }
    }
}
