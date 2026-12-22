using System;
using System.IO;
using XLua;

namespace DoomEtmr.Runtime
{
    /// <summary>
    /// Reads only a WAD's directory and answers whether a lump is there. The
    /// music search needs this for every WAD beside a custom map; opening each
    /// of them whole in Lua (tens of megabytes) just to look at a name would
    /// cost more memory than the level itself.
    /// </summary>
    [LuaCallCSharp]
    public static class DoomWadIndex
    {
        public static bool HasLump(string path, string lump)
        {
            string want = (lump ?? "").Trim().ToUpperInvariant();
            if (want.Length == 0 || string.IsNullOrEmpty(path)) return false;
            try
            {
                using (var fs = File.OpenRead(path))
                using (var br = new BinaryReader(fs))
                {
                    if (fs.Length < 12) return false;
                    string id = new string(br.ReadChars(4));
                    if (id != "IWAD" && id != "PWAD") return false;
                    int count = br.ReadInt32();
                    int dir = br.ReadInt32();
                    if (count < 0 || dir < 0 || dir + (long)count * 16 > fs.Length) return false;
                    fs.Position = dir;
                    for (int i = 0; i < count; i++)
                    {
                        br.ReadInt32();
                        br.ReadInt32();
                        byte[] raw = br.ReadBytes(8);
                        int z = Array.IndexOf(raw, (byte)0);
                        if (z < 0) z = 8;
                        string name = System.Text.Encoding.ASCII.GetString(raw, 0, z).Trim().ToUpperInvariant();
                        if (name == want) return true;
                    }
                }
            }
            catch { }
            return false;
        }
    }
}
