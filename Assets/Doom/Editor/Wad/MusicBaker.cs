using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>
    /// Bakes a level's music into a WAV the platform can play.
    ///
    /// Doom's music lumps are MUS or MIDI; Freedoom ships real MIDI files
    /// ("MThd"), and the instruments are in GENMIDI — Adlib/OPL2 patches, the
    /// chip the game was written for. Both are read here and played through a
    /// small two-operator FM synthesizer: the same patches and the same notes,
    /// so the track sounds like the level it belongs to rather than a generic
    /// beep.
    ///
    /// The result is one mono 16-bit WAV at 22050 Hz, written next to the
    /// bundle in music/ — the folder EMRAPI.Audio resolves paths against, the
    /// same way it already plays sounds/. Lua loops it by re-playing the file
    /// every <see cref="LoopSeconds"/>.
    ///
    /// What is not modelled: pitch bend, stereo panning, the OPL2's exact
    /// envelope tables and key scaling. The FM core keeps the patch's attack,
    /// decay, sustain, release, waveform, feedback and modulation depth, which
    /// is what makes the instruments recognisable.
    /// </summary>
    public static class MusicBaker
    {
        public const string DefaultLump = "D_E1M1";
        public const int SampleRate = 22050;

        /// <summary>
        /// The tracks shipped in the bundle: the whole first episode, so a map
        /// whose own MIDI cannot be rendered on the device falls back to ITS
        /// track. With only three baked, E1M4..E1M9 all fell back to D_E1M3,
        /// which the player hears as the music restarting after E1M3.
        /// </summary>
        public static readonly string[] Tracks = { "D_E1M1", "D_E1M2", "D_E1M3", "D_E1M4", "D_E1M5", "D_E1M6", "D_E1M7", "D_E1M8", "D_E1M9" };

        /// <summary>Prefab per track, holding an AudioSource; Lua picks one by name.</summary>
        public const string PrefabPrefix = "DoomMusic_";

        public const string MusicFolder = MapBaker.GeneratedRoot + "/Music";

        public static string PrefabName(string lump)
        {
            return PrefabPrefix + lump;
        }

        /// <summary>Seconds of release rendered after the last MIDI event.</summary>
        public const float TailSeconds = 1.5f;

        /// <summary>
        /// The music is background: the effects are baked at their own level and
        /// there is no per-stream volume in the platform's audio call, so the
        /// track is rendered about 7 dB under them.
        /// </summary>
        public const float OutputGain = 0.6f;

        private const string ShaderlessFolder = "EtmrApps/build";

        [MenuItem("Doom/Bake Music (E1M1)", false, 36)]
        public static void BakeMenu()
        {
            Debug.Log("[Music] " + Export(HudBuilder.DefaultWadPath, ShaderlessFolder + "/DoomMusic"));
        }

        [MenuItem("Doom/Bake Music Tracks", false, 37)]
        public static void BakeTracksMenu()
        {
            Debug.Log("[Music] " + BuildPrefabs(HudBuilder.DefaultWadPath));
        }

        /// <summary>
        /// Renders every track into Assets/Doom/Generated/Music, imports it as an
        /// AudioClip and writes one prefab per track with a looping, flat
        /// AudioSource. The platform's audio call has no loop, no stop and no
        /// volume, so the game drives the AudioSource from Lua instead.
        /// </summary>
        public static string BuildPrefabs(string wadPath)
        {
            if (!File.Exists(wadPath)) throw new FileNotFoundException("WAD not found: " + wadPath);
            if (!AssetDatabase.IsValidFolder(MusicFolder)) EnsureFolder(MusicFolder);
            if (!AssetDatabase.IsValidFolder(MapBaker.GeneratedRoot + "/App"))
                EnsureFolder(MapBaker.GeneratedRoot + "/App");

            var wad = new WadFile(wadPath);
            var patchSet = GenMidi.Load(wad.ReadLump(wad.FindLump("GENMIDI")));
            string report = "";

            foreach (string lump in Tracks)
            {
                int index = wad.FindLump(lump);
                if (index < 0)
                {
                    report += lump + " missing; ";
                    continue;
                }

                var song = MidiSong.Load(wad.ReadLump(index));
                float[] samples = Render(song, patchSet, out double length,
                                         out double melodyRms, out double drumRms);

                string wavPath = MusicFolder + "/" + lump.ToLowerInvariant() + ".wav";
                Wav(samples, wavPath);
                AssetDatabase.ImportAsset(wavPath, ImportAssetOptions.ForceUpdate);

                var importer = AssetImporter.GetAtPath(wavPath) as AudioImporter;
                if (importer != null)
                {
                    var settings = importer.defaultSampleSettings;
                    // Compressed in memory: three tracks decompressed at load
                    // would hold about 27 MB of 16-bit samples; Vorbis stays
                    // around 4.5 MB and the source decodes as it plays.
                    settings.loadType = AudioClipLoadType.CompressedInMemory;
                    settings.compressionFormat = AudioCompressionFormat.Vorbis;
                    settings.quality = 0.7f;
                    importer.defaultSampleSettings = settings;
                    importer.forceToMono = true;
                    importer.SaveAndReimport();
                }

                var clip = AssetDatabase.LoadAssetAtPath<AudioClip>(wavPath);
                if (clip == null)
                {
                    report += lump + " import failed; ";
                    continue;
                }

                var go = new GameObject(PrefabName(lump));
                try
                {
                    var source = go.AddComponent<AudioSource>();
                    source.clip = clip;
                    source.loop = true;
                    source.playOnAwake = false;
                    source.spatialBlend = 0f;      // music is not in the room
                    source.volume = 0.6f;          // the script owns the real volume
                    source.priority = 32;

                    string prefabPath = MapBaker.GeneratedRoot + "/App/" +
                                        PrefabName(lump) + ".prefab";
                    if (PrefabUtility.SaveAsPrefabAsset(go, prefabPath) == null)
                        throw new InvalidOperationException("Failed to save " + prefabPath);
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(go);
                }

                report += lump + " " + (new FileInfo(wavPath).Length / 1024) + " KiB, " +
                          length.ToString("F1") + " s, mix " +
                          Db(melodyRms, drumRms).ToString("F1") + " dB; ";
            }

            // The second engine (SET.midi = "soft"): the same lumps through
            // the runtime player's oscillator synth, as its own prefabs. The
            // choice is made in the game's options; a baked track cannot be
            // re-rendered on the device, where there is no WAD file to read.
            string softFolder = MusicFolder + "Soft";
            if (!AssetDatabase.IsValidFolder(softFolder)) EnsureFolder(softFolder);
            foreach (string lump in Tracks)
            {
                if (wad.FindLump(lump) < 0) continue;

                float[] softSamples;
                try
                {
                    softSamples = DoomEtmr.Runtime.DoomMusicPlayer.RenderLump(wadPath, lump, wadPath, true);
                }
                catch (Exception ex)
                {
                    report += lump + " soft failed (" + ex.Message + "); ";
                    continue;
                }
                if (softSamples == null) continue;

                string wavPath = softFolder + "/" + lump.ToLowerInvariant() + ".wav";
                Wav(softSamples, wavPath);
                AssetDatabase.ImportAsset(wavPath, ImportAssetOptions.ForceUpdate);

                var importer = AssetImporter.GetAtPath(wavPath) as AudioImporter;
                if (importer != null)
                {
                    var settings = importer.defaultSampleSettings;
                    settings.loadType = AudioClipLoadType.CompressedInMemory;
                    settings.compressionFormat = AudioCompressionFormat.Vorbis;
                    settings.quality = 0.7f;
                    importer.defaultSampleSettings = settings;
                    importer.forceToMono = true;
                    importer.SaveAndReimport();
                }

                var clip = AssetDatabase.LoadAssetAtPath<AudioClip>(wavPath);
                if (clip == null)
                {
                    report += lump + " soft import failed; ";
                    continue;
                }

                var go = new GameObject("DoomMusicSoft_" + lump);
                try
                {
                    var source = go.AddComponent<AudioSource>();
                    source.clip = clip;
                    source.loop = true;
                    source.playOnAwake = false;
                    source.spatialBlend = 0f;
                    source.volume = 0.6f;
                    source.priority = 32;

                    string prefabPath = MapBaker.GeneratedRoot + "/App/DoomMusicSoft_" + lump + ".prefab";
                    if (PrefabUtility.SaveAsPrefabAsset(go, prefabPath) == null)
                        throw new InvalidOperationException("Failed to save " + prefabPath);
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(go);
                }

                report += lump + "S " + (new FileInfo(wavPath).Length / 1024) + " KiB; ";
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            return report.TrimEnd(' ', ';');
        }

        private static void EnsureFolder(string assetPath)
        {
            if (AssetDatabase.IsValidFolder(assetPath)) return;
            string parent = Path.GetDirectoryName(assetPath).Replace('\\', '/');
            string leaf = Path.GetFileName(assetPath);
            if (!AssetDatabase.IsValidFolder(parent)) EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, leaf);
        }

        // ---------------------------------------------------------------- entry

        /// <summary>
        /// Renders the music lump into outFolder/&lt;lump lower case&gt;.wav and
        /// returns a one-line report: path, size, length.
        /// </summary>
        public static string Export(string wadPath, string outFolder)
        {
            if (!File.Exists(wadPath)) throw new FileNotFoundException("WAD not found: " + wadPath);

            var wad = new WadFile(wadPath);
            int lumpIndex = wad.FindLump(DefaultLump);
            if (lumpIndex < 0) throw new FileNotFoundException("No " + DefaultLump + " in " + wadPath);

            var song = MidiSong.Load(wad.ReadLump(lumpIndex));
            var patchSet = GenMidi.Load(wad.ReadLump(wad.FindLump("GENMIDI")));

            float[] samples = Render(song, patchSet, out double length,
                                     out double melodyRms, out double drumRms);
            Wav(samples, Path.Combine(outFolder, DefaultLump.ToLowerInvariant() + ".wav"));

            var info = new FileInfo(Path.Combine(outFolder, DefaultLump.ToLowerInvariant() + ".wav"));
            return DefaultLump.ToLowerInvariant() + ".wav " + (info.Length / 1024) + " KiB, " +
                   length.ToString("F2") + " s, " + song.Count + " events, peak " +
                   Peak(samples).ToString("F3") + ", mix " +
                   Db(melodyRms, drumRms).ToString("F1") + " dB";
        }

        /// <summary>
        /// Diagnostic: renders the melody and the drums of the first track into
        /// outFolder separately, without normalisation, and reports the peak and
        /// RMS of each. A part that is far below the other in peak is the one
        /// the peak normaliser of the full mix then buries.
        /// </summary>
        public static string ExportParts(string wadPath, string outFolder)
        {
            if (!File.Exists(wadPath)) throw new FileNotFoundException("WAD not found: " + wadPath);

            var wad = new WadFile(wadPath);
            var song = MidiSong.Load(wad.ReadLump(wad.FindLump(DefaultLump)));
            var patchSet = GenMidi.Load(wad.ReadLump(wad.FindLump("GENMIDI")));
            Directory.CreateDirectory(outFolder);

            float[] mel = Render(song, patchSet, out double melLength, out double melRms,
                                 out double melDrums, false, true, false);
            float[] dr = Render(song, patchSet, out double drLength, out double drMelody,
                                out double drRms, true, false, false);

            Wav(mel, Path.Combine(outFolder, "parts_melody.wav"));
            Wav(dr, Path.Combine(outFolder, "parts_drums.wav"));

            // Solo instruments, to hear what one patch does on its own: the
            // channels of E1M1 are a distorted guitar, two basses, and the kit.
            for (int c = 0; c < 4; c++)
            {
                float[] solo = Render(song, patchSet, out double soloLength, out double soloMelody,
                                      out double soloDrums, true, true, true, c);
                Wav(solo, Path.Combine(outFolder, "solo_ch" + c + ".wav"));
            }

            return "melody peak " + Peak(mel).ToString("F3") + " rms " + melRms.ToString("F4") +
                   "; drums peak " + Peak(dr).ToString("F3") + " rms " + drRms.ToString("F4") +
                   "; mix " + Db(melRms, drRms).ToString("F1") + " dB";
        }

        /// <summary>
        /// The mix is bottom-heavy by construction: GENMIDI's bass patches use
        /// a frequency multiple of 0.5, so their notes land at 29-60 Hz and, on
        /// their own, measure about 20 dB above the guitar. That is inaudible
        /// on a phone speaker, and the tune then reads as drums only. A
        /// second-order high-pass at 80 Hz and a gentle lift at 700 Hz put the
        /// melody back on top of the bass without cutting the bass line.
        /// </summary>
        private static void Balance(float[] samples)
        {
            var high = Biquad.HighPass(SampleRate, 80.0, 0.707);
            var lift = Biquad.Peak(SampleRate, 700.0, 0.8, 6.0);
            for (int i = 0; i < samples.Length; i++)
                samples[i] = (float)lift.Step(high.Step(samples[i]));
        }

        /// <summary>One RBJ biquad, direct form I — enough for tone shaping.</summary>
        private sealed class Biquad
        {
            private double _b0, _b1, _b2, _a1, _a2;
            private double _x1, _x2, _y1, _y2;

            public double Step(double x)
            {
                double y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
                _x2 = _x1; _x1 = x;
                _y2 = _y1; _y1 = y;
                return y;
            }

            public static Biquad HighPass(double rate, double hz, double q)
            {
                double w = 2.0 * Math.PI * hz / rate;
                double cos = Math.Cos(w), alpha = Math.Sin(w) / (2.0 * q);
                var f = new Biquad();
                f.Set((1 + cos) / 2, -(1 + cos), (1 + cos) / 2, 1 + alpha, -2 * cos, 1 - alpha);
                return f;
            }

            public static Biquad Peak(double rate, double hz, double q, double gainDb)
            {
                double w = 2.0 * Math.PI * hz / rate;
                double cos = Math.Cos(w), alpha = Math.Sin(w) / (2.0 * q);
                double a = Math.Pow(10.0, gainDb / 40.0);
                var f = new Biquad();
                f.Set(1 + alpha * a, -2 * cos, 1 - alpha * a,
                      1 + alpha / a, -2 * cos, 1 - alpha / a);
                return f;
            }

            private void Set(double b0, double b1, double b2, double a0, double a1, double a2)
            {
                _b0 = b0 / a0; _b1 = b1 / a0; _b2 = b2 / a0;
                _a1 = a1 / a0; _a2 = a2 / a0;
            }
        }

        private static float Peak(float[] samples)
        {
            float peak = 0f;
            for (int i = 0; i < samples.Length; i++)
            {
                float a = samples[i] < 0f ? -samples[i] : samples[i];
                if (a > peak) peak = a;
            }
            return peak;
        }

        /// <summary>
        /// The melody-to-drums ratio of a render, in dB. A track where this is
        /// far below zero is heard as percussion only.
        /// </summary>
        private static double Db(double melodyRms, double drumRms)
        {
            if (melodyRms <= 1e-9) return -120.0;
            if (drumRms <= 1e-9) return 120.0;
            return 20.0 * Math.Log10(melodyRms / drumRms);
        }

        // --------------------------------------------------------------- render

        /// <summary>Voices the melody may hold; a track rarely needs more.</summary>
        private const int MelodicVoices = 24;

        /// <summary>Voices for the kit: a roll plus a crash, and no more.</summary>
        private const int DrumVoices = 12;

        private static float[] Render(MidiSong song, GenMidi patches, out double length,
            out double melodyRms, out double drumRms, bool drums = true, bool melody = true,
            bool normalise = true, int channelFilter = -1)
        {
            length = song.Length + TailSeconds;
            int total = (int)(length * SampleRate);

            var channels = new Channel[16];
            for (int i = 0; i < channels.Length; i++) channels[i] = new Channel();

            var voices = new List<Voice>(MelodicVoices);
            var hits = new List<Voice>(DrumVoices);
            var raw = new float[total];
            // Split energy, so the report says whether the melody can be heard
            // at all: drums are synthesised several times louder than an OPL
            // voice, and a track mixed by peak alone then reads as percussion.
            double melodySq = 0.0, drumSq = 0.0;

            int next = 0;
            float dt = 1f / SampleRate;
            // OPL2's half- and quarter-wave shapes are not symmetric, so a
            // bank of them carries a DC offset that would eat the headroom;
            // the chip's output stage blocks it, and so does this one-pole
            // high-pass (about 17 Hz).
            float dcX1 = 0f, dcY1 = 0f;

            for (int i = 0; i < total; i++)
            {
                float t = i * dt;
                while (next < song.Events.Count && song.Events[next].Time <= t)
                {
                    if (channelFilter < 0 || song.Events[next].Channel == channelFilter)
                        Apply(song.Events[next], channels, patches, voices, hits, t);
                    next++;
                }

                float mix = 0f;
                for (int v = 0; v < voices.Count; v++)
                {
                    var voice = voices[v];
                    if (!voice.Active || !melody) continue;
                    float sample = voice.Step(dt);
                    mix += sample;
                    melodySq += (double)sample * sample;
                }
                for (int v = 0; v < hits.Count; v++)
                {
                    var voice = hits[v];
                    if (!voice.Active || !drums) continue;
                    float sample = voice.Step(dt);
                    mix += sample;
                    drumSq += (double)sample * sample;
                }
                float y = mix - dcX1 + 0.995f * dcY1;
                dcX1 = mix;
                dcY1 = y;
                raw[i] = y;
            }

            melodyRms = Math.Sqrt(melodySq / total);
            drumRms = Math.Sqrt(drumSq / total);

            Balance(raw);

            if (!normalise) return raw;

            // Normalise, then round off the peaks instead of clipping them.
            float peak = Peak(raw);
            float gain = peak > 0.0001f ? 0.85f / peak : 0f;
            for (int i = 0; i < raw.Length; i++)
                raw[i] = (float)Math.Tanh(raw[i] * gain * 1.15f) * 0.92f * OutputGain;

            // Ten milliseconds at each end: the track is looped, and a hard cut
            // would click every time it restarts.
            int fade = Math.Min(SampleRate / 100, total / 2);
            for (int i = 0; i < fade; i++)
            {
                float k = i / (float)fade;
                raw[i] *= k;
                raw[total - 1 - i] *= k;
            }
            return raw;
        }

        private static void Apply(MidiEvent e, Channel[] channels, GenMidi patches,
            List<Voice> voices, List<Voice> hits, float time)
        {
            var ch = channels[e.Channel];

            switch (e.Kind)
            {
                case MidiEvent.NoteOn:
                    StartNote(e, ch, patches, voices, hits, time);
                    break;

                case MidiEvent.NoteOff:
                    KeyOff(voices, e, false);
                    KeyOff(hits, e, false);
                    break;

                case MidiEvent.Program:
                    ch.Program = e.Key;
                    break;

                case MidiEvent.Volume:
                    ch.Volume = e.Key;
                    break;

                case MidiEvent.Bend:
                    // The controller's 14-bit value is centred on 8192; the
                    // bend range is two semitones, as the OPL player uses.
                    ch.Bend = e.Key - 8192;
                    KeyOff(voices, e, true);
                    KeyOff(hits, e, true);
                    break;

                case MidiEvent.AllNotesOff:
                    KeyOff(voices, e, true);
                    KeyOff(hits, e, true);
                    break;
            }
        }

        /// <summary>Key-off, all-notes-off or bend on one channel, per pool.</summary>
        private static void KeyOff(List<Voice> pool, MidiEvent e, bool retune)
        {
            int bend = e.Key - 8192;
            for (int i = 0; i < pool.Count; i++)
            {
                var voice = pool[i];
                if (!voice.Active || voice.Channel != e.Channel) continue;
                if (e.Kind == MidiEvent.NoteOff)
                {
                    if (voice.Key == e.Key) voice.KeyOff();
                }
                else if (retune) voice.Retune(bend);
                else voice.KeyOff();
            }
        }

        private static void StartNote(MidiEvent e, Channel ch, GenMidi patches,
            List<Voice> voices, List<Voice> hits, float time)
        {
            // Percussion lives in its own pool: a shared one let a busy kit take
            // the melody's voices, and every stolen note cut the tune into
            // fragments — which is heard as noise, not as music.
            var voice = e.Channel == 9 ? TakeVoice(hits, time, DrumVoices)
                                       : TakeVoice(voices, time, MelodicVoices);
            voice.StartedAt = time;

            if (e.Channel == 9)
            {
                // Percussion is synthesised, not played through the OPL patch:
                // a drum's pitch in GENMIDI comes from its carrier frequency
                // multiplier, and read as a note it turns the kit into a row of
                // random beeps at whatever multiple the patch happens to use.
                voice.StartDrum(e.Key, e.Value, ch);
                return;
            }

            var instr = patches.Melodic[ch.Program & 0x7F];
            voice.Start(instr, e.Key, e.Value, ch, e.Channel, e.Key);
        }

        private static Voice TakeVoice(List<Voice> voices, float time, int limit)
        {
            for (int i = 0; i < voices.Count; i++)
                if (!voices[i].Active) return voices[i];

            if (voices.Count < limit)
            {
                var made = new Voice();
                voices.Add(made);
                return made;
            }

            // Steal the quietest voice, oldest first on a tie.
            int best = 0;
            float quietest = float.MaxValue;
            for (int i = 0; i < voices.Count; i++)
            {
                float level = voices[i].Level();
                if (level < quietest || (Mathf.Approximately(level, quietest) && voices[i].StartedAt < voices[best].StartedAt))
                {
                    quietest = level;
                    best = i;
                }
            }
            return voices[best];
        }

        // ------------------------------------------------------------------ wav

        private static void Wav(float[] samples, string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));

            using (var stream = new FileStream(path, FileMode.Create))
            using (var w = new BinaryWriter(stream))
            {
                int dataBytes = samples.Length * 2;

                w.Write(new[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' });
                w.Write(36 + dataBytes);
                w.Write(new[] { (byte)'W', (byte)'A', (byte)'V', (byte)'E' });
                w.Write(new[] { (byte)'f', (byte)'m', (byte)'t', (byte)' ' });
                w.Write(16);
                w.Write((short)1);            // PCM
                w.Write((short)1);            // mono
                w.Write(SampleRate);
                w.Write(SampleRate * 2);      // byte rate
                w.Write((short)2);            // block align
                w.Write((short)16);           // bits
                w.Write(new[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' });
                w.Write(dataBytes);

                for (int i = 0; i < samples.Length; i++)
                {
                    float v = Mathf.Clamp(samples[i], -1f, 1f);
                    w.Write((short)(v * 32767f));
                }
            }
        }

        // ------------------------------------------------------------- channels

        private sealed class Channel
        {
            public int Program;
            public int Volume = 100;    // Doom starts a channel at 100
            public int Bend;
        }

        // --------------------------------------------------------------- voices

        private sealed class Voice
        {
            public bool Active;
            public int Channel;
            public int Key;
            public float StartedAt;

            private GmOp _mod, _car;
            private int _feedback;
            private float _modFreq, _carFreq;
            private float _pitch;          // semitone multiplier for this note
            private int _waveMod, _waveCar;
            private float _modDepth;
            private float _amp;
            private float _carLevel, _modLevel;
            private bool _additive;
            private float _modPhase, _carPhase, _prevMod;
            private int _note;
            private readonly Envelope _modEnv = new Envelope();
            private readonly Envelope _carEnv = new Envelope();

            // Percussion: a short synthesised hit rather than an FM patch. The
            // kind picks the shape, _drumDecay its tail.
            private const int DrumKick = 1, DrumSnare = 2, DrumTom = 3, DrumHat = 4, DrumCymbal = 5;
            private int _drum;
            private int _drumKind;
            private float _drumTime, _drumEnv, _drumAmp, _drumDecay;
            private float _drumFrom, _drumTo, _drumPhase, _noisePrev;
            private uint _noiseState;

            public float Level()
            {
                if (!Active) return 0f;
                return _drum != 0 ? _drumEnv * _drumAmp : _carEnv.Level * _amp;
            }


            public void Start(GenInstrument instr, int note, int velocity, Channel ch, int channel, int key)
            {
                var voice = instr.Voices[0];

                Active = true;
                Channel = channel;
                Key = key;
                _note = note;
                _mod = voice.Mod;
                _car = voice.Car;
                _feedback = voice.Feedback;

                _additive = (_feedback & 0x01) != 0;
                _waveMod = _mod.Wave;
                _waveCar = _car.Wave;
                _modLevel = _mod.LevelAmp;
                // A patch with the carrier almost fully attenuated would vanish
                // from the mix; keep a little of it so every instrument is heard.
                _carLevel = Mathf.Max(0.10f, _car.LevelAmp);
                _modDepth = 5f;              // radians at full modulation
                _drum = 0;

                float vel = Mathf.Clamp01(velocity / 127f);
                float chan = Mathf.Clamp01(ch.Volume / 127f);
                // Velocity is a curve, not a switch; the channel volume is linear.
                _amp = 0.40f * Mathf.Pow(vel, 1.4f) * chan;

                _pitch = Mathf.Pow(2f, ch.Bend / 49152f);   // +/- 2 semitones

                // OPL pitch, as the original player computes it: the patch's
                // base-note offset transposes the MIDI key (unless the patch is
                // fixed-pitch), and each operator's frequency multiple is the
                // chip's harmonic multiplier. Skipping them put the leads two
                // octaves down and the sub-bass one up, which flattened the
                // arrangement; the beeps that read as random notes came from
                // the percussion patches, and drums are synthesised instead.
                int played = note;
                if ((instr.Flags & 0x0001) == 0) played += voice.BaseNoteOffset;
                while (played < 0) played += 12;
                while (played > 95) played -= 12;

                _modFreq = Frequency(played) * _mod.Multiple;
                _carFreq = Frequency(played) * _car.Multiple;

                _modPhase = 0f;
                _carPhase = 0f;
                _prevMod = 0f;

                _modEnv.Start(_mod, 0.55f);
                _carEnv.Start(_car, 1f);
            }

            /// <summary>
            /// A percussion hit. The General MIDI drum keys are grouped by what
            /// they sound like (kick, snare, toms, hats, cymbals) and each group
            /// gets a short shape of its own — a swept sine for the kick, noise
            /// plus a tone for the snare, high-passed noise for the metal.
            /// </summary>
            public void StartDrum(int key, int velocity, Channel ch)
            {
                Active = true;
                Channel = 9;
                Key = key;
                _drum = 1;
                _drumTime = 0f;
                _drumPhase = 0f;
                _noisePrev = 0f;
                _noiseState = (uint)key * 2654435761u + 12345u;

                float vel = Mathf.Clamp01(velocity / 127f);
                float chan = Mathf.Clamp01(ch.Volume / 127f);
                _drumAmp = 0.34f * Mathf.Pow(vel, 1.2f) * chan;
                _drumEnv = 1f;
                _drumKind = DrumSnare;
                _drumFrom = _drumTo = 200f;
                _drumDecay = 0.15f;

                switch (key)
                {
                    case 35: case 36:
                        _drumKind = DrumKick; _drumFrom = 130f; _drumTo = 45f;
                        _drumDecay = 0.20f; _drumAmp *= 1.15f;
                        break;
                    case 41: _drumKind = DrumTom; _drumFrom = 200f; _drumTo = 140f; _drumDecay = 0.28f; break;
                    case 43: _drumKind = DrumTom; _drumFrom = 170f; _drumTo = 120f; _drumDecay = 0.26f; break;
                    case 45: _drumKind = DrumTom; _drumFrom = 145f; _drumTo = 100f; _drumDecay = 0.24f; break;
                    case 47: _drumKind = DrumTom; _drumFrom = 120f; _drumTo = 82f;  _drumDecay = 0.22f; break;
                    case 48: _drumKind = DrumTom; _drumFrom = 230f; _drumTo = 160f; _drumDecay = 0.30f; break;
                    case 50: _drumKind = DrumTom; _drumFrom = 105f; _drumTo = 70f;  _drumDecay = 0.20f; break;
                    case 42: case 44:
                        _drumKind = DrumHat; _drumDecay = 0.05f; _drumAmp *= 0.55f; break;
                    case 46:
                        _drumKind = DrumHat; _drumDecay = 0.28f; _drumAmp *= 0.50f; break;
                    case 49: case 57:
                        _drumKind = DrumCymbal; _drumDecay = 0.85f; _drumAmp *= 0.55f; break;
                    case 51: case 59:
                        _drumKind = DrumCymbal; _drumDecay = 0.45f; _drumAmp *= 0.45f; break;
                    case 52: case 53: case 55: case 56:
                        _drumKind = DrumCymbal; _drumDecay = 0.60f; _drumAmp *= 0.40f; break;
                    case 37: case 39:
                        _drumKind = DrumSnare; _drumDecay = 0.10f; _drumAmp *= 0.70f; break;
                }
            }

            private float StepDrum(float dt)
            {
                _drumTime += dt;
                float t = _drumTime;
                float env = Mathf.Exp(-t / _drumDecay);
                if (env < 0.0015f) { _drumEnv = 0f; Active = false; return 0f; }
                _drumEnv = env;

                float v;
                switch (_drumKind)
                {
                    case DrumKick:
                    {
                        float f = _drumTo + (_drumFrom - _drumTo) * Mathf.Exp(-t / 0.04f);
                        _drumPhase = Advance(_drumPhase, f, dt);
                        v = Mathf.Sin(_drumPhase) * env + Noise() * Mathf.Exp(-t / 0.005f) * 0.35f;
                        break;
                    }
                    case DrumTom:
                    {
                        float f = _drumTo + (_drumFrom - _drumTo) * Mathf.Exp(-t / 0.06f);
                        _drumPhase = Advance(_drumPhase, f, dt);
                        v = Mathf.Sin(_drumPhase) * env;
                        break;
                    }
                    case DrumSnare:
                        v = (Noise() * 0.8f + Mathf.Sin(TwoPi * 185f * t) * 0.35f) * env;
                        break;
                    default:      // hats and cymbals: high-passed noise
                    {
                        float n = Noise();
                        v = (n - _noisePrev * 0.9f) * env;
                        _noisePrev = n;
                        if (_drumKind == DrumCymbal) v += Mathf.Sin(TwoPi * 3200f * t) * env * 0.15f;
                        break;
                    }
                }
                return v * _drumAmp;
            }

            private float Noise()
            {
                _noiseState = _noiseState * 1664525u + 1013904223u;
                return ((_noiseState >> 9) & 0x7FFF) / 16384f - 1f;
            }

            private static float Frequency(int note)
            {
                return 440f * Mathf.Pow(2f, (note - 69) / 12f);
            }

            public void Retune(int bend)
            {
                _pitch = Mathf.Pow(2f, bend / 49152f);
            }

            public void KeyOff()
            {
                if (_drum != 0) return;      // a drum's shape is its envelope
                _modEnv.KeyOff();
                _carEnv.KeyOff();
            }

            public float Step(float dt)
            {
                if (!Active) return 0f;
                if (_drum != 0) return StepDrum(dt);

                float modAmp = _modEnv.Step(dt);
                float carAmp = _carEnv.Step(dt);
                if (_carEnv.Done) { Active = false; return 0f; }

                float mod = Oscillator(_waveMod, _modPhase) * modAmp * _modLevel * _amp;
                if (_feedback != 0) mod += _prevMod * ((_feedback >> 1) & 0x07) * 0.03f;
                _prevMod = mod;

                _modPhase = Advance(_modPhase, _modFreq * _pitch, dt);
                _carPhase = Advance(_carPhase, _carFreq * _pitch, dt);

                float carrier = Oscillator(_waveCar, _carPhase + _modDepth * mod);
                float outv = carrier * carAmp * _carLevel * _amp;

                if (_additive) outv += mod * 0.5f;
                return outv;
            }

            private static float Advance(float phase, float freq, float dt)
            {
                if (freq > SampleRate * 0.45f) freq = SampleRate * 0.45f;
                phase += TwoPi * freq * dt;
                if (phase > TwoPi) phase -= TwoPi;
                return phase;
            }

            private const float TwoPi = 6.28318530718f;

            /// <summary>OPL2 waveforms 0-3: full, half, rectified, quarter.</summary>
            private static float Oscillator(int type, float phase)
            {
                float s = Mathf.Sin(phase);
                switch (type)
                {
                    case 1: return s > 0f ? s : 0f;
                    case 2: return s > 0f ? s : -s;
                    case 3:
                        float q = phase % TwoPi;
                        return q < 1.5707964f ? s : 0f;
                    default: return s;
                }
            }
        }

        /// <summary>
        /// One operator's envelope. Attack and decay follow the patch; the
        /// sustain level is the OPL's 3 dB-per-step attenuation and the release
        /// runs once the key goes up.
        /// </summary>
        private sealed class Envelope
        {
            private const int Attack = 0, Decay = 1, Sustain = 2, Release = 3, DoneStage = 4;

            private int _stage;
            private float _time;
            private float _attackTime, _decayTime, _releaseTime;
            private float _sustainAmp = 1f;
            private float _releaseFrom;
            public float Level { get; private set; }

            public bool Done { get { return _stage == DoneStage; } }

            public void Start(GmOp op, float attackScale)
            {
                _attackTime = Mathf.Max(0.001f, RateToSeconds(op.AttackRate) * attackScale);
                _decayTime = Mathf.Max(0.02f, RateToSeconds(op.DecayRate) * 1.5f);
                _releaseTime = Mathf.Max(0.01f, RateToSeconds(op.ReleaseRate) * 1.5f);
                _sustainAmp = Mathf.Pow(10f, -(op.SustainLevel * 3f) / 20f);
                _stage = Attack;
                _time = 0f;
                Level = 0f;
            }

            public void KeyOff()
            {
                if (_stage == DoneStage) return;
                _stage = Release;
                _time = 0f;
                _releaseFrom = Level;
            }

            public float Step(float dt)
            {
                _time += dt;
                switch (_stage)
                {
                    case Attack:
                        Level = Mathf.Clamp01(_time / _attackTime);
                        if (Level >= 1f) { _stage = Decay; _time = 0f; }
                        break;
                    case Decay:
                        Level = _sustainAmp + (1f - _sustainAmp) * Mathf.Exp(-_time / _decayTime);
                        if (Level <= _sustainAmp + 0.004f) { Level = _sustainAmp; _stage = Sustain; }
                        break;
                    case Sustain:
                        Level = _sustainAmp;
                        break;
                    case Release:
                        Level = _releaseFrom * Mathf.Exp(-_time / _releaseTime);
                        if (Level <= 0.0006f) { Level = 0f; _stage = DoneStage; }
                        break;
                }
                return Level;
            }

            /// <summary>OPL rate (0-15) to the time a full sweep takes.</summary>
            private static float RateToSeconds(int rate)
            {
                if (rate <= 0) return 30f;
                return 0.00024f * Mathf.Pow(2f, 15 - rate);
            }
        }

        // -------------------------------------------------------------- GENMIDI

        /// <summary>One OPL2 operator, exactly as the GENMIDI lump stores it.</summary>
        private sealed class GmOp
        {
            public int Tremolo;    // register 0x20: AM/VIB/EG/KSR/multiple
            public int Attack;     // register 0x60: attack rate | decay rate
            public int Sustain;    // register 0x80: sustain level | release rate
            public int Waveform;   // register 0xE0: waveform select
            public int Scale;      // register 0x40: key scale level
            public int Level;      // register 0x40: total level

            public float Multiple
            {
                get { int m = Tremolo & 0x0F; return m == 0 ? 0.5f : m; }
            }

            public int AttackRate { get { return (Attack >> 4) & 0x0F; } }
            public int DecayRate { get { return Attack & 0x0F; } }
            public int SustainLevel { get { return (Sustain >> 4) & 0x0F; } }
            public int ReleaseRate { get { return Sustain & 0x0F; } }
            public int Wave { get { return Waveform & 0x03; } }

            /// <summary>Total level in amplitude: 0.75 dB per step, 63 steps.</summary>
            public float LevelAmp
            {
                get { return Mathf.Pow(10f, -(Level & 0x3F) * 0.75f / 20f); }
            }
        }

        private sealed class GmVoice
        {
            public GmOp Mod = new GmOp();
            public GmOp Car = new GmOp();
            public int Feedback;
            public int BaseNoteOffset;
        }

        private sealed class GenInstrument
        {
            public int Flags;
            public int FineTuning;
            public int FixedNote;
            public GmVoice[] Voices = new GmVoice[2];
        }

        /// <summary>The GENMIDI lump: 128 melodic patches, then 47 drum patches.</summary>
        private sealed class GenMidi
        {
            public GenInstrument[] Melodic = new GenInstrument[128];
            public GenInstrument[] Percussion = new GenInstrument[47];

            public static GenMidi Load(byte[] data)
            {
                if (data == null || data.Length < 8)
                    throw new InvalidDataException("GENMIDI lump is missing or empty");

                var set = new GenMidi();
                int pos = 8;    // "#OPL_II#"

                for (int i = 0; i < 128; i++)
                    set.Melodic[i] = ReadInstrument(data, ref pos);
                for (int i = 0; i < 47; i++)
                    set.Percussion[i] = ReadInstrument(data, ref pos);
                return set;
            }

            private static GenInstrument ReadInstrument(byte[] d, ref int pos)
            {
                var instr = new GenInstrument
                {
                    Flags = d[pos] | (d[pos + 1] << 8),
                    FineTuning = d[pos + 2],
                    FixedNote = d[pos + 3],
                };
                pos += 4;

                for (int v = 0; v < 2; v++)
                {
                    var voice = new GmVoice
                    {
                        Mod = ReadOp(d, pos),
                        Feedback = d[pos + 6],
                        Car = ReadOp(d, pos + 7),
                        BaseNoteOffset = (short)(d[pos + 14] | (d[pos + 15] << 8)),
                    };
                    pos += 16;
                    instr.Voices[v] = voice;
                }
                return instr;
            }

            private static GmOp ReadOp(byte[] d, int pos)
            {
                return new GmOp
                {
                    Tremolo = d[pos],
                    Attack = d[pos + 1],
                    Sustain = d[pos + 2],
                    Waveform = d[pos + 3],
                    Scale = d[pos + 4],
                    Level = d[pos + 5],
                };
            }
        }

        // ----------------------------------------------------------------- MIDI

        private sealed class MidiEvent
        {
            public const byte NoteOn = 0, NoteOff = 1, Program = 2, Volume = 3, Bend = 4, AllNotesOff = 5;

            public double Tick;
            public int Order;
            public byte Kind;
            public int Channel;
            public int Key;
            public int Value;
            public double Time;
            public int Count = 1;
        }

        /// <summary>
        /// A MIDI file (format 0 or 1) flattened to one list of events in
        /// seconds: tempo changes are folded in, tracks merged.
        /// </summary>
        private sealed class MidiSong
        {
            public readonly List<MidiEvent> Events = new List<MidiEvent>();
            public double Length;
            public int Count;

            public static MidiSong Load(byte[] d)
            {
                if (d == null || d.Length < 14 || System.Text.Encoding.ASCII.GetString(d, 0, 4) != "MThd")
                    throw new InvalidDataException("Music lump is not a MIDI file");

                var r = new Reader(d);
                r.Pos = 4;
                r.U32();                       // header length
                int format = r.U16();
                int tracks = r.U16();
                int division = r.U16();
                if (division <= 0) throw new InvalidDataException("MIDI time division is 0");

                var raw = new List<MidiEvent>();
                var tempos = new List<KeyValuePair<double, double>>();
                int order = 0;

                for (int t = 0; t < tracks && !r.End; t++)
                {
                    if (r.Tag() != "MTrk") break;
                    int length = r.U32();
                    int end = r.Pos + length;

                    double tick = 0;
                    byte running = 0;

                    while (r.Pos < end)
                    {
                        tick += r.Vlq();
                        byte b = r.Peek();

                        if (b == 0xFF)
                        {
                            r.U8();
                            byte type = r.U8();
                            int len = r.Vlq();
                            if (type == 0x51 && len == 3)
                            {
                                int us = (r.Peek() << 16) | (r.Peek(1) << 8) | r.Peek(2);
                                tempos.Add(new KeyValuePair<double, double>(tick, us));
                            }
                            r.Skip(len);
                            if (type == 0x2F) break;
                            continue;
                        }

                        if (b == 0xF0 || b == 0xF7)
                        {
                            r.U8();
                            int len = r.Vlq();
                            r.Skip(len);
                            continue;
                        }

                        byte status;
                        if (b < 0x80) status = running;
                        else { status = r.U8(); running = status; }

                        int hi = status & 0xF0;
                        int channel = status & 0x0F;

                        switch (hi)
                        {
                            case 0x80:
                            case 0x90:
                            {
                                int key = r.U8();
                                int velocity = r.U8();
                                bool on = hi == 0x90 && velocity > 0;
                                raw.Add(new MidiEvent
                                {
                                    Tick = tick,
                                    Order = order++,
                                    Kind = on ? MidiEvent.NoteOn : MidiEvent.NoteOff,
                                    Channel = channel,
                                    Key = key,
                                    Value = velocity,
                                });
                                break;
                            }

                            case 0xA0:
                                r.Skip(2);
                                break;

                            case 0xB0:
                            {
                                int controller = r.U8();
                                int value = r.U8();
                                byte kind = 0xFF;
                                if (controller == 7) kind = MidiEvent.Volume;
                                else if (controller == 123 || controller == 120) kind = MidiEvent.AllNotesOff;
                                if (kind != 0xFF)
                                    raw.Add(new MidiEvent
                                    {
                                        Tick = tick, Order = order++, Kind = kind,
                                        Channel = channel, Key = value,
                                    });
                                break;
                            }

                            case 0xC0:
                                raw.Add(new MidiEvent
                                {
                                    Tick = tick, Order = order++, Kind = MidiEvent.Program,
                                    Channel = channel, Key = r.U8(),
                                });
                                break;

                            case 0xD0:
                                r.Skip(1);
                                break;

                            case 0xE0:
                            {
                                int lo = r.U8();
                                int hiBend = r.U8();
                                raw.Add(new MidiEvent
                                {
                                    Tick = tick, Order = order++, Kind = MidiEvent.Bend,
                                    Channel = channel, Key = (hiBend << 7) | lo,
                                });
                                break;
                            }

                            default:
                                r.Skip(2);
                                break;
                        }
                    }
                    r.Pos = end;
                }

                // Tempo map, then event times. Ties keep the original order, so
                // a program change stays before the note it belongs to.
                tempos.Sort((a, b) => a.Key.CompareTo(b.Key));
                raw.Sort((a, b) => a.Tick != b.Tick ? a.Tick.CompareTo(b.Tick) : a.Order.CompareTo(b.Order));

                int ti = 0;
                double curUs = 500000;
                double curTick = 0;
                double curTime = 0;

                var song = new MidiSong();
                foreach (var e in raw)
                {
                    while (ti < tempos.Count && tempos[ti].Key <= e.Tick)
                    {
                        curTime += (tempos[ti].Key - curTick) * curUs / division / 1e6;
                        curTick = tempos[ti].Key;
                        curUs = tempos[ti].Value;
                        ti++;
                    }
                    e.Time = curTime + (e.Tick - curTick) * curUs / division / 1e6;
                    song.Events.Add(e);
                    if (e.Time > song.Length) song.Length = e.Time;
                    song.Count++;
                }

                return song;
            }
        }

        private sealed class Reader
        {
            private readonly byte[] _d;
            public int Pos;

            public Reader(byte[] d) { _d = d; }
            public bool End { get { return Pos >= _d.Length; } }
            public byte U8() { return _d[Pos++]; }
            public byte Peek(int ahead = 0) { return _d[Pos + ahead]; }
            public int U16() { int v = (_d[Pos] << 8) | _d[Pos + 1]; Pos += 2; return v; }
            public int U32()
            {
                int v = (_d[Pos] << 24) | (_d[Pos + 1] << 16) | (_d[Pos + 2] << 8) | _d[Pos + 3];
                Pos += 4;
                return v;
            }
            public string Tag()
            {
                string s = System.Text.Encoding.ASCII.GetString(_d, Pos, 4);
                Pos += 4;
                return s;
            }
            public int Vlq()
            {
                int v = 0;
                while (true)
                {
                    byte b = _d[Pos++];
                    v = (v << 7) | (b & 0x7F);
                    if ((b & 0x80) == 0) return v;
                }
            }
            public void Skip(int n) { Pos += n; }
        }
    }
}
