using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>Single entry of the WAD directory.</summary>
    public sealed class WadLump
    {
        public string Name;
        public int Offset;
        public int Size;
        public int Index;

        public override string ToString()
        {
            return string.Format("{0} (#{1}, {2} bytes @ {3})", Name, Index, Size, Offset);
        }
    }

    /// <summary>
    /// Reader for Doom WAD archives (IWAD and PWAD).
    /// The whole file is kept in memory: a Freedoom IWAD is ~28 MB which is fine
    /// for an editor-time baking tool.
    /// </summary>
    public sealed class WadFile
    {
        public string FilePath { get; private set; }
        public string Identification { get; private set; }
        public bool IsIwad { get { return Identification == "IWAD"; } }

        private readonly byte[] _data;
        private readonly List<WadLump> _lumps = new List<WadLump>();

        /// <summary>Last lump with a given name wins, which matches vanilla lookup order.</summary>
        private readonly Dictionary<string, int> _byName =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public IList<WadLump> Lumps { get { return _lumps; } }
        public int LumpCount { get { return _lumps.Count; } }

        public WadFile(string path)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException("WAD not found", path);

            FilePath = path;
            _data = File.ReadAllBytes(path);

            if (_data.Length < 12)
                throw new InvalidDataException("File too small to be a WAD: " + path);

            Identification = Encoding.ASCII.GetString(_data, 0, 4);
            if (Identification != "IWAD" && Identification != "PWAD")
                throw new InvalidDataException(
                    "Not a WAD file (magic '" + Identification + "'): " + path);

            int numLumps = ReadInt32(4);                  // header: numlumps
            int dirOffset = ReadInt32(8);                 // header: infotableofs

            if (numLumps < 0 || numLumps > 100000)
                throw new InvalidDataException("Absurd lump count " + numLumps + " in " + path);
            if (dirOffset < 0 || dirOffset + numLumps * 16 > _data.Length)
                throw new InvalidDataException("WAD directory out of bounds in " + path);

            for (int i = 0; i < numLumps; i++)
            {
                int p = dirOffset + i * 16;
                var lump = new WadLump
                {
                    Offset = ReadInt32(p),
                    Size = ReadInt32(p + 4),
                    Name = ReadName(p + 8),
                    Index = i
                };

                if (lump.Offset < 0 || lump.Size < 0 || lump.Offset + lump.Size > _data.Length)
                {
                    // Zero-size markers legitimately point anywhere; only reject real overruns.
                    if (lump.Size != 0)
                        throw new InvalidDataException(
                            "Lump '" + lump.Name + "' (#" + i + ") out of bounds in " + path);
                    lump.Offset = 0;
                }

                _lumps.Add(lump);
                _byName[lump.Name] = i;
            }
        }

        // ---------------------------------------------------------------- lookup

        /// <summary>Index of the last lump with this name, or -1.</summary>
        public int FindLump(string name)
        {
            int idx;
            return _byName.TryGetValue(name, out idx) ? idx : -1;
        }

        /// <summary>First lump with this name at or after <paramref name="startIndex"/>, or -1.</summary>
        public int FindLumpFrom(string name, int startIndex)
        {
            for (int i = Math.Max(0, startIndex); i < _lumps.Count; i++)
                if (string.Equals(_lumps[i].Name, name, StringComparison.OrdinalIgnoreCase))
                    return i;
            return -1;
        }

        public bool HasLump(string name)
        {
            return _byName.ContainsKey(name);
        }

        public WadLump GetLump(int index)
        {
            if (index < 0 || index >= _lumps.Count)
                throw new ArgumentOutOfRangeException("index");
            return _lumps[index];
        }

        public byte[] ReadLump(int index)
        {
            var lump = GetLump(index);
            var buf = new byte[lump.Size];
            if (lump.Size > 0)
                Buffer.BlockCopy(_data, lump.Offset, buf, 0, lump.Size);
            return buf;
        }

        public byte[] ReadLump(string name)
        {
            int idx = FindLump(name);
            if (idx < 0)
                throw new KeyNotFoundException("Lump not found: " + name);
            return ReadLump(idx);
        }

        public bool TryReadLump(string name, out byte[] bytes)
        {
            int idx = FindLump(name);
            if (idx < 0) { bytes = null; return false; }
            bytes = ReadLump(idx);
            return true;
        }

        /// <summary>
        /// Reads a lump without copying. Use for large sequential parses.
        /// The returned reader is positioned at the start of the lump.
        /// </summary>
        public BinaryReader OpenLump(int index)
        {
            var lump = GetLump(index);
            var ms = new MemoryStream(_data, lump.Offset, lump.Size, false);
            return new BinaryReader(ms);
        }

        // ------------------------------------------------------------ namespaces

        /// <summary>
        /// Collects lump names between a START/END marker pair, e.g. P_START/P_END.
        /// Handles the PP_/FF_/SS_ variants that many WADs use.
        /// </summary>
        public List<WadLump> GetNamespace(string startMarker, string endMarker)
        {
            var result = new List<WadLump>();

            int start = FindLumpFrom(startMarker, 0);
            if (start < 0) start = FindLumpFrom("P" + startMarker, 0);
            if (start < 0) return result;

            for (int i = start + 1; i < _lumps.Count; i++)
            {
                string n = _lumps[i].Name;
                if (string.Equals(n, endMarker, StringComparison.OrdinalIgnoreCase))
                    break;
                // Nested sub-markers (P1_START etc.) are skipped, not terminated on.
                if (n.EndsWith("_START", StringComparison.OrdinalIgnoreCase) ||
                    n.EndsWith("_END", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (_lumps[i].Size == 0)
                    continue;
                result.Add(_lumps[i]);
            }
            return result;
        }

        public List<WadLump> GetPatches() { return GetNamespace("P_START", "P_END"); }
        public List<WadLump> GetFlats() { return GetNamespace("F_START", "F_END"); }
        public List<WadLump> GetSprites() { return GetNamespace("S_START", "S_END"); }

        // ----------------------------------------------------------------- maps

        /// <summary>
        /// Names of every map in the WAD, in directory order.
        /// Recognises both ExMy (Doom 1 / Freedoom Phase 1) and MAPxx (Doom 2 / Phase 2).
        /// </summary>
        public List<string> GetMapNames()
        {
            var maps = new List<string>();
            for (int i = 0; i < _lumps.Count; i++)
            {
                string n = _lumps[i].Name;
                if (!IsMapMarker(n)) continue;
                // A real map marker is followed by its data lumps.
                if (i + 1 < _lumps.Count && IsMapDataLump(_lumps[i + 1].Name))
                    maps.Add(n);
            }
            return maps;
        }

        public static bool IsMapMarker(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;

            // ExMy
            if (name.Length == 4 &&
                (name[0] == 'E' || name[0] == 'e') &&
                char.IsDigit(name[1]) &&
                (name[2] == 'M' || name[2] == 'm') &&
                char.IsDigit(name[3]))
                return true;

            // MAPxx
            if (name.Length == 5 &&
                name.StartsWith("MAP", StringComparison.OrdinalIgnoreCase) &&
                char.IsDigit(name[3]) && char.IsDigit(name[4]))
                return true;

            return false;
        }

        private static readonly string[] MapDataLumps =
        {
            "THINGS", "LINEDEFS", "SIDEDEFS", "VERTEXES",
            "SEGS", "SSECTORS", "NODES", "SECTORS", "REJECT", "BLOCKMAP", "BEHAVIOR"
        };

        public static bool IsMapDataLump(string name)
        {
            for (int i = 0; i < MapDataLumps.Length; i++)
                if (string.Equals(name, MapDataLumps[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        /// <summary>
        /// Finds a data lump belonging to a specific map, e.g. ("E1M1", "LINEDEFS").
        /// Searches forward from the map marker and stops at the next map marker.
        /// </summary>
        public int FindMapLump(string mapName, string dataLumpName)
        {
            int marker = FindLumpFrom(mapName, 0);
            if (marker < 0) return -1;

            for (int i = marker + 1; i < _lumps.Count; i++)
            {
                string n = _lumps[i].Name;
                if (IsMapMarker(n)) break;
                if (string.Equals(n, dataLumpName, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }

        // -------------------------------------------------------------- helpers

        private int ReadInt32(int offset)
        {
            return _data[offset]
                 | (_data[offset + 1] << 8)
                 | (_data[offset + 2] << 16)
                 | (_data[offset + 3] << 24);
        }

        private string ReadName(int offset)
        {
            int len = 0;
            while (len < 8 && _data[offset + len] != 0) len++;
            return Encoding.ASCII.GetString(_data, offset, len).ToUpperInvariant();
        }

        public string DescribeContents()
        {
            var sb = new StringBuilder();
            sb.AppendLine("WAD: " + FilePath);
            sb.AppendLine("  type      : " + Identification);
            sb.AppendLine("  size      : " + (_data.Length / 1024 / 1024) + " MB");
            sb.AppendLine("  lumps     : " + _lumps.Count);

            var maps = GetMapNames();
            sb.AppendLine("  maps      : " + maps.Count +
                          (maps.Count > 0 ? "  (" + string.Join(", ", maps.ToArray()) + ")" : ""));
            sb.AppendLine("  patches   : " + GetPatches().Count);
            sb.AppendLine("  flats     : " + GetFlats().Count);
            sb.AppendLine("  sprites   : " + GetSprites().Count);
            sb.AppendLine("  PLAYPAL   : " + (HasLump("PLAYPAL") ? "yes" : "NO"));
            sb.AppendLine("  COLORMAP  : " + (HasLump("COLORMAP") ? "yes" : "NO"));
            sb.AppendLine("  TEXTURE1  : " + (HasLump("TEXTURE1") ? "yes" : "NO"));
            sb.AppendLine("  TEXTURE2  : " + (HasLump("TEXTURE2") ? "yes" : "NO"));
            sb.AppendLine("  PNAMES    : " + (HasLump("PNAMES") ? "yes" : "NO"));
            return sb.ToString();
        }
    }
}
