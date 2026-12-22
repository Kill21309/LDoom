using System;
using System.IO;
using UnityEngine;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>
    /// Pulls the game's sound effects out of a WAD and writes them as WAV files
    /// for the package.
    ///
    /// A sound lump (DSxxxxxx) is Doom's DMX format; the conversion itself lives
    /// in DoomEtmr.Runtime.DoomSound, because the runtime loader needs the same
    /// code to play a mod's own sound. The files are not Unity assets: they go
    /// beside the bundle in the package (sounds/dspistol.wav and so on), which
    /// is where EMRAPI.Audio looks.
    /// </summary>
    public static class SoundBaker
    {
        /// <summary>
        /// The effects the script asks for by name, lower-case lump names. The
        /// list lives here and in Lua/doom.lua (SND); a name used there that is
        /// missing here simply plays nothing.
        /// </summary>
        public static readonly string[] Lumps =
        {
            "dspistol", "dsshotgn", "dsrlaunc", "dsplasma", "dsbfg",
            "dsbarexp", "dsfirxpl", "dsfirsht",
            "dsdoropn", "dsdorcls", "dspstart", "dspstop",
            "dsswtchn", "dsswtchx",
            "dsitemup", "dswpnup", "dsgetpow",
            "dsplpain", "dspldeth", "dsnoway", "dspunch", "dssawhit",
            "dssawup", "dssawidl", "dssawful"
        };

        /// <summary>
        /// Writes every sound the game uses into outDir. Returns a summary and
        /// warns about a lump the WAD does not have.
        /// </summary>
        public static string Export(string wadPath, string outDir)
        {
            if (!File.Exists(wadPath))
                throw new FileNotFoundException("WAD not found: " + wadPath);

            var wad = new WadFile(wadPath);

            if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
            Directory.CreateDirectory(outDir);

            int written = 0;
            long bytes = 0;
            foreach (string name in Lumps)
            {
                byte[] lump;
                if (!wad.TryReadLump(name.ToUpperInvariant(), out lump))
                {
                    Debug.LogWarning("[SoundBaker] " + name + " is not in this WAD");
                    continue;
                }

                byte[] wav = DoomEtmr.Runtime.DoomSound.DmxToWav(lump, name);
                if (wav == null) continue;

                File.WriteAllBytes(Path.Combine(outDir, name + ".wav"), wav);
                written++;
                bytes += wav.Length;
            }

            return written + " of " + Lumps.Length + " sounds, " + bytes + " bytes";
        }
    }
}
