using System;
using System.IO;
using UnityEngine;
using XLua;

namespace DoomEtmr.Runtime
{
    /// <summary>
    /// Doom sound lumps for the runtime loader: a DMX lump rewritten as a
    /// 16-bit mono WAV, so a mod's own effects can be played by the platform's
    /// audio module from the app's folder. The editor baker uses the same
    /// conversion, which is why it lives here and not in the editor assembly.
    /// </summary>
    [LuaCallCSharp]
    public static class DoomSound
    {
        /// <summary>Rewrites one DMX lump as a 16-bit mono WAV, or null.</summary>
        public static byte[] DmxToWav(byte[] lump, string name)
        {
            if (lump == null || lump.Length < 8 + 32)
            {
                Debug.LogWarning("[DoomSound] " + name + " is too short to be a sound");
                return null;
            }

            int format = lump[0] | (lump[1] << 8);
            int rate = lump[2] | (lump[3] << 8);
            int count = lump[4] | (lump[5] << 8) | (lump[6] << 16) | (lump[7] << 24);
            if (format != 3 || rate <= 0)
            {
                Debug.LogWarning("[DoomSound] " + name + " is not a DMX sound (format " + format + ")");
                return null;
            }

            // The count includes the 16 padding bytes at each end of the data.
            count = Math.Min(count, lump.Length - 8);
            int samples = count - 32;
            if (samples <= 0)
            {
                Debug.LogWarning("[DoomSound] " + name + " has no samples");
                return null;
            }

            const int bitsPerSample = 16;
            int dataBytes = samples * 2;

            using (var ms = new MemoryStream(44 + dataBytes))
            using (var w = new BinaryWriter(ms))
            {
                w.Write(new[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' });
                w.Write(36 + dataBytes);
                w.Write(new[] { (byte)'W', (byte)'A', (byte)'V', (byte)'E' });
                w.Write(new[] { (byte)'f', (byte)'m', (byte)'t', (byte)' ' });
                w.Write(16);                    // size of the format chunk
                w.Write((short)1);              // PCM
                w.Write((short)1);              // mono
                w.Write(rate);
                w.Write(rate * 2);              // bytes a second
                w.Write((short)2);              // bytes a frame
                w.Write((short)bitsPerSample);
                w.Write(new[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' });
                w.Write(dataBytes);

                // Unsigned 8-bit to signed 16-bit: centre on zero, scale by 256.
                for (int i = 0; i < samples; i++)
                    w.Write((short)((lump[8 + 16 + i] - 128) << 8));

                return ms.ToArray();
            }
        }

        /// <summary>
        /// Writes one DS* lump of a WAD out as a WAV file and returns its path,
        /// or null when the WAD has no such lump or it cannot be decoded.
        /// </summary>
        public static string WadSound(string wadPath, string lump, string outPath)
        {
            try
            {
                string want = (lump ?? "").Trim().ToUpperInvariant();
                if (want.Length == 0 || string.IsNullOrEmpty(wadPath)) return null;

                byte[] data = ReadLump(wadPath, want);
                if (data == null) return null;

                byte[] wav;
                // Some modern WADs keep a ready WAV inside the lump already.
                if (data.Length > 12 && data[0] == 'R' && data[1] == 'I' &&
                    data[2] == 'F' && data[3] == 'F')
                {
                    wav = data;
                }
                else
                {
                    wav = DmxToWav(data, lump);
                }
                if (wav == null) return null;

                string dir = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllBytes(outPath, wav);
                return outPath;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[DoomSound] " + lump + " from " + wadPath + ": " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// Writes one sound file out of a PK3/IPK3, which is already a WAV or an
        /// OGG, and returns its path. Null when the archive has no such entry.
        /// </summary>
        public static string ZipSound(string zipPath, string entry, string outPath)
        {
            try
            {
                using (var fs = File.OpenRead(zipPath))
                using (var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Read))
                {
                    var item = zip.GetEntry(entry);
                    if (item == null) return null;
                    string dir = Path.GetDirectoryName(outPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    using (var input = item.Open())
                    using (var output = File.Create(outPath))
                        input.CopyTo(output);
                    return outPath;
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[DoomSound] " + entry + " from " + zipPath + ": " + e.Message);
                return null;
            }
        }

        /// <summary>The bytes of the last lump with this name, or null.</summary>
        private static byte[] ReadLump(string wadPath, string name)
        {
            using (var fs = File.OpenRead(wadPath))
            using (var br = new BinaryReader(fs))
            {
                if (fs.Length < 12) return null;
                string id = new string(br.ReadChars(4));
                if (id != "IWAD" && id != "PWAD") return null;
                int count = br.ReadInt32();
                int dir = br.ReadInt32();
                if (count < 0 || dir < 0 || dir + (long)count * 16 > fs.Length) return null;
                long at = -1, size = 0;
                fs.Position = dir;
                for (int i = 0; i < count; i++)
                {
                    int offset = br.ReadInt32();
                    int length = br.ReadInt32();
                    byte[] raw = br.ReadBytes(8);
                    int z = Array.IndexOf(raw, (byte)0);
                    if (z < 0) z = 8;
                    string lump = System.Text.Encoding.ASCII.GetString(raw, 0, z).Trim().ToUpperInvariant();
                    if (lump == name && length > 0) { at = offset; size = length; }
                }
                if (at < 0 || at + size > fs.Length) return null;
                fs.Position = at;
                return br.ReadBytes((int)size);
            }
        }
    }
}
