using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DoomEtmr.Editor.Wad
{
    // ---------------------------------------------------------------- records

    /// <summary>VERTEXES lump record: 4 bytes.</summary>
    public struct DoomVertex
    {
        public short X;
        public short Y;
    }

    [Flags]
    public enum LinedefFlags
    {
        None = 0,
        Impassable = 0x0001,
        BlockMonsters = 0x0002,
        TwoSided = 0x0004,
        UpperUnpegged = 0x0008,
        LowerUnpegged = 0x0010,
        Secret = 0x0020,
        BlockSound = 0x0040,
        NotOnMap = 0x0080,
        AlreadyOnMap = 0x0100
    }

    /// <summary>LINEDEFS lump record: 14 bytes.</summary>
    public struct DoomLinedef
    {
        public ushort StartVertex;
        public ushort EndVertex;
        public LinedefFlags Flags;
        public ushort Special;
        public ushort Tag;
        /// <summary>Sidedef index, 0xFFFF when absent.</summary>
        public ushort RightSidedef;
        public ushort LeftSidedef;

        public const ushort NoSidedef = 0xFFFF;

        public bool HasLeft { get { return LeftSidedef != NoSidedef; } }
        public bool HasRight { get { return RightSidedef != NoSidedef; } }
        /// <summary>True when the line separates two sectors (a portal, not a solid wall).</summary>
        public bool IsTwoSided { get { return HasLeft && HasRight; } }
        public bool BlocksMovement
        {
            get { return (Flags & LinedefFlags.Impassable) != 0 || !IsTwoSided; }
        }
    }

    /// <summary>SIDEDEFS lump record: 30 bytes.</summary>
    public struct DoomSidedef
    {
        public short OffsetX;
        public short OffsetY;
        public string UpperTexture;
        public string LowerTexture;
        public string MiddleTexture;
        public ushort Sector;
    }

    /// <summary>SECTORS lump record: 26 bytes.</summary>
    public struct DoomSector
    {
        public short FloorHeight;
        public short CeilingHeight;
        public string FloorTexture;
        public string CeilingTexture;
        public short LightLevel;
        public ushort Special;
        public ushort Tag;

        public bool IsSky { get { return CeilingTexture == "F_SKY1"; } }
        public int Height { get { return CeilingHeight - FloorHeight; } }
    }

    [Flags]
    public enum ThingFlags
    {
        None = 0,
        Skill12 = 0x0001,
        Skill3 = 0x0002,
        Skill45 = 0x0004,
        Ambush = 0x0008,
        MultiplayerOnly = 0x0010
    }

    /// <summary>THINGS lump record: 10 bytes.</summary>
    public struct DoomThing
    {
        public short X;
        public short Y;
        /// <summary>Facing angle in degrees, 0 = east, counter-clockwise.</summary>
        public short Angle;
        public ushort Type;
        public ThingFlags Flags;

        public bool IsSinglePlayer { get { return (Flags & ThingFlags.MultiplayerOnly) == 0; } }

        /// <summary>
        /// Whether the thing exists on a given skill (1..5). Doom's default is
        /// "Hurt me plenty", skill 3, so that is what the port plays: things
        /// flagged easy-only or hard-only are not part of the map the player
        /// sees. Without this the baker took every single-player thing and the
        /// level carried extra shotguns, armour, ammo and monsters.
        /// </summary>
        public bool IsOnSkill(int skill)
        {
            if (!IsSinglePlayer) return false;
            if (skill <= 2) return (Flags & ThingFlags.Skill12) != 0;
            if (skill == 3) return (Flags & ThingFlags.Skill3) != 0;
            return (Flags & ThingFlags.Skill45) != 0;
        }

        // Well-known thing types used by the baker.
        public const ushort Player1Start = 1;
        public const ushort Player2Start = 2;
        public const ushort Player3Start = 3;
        public const ushort Player4Start = 4;
        public const ushort DeathmatchStart = 11;
        public const ushort TeleportDestination = 14;
    }

    /// <summary>SEGS lump record: 12 bytes. A seg is a piece of a linedef bounding a subsector.</summary>
    public struct DoomSeg
    {
        public ushort StartVertex;
        public ushort EndVertex;
        public short Angle;
        public ushort Linedef;
        /// <summary>0 = seg runs along the linedef's right side, 1 = left side.</summary>
        public ushort Side;
        public short Offset;
    }

    /// <summary>
    /// SSECTORS lump record: 4 bytes. Subsectors are convex by construction,
    /// which is what makes them usable for floor/ceiling triangulation.
    /// </summary>
    public struct DoomSubSector
    {
        public ushort SegCount;
        public ushort FirstSeg;
    }

    /// <summary>NODES lump record: 28 bytes. BSP tree node.</summary>
    public struct DoomNode
    {
        public short PartitionX;
        public short PartitionY;
        public short PartitionDX;
        public short PartitionDY;
        public short RightBoxTop, RightBoxBottom, RightBoxLeft, RightBoxRight;
        public short LeftBoxTop, LeftBoxBottom, LeftBoxLeft, LeftBoxRight;
        /// <summary>High bit set means the child is a subsector index.</summary>
        public ushort RightChild;
        public ushort LeftChild;

        public const ushort SubSectorBit = 0x8000;

        public static bool IsSubSector(ushort child) { return (child & SubSectorBit) != 0; }
        public static int ChildIndex(ushort child) { return child & 0x7FFF; }
    }

    // ------------------------------------------------------------------- map

    /// <summary>
    /// One fully parsed Doom map. Record sizes are validated on load, so a
    /// malformed lump fails loudly here instead of producing silent garbage.
    /// </summary>
    public sealed class DoomMap
    {
        public string Name { get; private set; }
        public string SourceWad { get; private set; }

        public DoomVertex[] Vertices { get; private set; }
        public DoomLinedef[] Linedefs { get; private set; }
        public DoomSidedef[] Sidedefs { get; private set; }
        public DoomSector[] Sectors { get; private set; }
        public DoomThing[] Things { get; private set; }
        public DoomSeg[] Segs { get; private set; }
        public DoomSubSector[] SubSectors { get; private set; }
        public DoomNode[] Nodes { get; private set; }

        // Record sizes in bytes, per the Doom WAD specification.
        private const int VertexSize = 4;
        private const int LinedefSize = 14;
        private const int SidedefSize = 30;
        private const int SectorSize = 26;
        private const int ThingSize = 10;
        private const int SegSize = 12;
        private const int SubSectorSize = 4;
        private const int NodeSize = 28;

        public static DoomMap Load(WadFile wad, string mapName)
        {
            if (wad == null) throw new ArgumentNullException("wad");

            var map = new DoomMap { Name = mapName.ToUpperInvariant(), SourceWad = wad.FilePath };

            if (wad.FindLumpFrom(map.Name, 0) < 0)
                throw new KeyNotFoundException("Map '" + map.Name + "' not found in " + wad.FilePath);

            map.Vertices = ParseArray(wad, map.Name, "VERTEXES", VertexSize, ReadVertex);
            map.Linedefs = ParseArray(wad, map.Name, "LINEDEFS", LinedefSize, ReadLinedef);
            map.Sidedefs = ParseArray(wad, map.Name, "SIDEDEFS", SidedefSize, ReadSidedef);
            map.Sectors = ParseArray(wad, map.Name, "SECTORS", SectorSize, ReadSector);
            map.Things = ParseArray(wad, map.Name, "THINGS", ThingSize, ReadThing);

            // BSP lumps: present in every shipped map, but tolerate absence
            // so that node-less maps still parse for geometry inspection.
            map.Segs = ParseArray(wad, map.Name, "SEGS", SegSize, ReadSeg, true);
            map.SubSectors = ParseArray(wad, map.Name, "SSECTORS", SubSectorSize, ReadSubSector, true);
            map.Nodes = ParseArray(wad, map.Name, "NODES", NodeSize, ReadNode, true);

            map.Validate();
            return map;
        }

        private static T[] ParseArray<T>(
            WadFile wad, string mapName, string lumpName, int recordSize,
            Func<BinaryReader, T> read, bool optional = false)
        {
            int idx = wad.FindMapLump(mapName, lumpName);
            if (idx < 0)
            {
                if (optional) return new T[0];
                throw new KeyNotFoundException(
                    "Map '" + mapName + "' is missing required lump " + lumpName);
            }

            var lump = wad.GetLump(idx);
            if (lump.Size % recordSize != 0)
                throw new InvalidDataException(string.Format(
                    "{0}/{1}: size {2} is not a multiple of record size {3}",
                    mapName, lumpName, lump.Size, recordSize));

            int count = lump.Size / recordSize;
            var result = new T[count];
            using (var r = wad.OpenLump(idx))
            {
                for (int i = 0; i < count; i++)
                    result[i] = read(r);
            }
            return result;
        }

        // -------------------------------------------------------- record readers

        private static DoomVertex ReadVertex(BinaryReader r)
        {
            return new DoomVertex { X = r.ReadInt16(), Y = r.ReadInt16() };
        }

        private static DoomLinedef ReadLinedef(BinaryReader r)
        {
            return new DoomLinedef
            {
                StartVertex = r.ReadUInt16(),
                EndVertex = r.ReadUInt16(),
                Flags = (LinedefFlags)r.ReadUInt16(),
                Special = r.ReadUInt16(),
                Tag = r.ReadUInt16(),
                RightSidedef = r.ReadUInt16(),
                LeftSidedef = r.ReadUInt16()
            };
        }

        private static DoomSidedef ReadSidedef(BinaryReader r)
        {
            return new DoomSidedef
            {
                OffsetX = r.ReadInt16(),
                OffsetY = r.ReadInt16(),
                UpperTexture = ReadName8(r),
                LowerTexture = ReadName8(r),
                MiddleTexture = ReadName8(r),
                Sector = r.ReadUInt16()
            };
        }

        private static DoomSector ReadSector(BinaryReader r)
        {
            return new DoomSector
            {
                FloorHeight = r.ReadInt16(),
                CeilingHeight = r.ReadInt16(),
                FloorTexture = ReadName8(r),
                CeilingTexture = ReadName8(r),
                LightLevel = r.ReadInt16(),
                Special = r.ReadUInt16(),
                Tag = r.ReadUInt16()
            };
        }

        private static DoomThing ReadThing(BinaryReader r)
        {
            return new DoomThing
            {
                X = r.ReadInt16(),
                Y = r.ReadInt16(),
                Angle = r.ReadInt16(),
                Type = r.ReadUInt16(),
                Flags = (ThingFlags)r.ReadUInt16()
            };
        }

        private static DoomSeg ReadSeg(BinaryReader r)
        {
            return new DoomSeg
            {
                StartVertex = r.ReadUInt16(),
                EndVertex = r.ReadUInt16(),
                Angle = r.ReadInt16(),
                Linedef = r.ReadUInt16(),
                Side = r.ReadUInt16(),
                Offset = r.ReadInt16()
            };
        }

        private static DoomSubSector ReadSubSector(BinaryReader r)
        {
            return new DoomSubSector { SegCount = r.ReadUInt16(), FirstSeg = r.ReadUInt16() };
        }

        private static DoomNode ReadNode(BinaryReader r)
        {
            return new DoomNode
            {
                PartitionX = r.ReadInt16(),
                PartitionY = r.ReadInt16(),
                PartitionDX = r.ReadInt16(),
                PartitionDY = r.ReadInt16(),
                RightBoxTop = r.ReadInt16(),
                RightBoxBottom = r.ReadInt16(),
                RightBoxLeft = r.ReadInt16(),
                RightBoxRight = r.ReadInt16(),
                LeftBoxTop = r.ReadInt16(),
                LeftBoxBottom = r.ReadInt16(),
                LeftBoxLeft = r.ReadInt16(),
                LeftBoxRight = r.ReadInt16(),
                RightChild = r.ReadUInt16(),
                LeftChild = r.ReadUInt16()
            };
        }

        /// <summary>Reads a space-padded 8-byte texture name. "-" means "no texture".</summary>
        private static string ReadName8(BinaryReader r)
        {
            var raw = r.ReadBytes(8);
            int len = 0;
            while (len < 8 && raw[len] != 0) len++;
            return Encoding.ASCII.GetString(raw, 0, len).Trim().ToUpperInvariant();
        }

        // ------------------------------------------------------------ validation

        /// <summary>
        /// Cross-checks every index so that a bad WAD fails at bake time rather
        /// than producing broken geometry at runtime.
        /// </summary>
        private void Validate()
        {
            for (int i = 0; i < Linedefs.Length; i++)
            {
                var ld = Linedefs[i];
                if (ld.StartVertex >= Vertices.Length || ld.EndVertex >= Vertices.Length)
                    throw new InvalidDataException(string.Format(
                        "{0}: linedef {1} references vertex out of range ({2}, {3} of {4})",
                        Name, i, ld.StartVertex, ld.EndVertex, Vertices.Length));

                if (ld.HasRight && ld.RightSidedef >= Sidedefs.Length)
                    throw new InvalidDataException(string.Format(
                        "{0}: linedef {1} right sidedef {2} out of range ({3})",
                        Name, i, ld.RightSidedef, Sidedefs.Length));

                if (ld.HasLeft && ld.LeftSidedef >= Sidedefs.Length)
                    throw new InvalidDataException(string.Format(
                        "{0}: linedef {1} left sidedef {2} out of range ({3})",
                        Name, i, ld.LeftSidedef, Sidedefs.Length));
            }

            for (int i = 0; i < Sidedefs.Length; i++)
            {
                if (Sidedefs[i].Sector >= Sectors.Length)
                    throw new InvalidDataException(string.Format(
                        "{0}: sidedef {1} sector {2} out of range ({3})",
                        Name, i, Sidedefs[i].Sector, Sectors.Length));
            }

            for (int i = 0; i < Segs.Length; i++)
            {
                var sg = Segs[i];
                if (sg.StartVertex >= Vertices.Length || sg.EndVertex >= Vertices.Length)
                    throw new InvalidDataException(string.Format(
                        "{0}: seg {1} references vertex out of range", Name, i));
                if (sg.Linedef >= Linedefs.Length)
                    throw new InvalidDataException(string.Format(
                        "{0}: seg {1} linedef {2} out of range ({3})",
                        Name, i, sg.Linedef, Linedefs.Length));
            }

            for (int i = 0; i < SubSectors.Length; i++)
            {
                var ss = SubSectors[i];
                if (ss.FirstSeg + ss.SegCount > Segs.Length)
                    throw new InvalidDataException(string.Format(
                        "{0}: subsector {1} seg range {2}+{3} exceeds {4}",
                        Name, i, ss.FirstSeg, ss.SegCount, Segs.Length));
            }
        }

        // --------------------------------------------------------------- queries

        /// <summary>Sector index that a subsector belongs to, derived via its first seg.</summary>
        public int GetSubSectorSector(int subSectorIndex)
        {
            var ss = SubSectors[subSectorIndex];
            if (ss.SegCount == 0) return -1;

            var seg = Segs[ss.FirstSeg];
            var ld = Linedefs[seg.Linedef];
            ushort sd = seg.Side == 0 ? ld.RightSidedef : ld.LeftSidedef;
            if (sd == DoomLinedef.NoSidedef) return -1;
            return Sidedefs[sd].Sector;
        }

        public bool TryGetPlayerStart(out DoomThing start)
        {
            for (int i = 0; i < Things.Length; i++)
            {
                if (Things[i].Type == DoomThing.Player1Start)
                {
                    start = Things[i];
                    return true;
                }
            }
            start = default(DoomThing);
            return false;
        }

        /// <summary>Every distinct wall texture name referenced by the sidedefs.</summary>
        public HashSet<string> CollectWallTextures()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Sidedefs.Length; i++)
            {
                AddTex(set, Sidedefs[i].UpperTexture);
                AddTex(set, Sidedefs[i].LowerTexture);
                AddTex(set, Sidedefs[i].MiddleTexture);
            }
            return set;
        }

        /// <summary>Every distinct flat name referenced by the sectors.</summary>
        public HashSet<string> CollectFlats()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Sectors.Length; i++)
            {
                AddTex(set, Sectors[i].FloorTexture);
                AddTex(set, Sectors[i].CeilingTexture);
            }
            return set;
        }

        private static void AddTex(HashSet<string> set, string name)
        {
            if (!string.IsNullOrEmpty(name) && name != "-")
                set.Add(name);
        }

        public void GetBounds(out int minX, out int minY, out int maxX, out int maxY)
        {
            minX = int.MaxValue; minY = int.MaxValue;
            maxX = int.MinValue; maxY = int.MinValue;
            for (int i = 0; i < Vertices.Length; i++)
            {
                var v = Vertices[i];
                if (v.X < minX) minX = v.X;
                if (v.Y < minY) minY = v.Y;
                if (v.X > maxX) maxX = v.X;
                if (v.Y > maxY) maxY = v.Y;
            }
            if (Vertices.Length == 0) { minX = minY = maxX = maxY = 0; }
        }

        public string Describe()
        {
            int minX, minY, maxX, maxY;
            GetBounds(out minX, out minY, out maxX, out maxY);

            int twoSided = 0, blocking = 0, specials = 0;
            for (int i = 0; i < Linedefs.Length; i++)
            {
                if (Linedefs[i].IsTwoSided) twoSided++;
                if (Linedefs[i].BlocksMovement) blocking++;
                if (Linedefs[i].Special != 0) specials++;
            }

            int skySectors = 0;
            for (int i = 0; i < Sectors.Length; i++)
                if (Sectors[i].IsSky) skySectors++;

            int spThings = 0;
            for (int i = 0; i < Things.Length; i++)
                if (Things[i].IsSinglePlayer) spThings++;

            var sb = new StringBuilder();
            sb.AppendLine("MAP " + Name);
            sb.AppendLine("  vertices   : " + Vertices.Length);
            sb.AppendLine("  linedefs   : " + Linedefs.Length +
                          "  (two-sided " + twoSided + ", blocking " + blocking +
                          ", special " + specials + ")");
            sb.AppendLine("  sidedefs   : " + Sidedefs.Length);
            sb.AppendLine("  sectors    : " + Sectors.Length + "  (sky " + skySectors + ")");
            sb.AppendLine("  things     : " + Things.Length + "  (single-player " + spThings + ")");
            sb.AppendLine("  segs       : " + Segs.Length);
            sb.AppendLine("  subsectors : " + SubSectors.Length);
            sb.AppendLine("  nodes      : " + Nodes.Length);
            sb.AppendLine("  bounds     : x " + minX + ".." + maxX + "  y " + minY + ".." + maxY +
                          "  (" + (maxX - minX) + " x " + (maxY - minY) + " map units)");
            sb.AppendLine("  wall texs  : " + CollectWallTextures().Count);
            sb.AppendLine("  flats      : " + CollectFlats().Count);

            DoomThing ps;
            sb.AppendLine("  player 1   : " + (TryGetPlayerStart(out ps)
                ? ("(" + ps.X + ", " + ps.Y + ") angle " + ps.Angle)
                : "MISSING"));
            return sb.ToString();
        }
    }
}