using System;
using System.IO;
using System.IO.Compression;
using UnityEngine;
using XLua;

namespace DoomEtmr.Runtime
{
    /// <summary>
    /// The graphics a PK3/IPK3 mod can replace, decoded for the runtime loader.
    /// Doom's own pictures are palette indices in a WAD; a modern mod ships PNG
    /// files in sprites/, flats/, patches/ or textures/, so the zip is read here
    /// and the image comes out as truecolor RGBA that the Lua texture builder
    /// can use directly.
    ///
    /// One call returns the size, the offsets and the pixels together, as one
    /// byte array: twelve bytes of header (four little-endian int16: width,
    /// height, left offset, top offset; then an int32 whose bit 0 says the
    /// image has transparent pixels) followed by the RGBA pixels, bottom row
    /// first, which is the order Unity's texture API wants. xLua hands a byte
    /// array to Lua as a byte-safe string, so nothing is re-encoded on the way.
    /// </summary>
    [LuaCallCSharp]
    public static class DoomMods
    {
        /// <summary>
        /// Decodes one image entry of a zip, or returns null. Must run on the
        /// main thread: Unity's image decoder does.
        /// </summary>
        public static byte[] Image(string zipPath, string entry)
        {
            try
            {
                byte[] file = null;
                using (var fs = File.OpenRead(zipPath))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
                {
                    var item = zip.GetEntry(entry);
                    if (item == null) return null;
                    using (var input = item.Open())
                    using (var ms = new MemoryStream((int)item.Length))
                    {
                        input.CopyTo(ms);
                        file = ms.ToArray();
                    }
                }

                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                bool loaded = tex.LoadImage(file);
                if (!loaded)
                {
                    UnityEngine.Object.Destroy(tex);
                    return null;
                }
                int w = tex.width, h = tex.height;
                Color32[] pixels = tex.GetPixels32();
                UnityEngine.Object.Destroy(tex);

                // A wall texture taller than 2048 is not something a phone should
                // meet; the loader's own detail cap shrinks it further anyway.
                if (w <= 0 || h <= 0 || w > 2048 || h > 2048) return null;

                var rgba = new byte[w * h * 4];
                bool holes = false;
                for (int y = 0; y < h; y++)
                {
                    int src = y * w;
                    int dst = y * w * 4;
                    for (int x = 0; x < w; x++)
                    {
                        Color32 c = pixels[src + x];
                        if (c.a < 255) holes = true;
                        int at = dst + x * 4;
                        rgba[at] = c.r;
                        rgba[at + 1] = c.g;
                        rgba[at + 2] = c.b;
                        rgba[at + 3] = c.a;
                    }
                }

                var result = new byte[12 + rgba.Length];
                PutI2(result, 0, w);
                PutI2(result, 2, h);
                // A PNG carries no Doom picture offsets. A sprite is centred and
                // stands on its bottom edge; a wall texture ignores them.
                PutI2(result, 4, w / 2);
                PutI2(result, 6, h);
                int flags = holes ? 1 : 0;
                result[8] = (byte)(flags & 0xFF);
                result[9] = (byte)((flags >> 8) & 0xFF);
                result[10] = (byte)((flags >> 16) & 0xFF);
                result[11] = (byte)((flags >> 24) & 0xFF);
                Buffer.BlockCopy(rgba, 0, result, 12, rgba.Length);
                return result;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[DoomMods] " + entry + " from " + zipPath + ": " + e.Message);
                return null;
            }
        }

        private static void PutI2(byte[] b, int at, int v)
        {
            b[at] = (byte)(v & 0xFF);
            b[at + 1] = (byte)((v >> 8) & 0xFF);
        }
    }
}
