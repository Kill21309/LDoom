using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>
    /// PLAYPAL: 14 palettes of 256 RGB triples. Palette 0 is the normal one,
    /// 1..8 are damage tints, 9..12 item pickup, 13 radiation suit.
    /// </summary>
    public sealed class DoomPalette
    {
        public const int PaletteCount = 14;
        public const int ColorsPerPalette = 256;

        private readonly Color32[][] _palettes;

        public DoomPalette(byte[] playpal)
        {
            if (playpal == null) throw new ArgumentNullException("playpal");

            if (playpal.Length < ColorsPerPalette * 3)
                throw new InvalidDataException("PLAYPAL too small: " + playpal.Length);

            int available = playpal.Length / (ColorsPerPalette * 3);
            if (available > PaletteCount) available = PaletteCount;

            _palettes = new Color32[available][];
            for (int p = 0; p < available; p++)
            {
                var pal = new Color32[ColorsPerPalette];
                int baseOff = p * ColorsPerPalette * 3;
                for (int i = 0; i < ColorsPerPalette; i++)
                {
                    int o = baseOff + i * 3;
                    pal[i] = new Color32(playpal[o], playpal[o + 1], playpal[o + 2], 255);
                }
                _palettes[p] = pal;
            }
        }

        public int Count { get { return _palettes.Length; } }

        public Color32[] Get(int index)
        {
            if (index < 0 || index >= _palettes.Length) index = 0;
            return _palettes[index];
        }

        public Color32[] Main { get { return _palettes[0]; } }
    }

    /// <summary>
    /// A decoded Doom "picture": patches, sprites and menu graphics all use this
    /// column-major, run-length encoded format. Untouched pixels stay transparent.
    /// </summary>
    public sealed class DoomPicture
    {
        public string Name;
        public int Width;
        public int Height;
        /// <summary>Sprite origin offsets, used when placing sprites relative to a thing.</summary>
        public int LeftOffset;
        public int TopOffset;
        /// <summary>Palette indices, -1 = transparent. Row-major, top-down.</summary>
        public int[] Indices;

        public bool HasTransparency;

        /// <summary>
        /// Parses the picture format. The layout is: 4 int16 header fields,
        /// width int32 column offsets, then per-column posts of
        /// (topdelta, length, pad, pixels..., pad) ended by topdelta 0xFF.
        /// </summary>
        public static DoomPicture Parse(byte[] data, string name)
        {
            if (data == null || data.Length < 8)
                throw new InvalidDataException("Picture '" + name + "' too small");

            var pic = new DoomPicture { Name = name };

            pic.Width = ReadI16(data, 0);
            pic.Height = ReadI16(data, 2);
            pic.LeftOffset = ReadI16(data, 4);
            pic.TopOffset = ReadI16(data, 6);

            if (pic.Width <= 0 || pic.Height <= 0 || pic.Width > 4096 || pic.Height > 4096)
                throw new InvalidDataException(string.Format(
                    "Picture '{0}' has absurd size {1}x{2}", name, pic.Width, pic.Height));

            int colTableEnd = 8 + pic.Width * 4;
            if (colTableEnd > data.Length)
                throw new InvalidDataException("Picture '" + name + "' column table truncated");

            pic.Indices = new int[pic.Width * pic.Height];
            for (int i = 0; i < pic.Indices.Length; i++) pic.Indices[i] = -1;

            for (int x = 0; x < pic.Width; x++)
            {
                int colOff = ReadI32(data, 8 + x * 4);
                if (colOff < 0 || colOff >= data.Length) continue;

                int p = colOff;
                // Guard against malformed columns running off the lump.
                while (p + 1 < data.Length)
                {
                    int topDelta = data[p];
                    if (topDelta == 0xFF) break;

                    int len = data[p + 1];
                    p += 3;                       // skip topdelta, length, pad byte

                    for (int i = 0; i < len; i++)
                    {
                        if (p + i >= data.Length) break;
                        int y = topDelta + i;
                        if (y < 0 || y >= pic.Height) continue;
                        pic.Indices[y * pic.Width + x] = data[p + i];
                    }

                    p += len + 1;                 // skip pixels and trailing pad
                }
            }

            for (int i = 0; i < pic.Indices.Length; i++)
            {
                if (pic.Indices[i] < 0) { pic.HasTransparency = true; break; }
            }
            return pic;
        }

        private static short ReadI16(byte[] d, int o)
        {
            return (short)(d[o] | (d[o + 1] << 8));
        }

        private static int ReadI32(byte[] d, int o)
        {
            return d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24);
        }
    }

    /// <summary>One patch placement inside a composite wall texture.</summary>
    public struct TexturePatch
    {
        public short OriginX;
        public short OriginY;
        public ushort PatchIndex;   // index into PNAMES
    }

    /// <summary>A TEXTURE1/TEXTURE2 entry: a wall texture built from patches.</summary>
    public sealed class TextureDef
    {
        public string Name;
        public int Width;
        public int Height;
        public TexturePatch[] Patches;
    }

    /// <summary>
    /// Turns WAD graphics lumps into Unity textures: palette, wall textures
    /// (composited from patches), flats and sprites. Results are cached, since
    /// a single map references the same texture dozens of times.
    /// </summary>
    public sealed class DoomGraphics
    {
        private readonly WadFile _wad;

        public DoomPalette Palette { get; private set; }
        public string[] PatchNames { get; private set; }

        private readonly Dictionary<string, TextureDef> _textureDefs =
            new Dictionary<string, TextureDef>(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, DoomPicture> _patchCache =
            new Dictionary<string, DoomPicture>(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, Texture2D> _texCache =
            new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);

        private readonly HashSet<string> _flatNames =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private readonly HashSet<string> _spriteNames =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Marker name for the sky; never rendered as a real surface.</summary>
        public const string SkyFlat = "F_SKY1";

        public DoomGraphics(WadFile wad)
        {
            if (wad == null) throw new ArgumentNullException("wad");
            _wad = wad;

            Palette = new DoomPalette(wad.ReadLump("PLAYPAL"));
            LoadPatchNames();
            LoadTextureDefs("TEXTURE1");
            LoadTextureDefs("TEXTURE2");

            foreach (var l in wad.GetFlats()) _flatNames.Add(l.Name);
            foreach (var l in wad.GetSprites()) _spriteNames.Add(l.Name);
        }

        public int TextureDefCount { get { return _textureDefs.Count; } }
        public int FlatCount { get { return _flatNames.Count; } }
        public int SpriteCount { get { return _spriteNames.Count; } }

        // ------------------------------------------------------------- loading

        private void LoadPatchNames()
        {
            var data = _wad.ReadLump("PNAMES");
            if (data.Length < 4) throw new InvalidDataException("PNAMES too small");

            int count = data[0] | (data[1] << 8) | (data[2] << 16) | (data[3] << 24);
            if (count < 0 || 4 + count * 8 > data.Length)
                throw new InvalidDataException("PNAMES declares " + count + " patches but is only " + data.Length + " bytes");

            PatchNames = new string[count];
            for (int i = 0; i < count; i++)
            {
                int o = 4 + i * 8;
                int len = 0;
                while (len < 8 && data[o + len] != 0) len++;
                PatchNames[i] = Encoding.ASCII.GetString(data, o, len).Trim().ToUpperInvariant();
            }
        }

        private void LoadTextureDefs(string lumpName)
        {
            byte[] data;
            if (!_wad.TryReadLump(lumpName, out data)) return;
            if (data.Length < 4) return;

            int numTextures = ReadI32(data, 0);
            if (numTextures < 0 || 4 + numTextures * 4 > data.Length)
                throw new InvalidDataException(lumpName + " declares " + numTextures + " textures, lump is " + data.Length + " bytes");

            for (int i = 0; i < numTextures; i++)
            {
                int off = ReadI32(data, 4 + i * 4);
                if (off < 0 || off + 22 > data.Length) continue;

                int len = 0;
                while (len < 8 && data[off + len] != 0) len++;
                string name = Encoding.ASCII.GetString(data, off, len).Trim().ToUpperInvariant();

                var def = new TextureDef
                {
                    Name = name,
                    // bytes 8..11 are the obsolete "masked" flag
                    Width = ReadI16(data, off + 12),
                    Height = ReadI16(data, off + 14),
                    // bytes 16..19 are the obsolete column directory
                };

                int patchCount = ReadI16(data, off + 20);
                if (patchCount < 0) patchCount = 0;

                var patches = new List<TexturePatch>(patchCount);
                for (int p = 0; p < patchCount; p++)
                {
                    int po = off + 22 + p * 10;
                    if (po + 10 > data.Length) break;
                    patches.Add(new TexturePatch
                    {
                        OriginX = ReadI16(data, po),
                        OriginY = ReadI16(data, po + 2),
                        PatchIndex = (ushort)ReadI16(data, po + 4)
                        // bytes 6..9 are the obsolete stepdir/colormap
                    });
                }
                def.Patches = patches.ToArray();

                // Later lumps override earlier ones, matching vanilla behaviour.
                _textureDefs[name] = def;
            }
        }

        // -------------------------------------------------------------- queries

        public bool HasTexture(string name)
        {
            return !string.IsNullOrEmpty(name) && _textureDefs.ContainsKey(name);
        }

        public bool HasFlat(string name)
        {
            return !string.IsNullOrEmpty(name) && _flatNames.Contains(name);
        }

        public bool HasSprite(string name)
        {
            return !string.IsNullOrEmpty(name) && _spriteNames.Contains(name);
        }

        public TextureDef GetTextureDef(string name)
        {
            TextureDef def;
            return _textureDefs.TryGetValue(name, out def) ? def : null;
        }

        public IEnumerable<string> AllTextureNames { get { return _textureDefs.Keys; } }
        public IEnumerable<string> AllFlatNames { get { return _flatNames; } }

        // -------------------------------------------------------------- patches

        public DoomPicture GetPatch(string name)
        {
            DoomPicture pic;
            if (_patchCache.TryGetValue(name, out pic)) return pic;

            int idx = _wad.FindLump(name);
            if (idx < 0) { _patchCache[name] = null; return null; }

            try
            {
                pic = DoomPicture.Parse(_wad.ReadLump(idx), name);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[DoomGraphics] patch '" + name + "' failed: " + e.Message);
                pic = null;
            }
            _patchCache[name] = pic;
            return pic;
        }

        // ------------------------------------------------------- wall textures

        /// <summary>
        /// Composites a wall texture from its patches. Returns null for the sky
        /// marker and for unknown names. Textures are opaque unless a patch gap
        /// leaves holes, which happens on grates and fences.
        /// </summary>
        public Texture2D GetWallTexture(string name)
        {
            if (string.IsNullOrEmpty(name) || name == "-") return null;
            if (string.Equals(name, SkyFlat, StringComparison.OrdinalIgnoreCase)) return null;

            Texture2D cached;
            if (_texCache.TryGetValue("W:" + name, out cached)) return cached;

            var def = GetTextureDef(name);
            if (def == null)
            {
                _texCache["W:" + name] = null;
                return null;
            }

            int w = def.Width, h = def.Height;
            if (w <= 0 || h <= 0)
            {
                _texCache["W:" + name] = null;
                return null;
            }

            var indices = new int[w * h];
            for (int i = 0; i < indices.Length; i++) indices[i] = -1;

            for (int pi = 0; pi < def.Patches.Length; pi++)
            {
                var tp = def.Patches[pi];
                if (PatchNames == null || tp.PatchIndex >= PatchNames.Length) continue;

                var pic = GetPatch(PatchNames[tp.PatchIndex]);
                if (pic == null) continue;

                for (int py = 0; py < pic.Height; py++)
                {
                    int ty = tp.OriginY + py;
                    if (ty < 0 || ty >= h) continue;

                    for (int px = 0; px < pic.Width; px++)
                    {
                        int tx = tp.OriginX + px;
                        if (tx < 0 || tx >= w) continue;

                        int src = pic.Indices[py * pic.Width + px];
                        if (src < 0) continue;      // transparent post gap
                        indices[ty * w + tx] = src;
                    }
                }
            }

            var tex = BuildTexture(indices, w, h, name, true);
            _texCache["W:" + name] = tex;
            return tex;
        }

        // ---------------------------------------------------------------- flats

        /// <summary>
        /// Flats are raw palette indices with no header. Standard size is 64x64
        /// (4096 bytes); a few animated flats are taller and get clipped.
        /// </summary>
        public Texture2D GetFlat(string name)
        {
            if (string.IsNullOrEmpty(name) || name == "-") return null;
            if (string.Equals(name, SkyFlat, StringComparison.OrdinalIgnoreCase)) return null;

            Texture2D cached;
            if (_texCache.TryGetValue("F:" + name, out cached)) return cached;

            int idx = _wad.FindLump(name);
            if (idx < 0) { _texCache["F:" + name] = null; return null; }

            var data = _wad.ReadLump(idx);
            int side = 64;
            if (data.Length < side * side)
            {
                // Unexpectedly small: not a usable flat.
                Debug.LogWarning("[DoomGraphics] flat '" + name + "' is only " + data.Length + " bytes");
                _texCache["F:" + name] = null;
                return null;
            }

            var indices = new int[side * side];
            for (int i = 0; i < indices.Length; i++) indices[i] = data[i];

            var tex = BuildTexture(indices, side, side, name, false);
            _texCache["F:" + name] = tex;
            return tex;
        }

        // -------------------------------------------------------------- sprites

        public Texture2D GetSprite(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;

            Texture2D cached;
            if (_texCache.TryGetValue("S:" + name, out cached)) return cached;

            var pic = GetPatch(name);
            if (pic == null) { _texCache["S:" + name] = null; return null; }

            var tex = BuildTexture(pic.Indices, pic.Width, pic.Height, name, false);
            _texCache["S:" + name] = tex;
            return tex;
        }

        // ------------------------------------------------------------- graphics

        /// <summary>
        /// Any standalone graphic lump — the status bar, its numbers, the face.
        /// These are pictures like sprites but live outside the sprite markers,
        /// so the sprite set cannot find them; the patch table can.
        /// </summary>
        public Texture2D GetGraphic(string name)
        {
            return GetSprite(name);
        }

        // -------------------------------------------------------------- helpers

        /// <summary>
        /// Converts palette indices into a Unity texture. Doom pictures are
        /// top-down while Unity textures are bottom-up, so rows are flipped here.
        /// Index -1 becomes fully transparent.
        /// </summary>
        private Texture2D BuildTexture(int[] indices, int w, int h, string name, bool fillHoles)
        {
            var pal = Palette.Main;
            var pixels = new Color32[w * h];

            for (int y = 0; y < h; y++)
            {
                int srcRow = y * w;
                int dstRow = (h - 1 - y) * w;      // vertical flip
                for (int x = 0; x < w; x++)
                {
                    int pi = indices[srcRow + x];
                    if (pi < 0)
                    {
                        // Wall textures with gaps read as black in vanilla when the
                        // gap is interior; keeping them transparent is closer to
                        // intent for grates and lets the shader decide.
                        pixels[dstRow + x] = new Color32(0, 0, 0, 0);
                    }
                    else
                    {
                        pixels[dstRow + x] = pal[pi & 0xFF];
                    }
                }
            }

            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false)
            {
                name = name,
                filterMode = FilterMode.Point,      // preserve the pixel look
                wrapMode = TextureWrapMode.Repeat,
                anisoLevel = 0
            };
            tex.SetPixels32(pixels);
            tex.Apply(false, false);
            return tex;
        }

        private static short ReadI16(byte[] d, int o)
        {
            return (short)(d[o] | (d[o + 1] << 8));
        }

        private static int ReadI32(byte[] d, int o)
        {
            return d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24);
        }

        public string Describe()
        {
            var sb = new StringBuilder();
            sb.AppendLine("GRAPHICS from " + Path.GetFileName(_wad.FilePath));
            sb.AppendLine("  palettes     : " + Palette.Count);
            sb.AppendLine("  patch names  : " + (PatchNames != null ? PatchNames.Length : 0));
            sb.AppendLine("  texture defs : " + _textureDefs.Count);
            sb.AppendLine("  flats        : " + _flatNames.Count);
            sb.AppendLine("  sprites      : " + _spriteNames.Count);
            return sb.ToString();
        }
    }
}
