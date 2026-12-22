using System;
using System.IO;
using System.IO.Compression;
using XLua;

namespace DoomEtmr.Runtime
{
    /// <summary>
    /// The little of a PK3/IPK3 (a zip) the runtime loader needs: its entry
    /// names, and one entry written out as a file so a map WAD kept inside the
    /// archive goes through the same parser as a loose WAD. Nothing else in the
    /// archive is used yet: textures and sprites still come from the IWAD.
    /// </summary>
    [LuaCallCSharp]
    public static class DoomPk3
    {
        /// <summary>True when the file starts with a zip signature.</summary>
        public static bool IsPk3(string path)
        {
            try
            {
                using (var fs = File.OpenRead(path))
                {
                    if (fs.Length < 4) return false;
                    int a = fs.ReadByte(), b = fs.ReadByte(), c = fs.ReadByte(), d = fs.ReadByte();
                    return a == 'P' && b == 'K' &&
                           ((c == 3 && d == 4) || (c == 5 && d == 6) || (c == 7 && d == 8));
                }
            }
            catch { return false; }
        }

        /// <summary>Every entry name, directory entries included.</summary>
        public static string[] Entries(string path)
        {
            try
            {
                using (var fs = File.OpenRead(path))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
                {
                    var names = new string[zip.Entries.Count];
                    for (int i = 0; i < zip.Entries.Count; i++) names[i] = zip.Entries[i].FullName;
                    return names;
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Writes one entry to outPath; returns outPath, or null.</summary>
        public static string Extract(string path, string entry, string outPath)
        {
            try
            {
                using (var fs = File.OpenRead(path))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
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
            catch
            {
                return null;
            }
        }
    }
}
