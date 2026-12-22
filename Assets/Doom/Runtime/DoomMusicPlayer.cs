using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using UnityEngine;
using XLua;

namespace DoomEtmr.Runtime
{
    /// <summary>
    /// Music for a WAD that is only known at run time.
    ///
    /// The built-in levels play prefabs baked by MusicBaker, because the
    /// platform can only play files that travel inside the package. A WAD the
    /// player drops into the app folder has its music lump only in that file,
    /// so the track is made here: the lump (MIDI, or MUS as the original game
    /// stores it) is read out of the WAD, played through the same two-operator
    /// FM idea as the baker using the WAD's GENMIDI patches, and handed to
    /// Unity as an AudioClip.
    ///
    /// Rendering a few minutes of samples takes longer than a frame, so it runs
    /// on a worker thread; the component turns the finished samples into a clip
    /// on the main thread. Until then the game is silent, which is fine because
    /// the level opens behind a fade.
    ///
    /// Nothing here touches Unity from the worker thread.
    /// </summary>
    [LuaCallCSharp]
    public sealed class DoomMusicPlayer : MonoBehaviour
    {
        // 22050, like the baked tracks: at 11025 the top octave of every
        // custom-WAD track was simply missing.
        public const int SampleRate = 22050;
        public const float MaxSeconds = 150f;

        private const int MelodicVoices = 12;
        private const int DrumVoices = 6;
        private const float TailSeconds = 1.5f;
        private const float TwoPi = 6.28318530718f;
        private const float OutputGain = 0.6f;

        // sin() and exp() per sample per voice was most of the render time;
        // the wave is looked up instead and envelopes multiply by a constant
        // factor each sample, which is the same curve at a fraction of the cost.
        private static readonly float[] SineTable = BuildSineTable();

        private static float[] BuildSineTable()
        {
            var table = new float[4097];
            for (int i = 0; i <= 4096; i++) table[i] = (float)Math.Sin(TwoPi * i / 4096.0);
            return table;
        }

        private static float SineAt(float phase)
        {
            float x = phase * (4096f / TwoPi);
            int i = (int)x;
            float f = x - i;
            i &= 4095;
            return SineTable[i] + (SineTable[i + 1] - SineTable[i]) * f;
        }

        private AudioSource _source;
        private RenderJob _job;
        private AudioClip _clip;

        /// <summary>
        /// Renders <paramref name="lump"/> from <paramref name="wadPath"/> and
        /// returns its looping AudioSource. GENMIDI is looked for in the same
        /// WAD, then in <paramref name="baseWadPath"/>; without one a plain sine
        /// bank stands in. Throws if the lump is missing or is not music.
        /// </summary>
        public static AudioSource Play(string wadPath, string lump, string baseWadPath, float volume)
        {
            return Play(wadPath, lump, baseWadPath, volume, "fm");
        }

        /// <summary>
        /// As <see cref="Play(string,string,string,float)"/>, with the render
        /// engine picked by the settings: "soft" is the plain oscillator
        /// synth (no GENMIDI patches needed), anything else is the FM bank.
        /// </summary>
        public static AudioSource Play(string wadPath, string lump, string baseWadPath, float volume, string engine)
        {
            bool soft = engine == "soft";
            byte[] data = ReadLump(wadPath, lump);
            if (data == null) throw new InvalidDataException("no " + lump + " in " + wadPath);
            var song = Music.Load(data);

            byte[] gen = ReadLump(wadPath, "GENMIDI");
            if (gen == null && !string.IsNullOrEmpty(baseWadPath)) gen = ReadLump(baseWadPath, "GENMIDI");
            var patches = gen != null ? GenMidi.Load(gen) : GenMidi.Default();

            var go = new GameObject("DoomMidi:" + lump);
            var player = go.AddComponent<DoomMusicPlayer>();
            var source = go.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.loop = true;
            source.spatialBlend = 0f;      // music is not in the room
            source.volume = Mathf.Clamp01(volume);
            player._source = source;
            if (Application.isPlaying) UnityEngine.Object.DontDestroyOnLoad(go);

            player._job = new RenderJob(song, patches, soft);
            player._job.Start();
            Debug.Log(string.Format("[Music] {0}: {1} events, {2:0.0} s, rendering ({3})",
                lump, song.Events.Count, song.Length, soft ? "soft" : "fm"));
            return source;
        }

        /// <summary>
        /// Synchronous render at <see cref="SampleRate"/>, for the editor
        /// baker: samples for software-side WAV export with either engine.
        /// Throws if the lump is missing or is not music.
        /// </summary>
        public static float[] RenderLump(string wadPath, string lump, string baseWadPath, bool soft)
        {
            byte[] data = ReadLump(wadPath, lump);
            if (data == null) throw new InvalidDataException("no " + lump + " in " + wadPath);
            var song = Music.Load(data);
            byte[] gen = ReadLump(wadPath, "GENMIDI");
            if (gen == null && !string.IsNullOrEmpty(baseWadPath)) gen = ReadLump(baseWadPath, "GENMIDI");
            var patches = gen != null ? GenMidi.Load(gen) : GenMidi.Default();
            // The baker wants the whole track, not the runtime's 150 s cap.
            return Render(song, patches, soft, null, float.PositiveInfinity);
        }

        /// <summary>
        /// Finishes a render on the main thread. The harness lives outside Play
        /// Mode and has no Update, so it pumps the source by hand.
        /// </summary>
        public static void Pump(AudioSource source)
        {
            if (source == null) return;
            var player = source.GetComponent<DoomMusicPlayer>();
            if (player != null) player.PumpNow();
        }

        private void Update() { PumpNow(); }

        private void PumpNow()
        {
            var job = _job;
            if (job == null || !job.Done) return;
            _job = null;

            if (job.Samples == null)
            {
                Destroy(gameObject);
                return;
            }

            _clip = AudioClip.Create("DoomMidi", job.Samples.Length, 1, SampleRate, false);
            _clip.SetData(job.Samples, 0);
            if (_source != null)
            {
                _source.clip = _clip;
                _source.Play();
            }
            Debug.Log(string.Format("[Music] ready: {0:0.0} s", _clip.length));
        }

        private void OnDestroy()
        {
            if (_job != null)
            {
                _job.Cancel = true;
                _job = null;
            }
            if (_clip != null)
            {
                Destroy(_clip);
                _clip = null;
            }
        }

        // ------------------------------------------------------------ wad file

        private static byte[] ReadLump(string wadPath, string lump)
        {
            if (string.IsNullOrEmpty(wadPath) || string.IsNullOrEmpty(lump)) return null;
            try
            {
                using (var stream = new FileStream(wadPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var reader = new BinaryReader(stream))
                {
                    if (stream.Length < 12) return null;
                    string magic = new string(reader.ReadChars(4));
                    if (magic != "IWAD" && magic != "PWAD") return null;
                    int count = reader.ReadInt32();
                    int dir = reader.ReadInt32();
                    if (count <= 0 || dir <= 0 || dir + (long)count * 16 > stream.Length) return null;

                    byte[] found = null;
                    for (int i = 0; i < count; i++)
                    {
                        stream.Position = dir + i * 16L;
                        int offset = reader.ReadInt32();
                        int size = reader.ReadInt32();
                        string name = new string(reader.ReadChars(8)).TrimEnd('\0');
                        if (!string.Equals(name, lump, StringComparison.OrdinalIgnoreCase)) continue;
                        if (offset < 0 || size < 0 || offset + (long)size > stream.Length) continue;
                        stream.Position = offset;
                        found = reader.ReadBytes(size);
                    }
                    return found;
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Music] " + wadPath + ": " + e.Message);
                return null;
            }
        }

        // --------------------------------------------------------------- render

        private sealed class RenderJob
        {
            public volatile bool Done;
            public volatile bool Cancel;
            public float[] Samples;

            private readonly Music _song;
            private readonly GenMidi _patches;
            public readonly bool Soft;

            public RenderJob(Music song, GenMidi patches, bool soft)
            {
                _song = song;
                _patches = patches;
                Soft = soft;
            }

            public void Start()
            {
                var thread = new Thread(Run) { IsBackground = true, Name = "DoomMusic" };
                thread.Start();
            }

            private void Run()
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    Samples = Render(_song, _patches, Soft, this, MaxSeconds);
                }
                catch (Exception e)
                {
                    Samples = null;
                    Debug.LogWarning("[Music] render failed: " + e.Message);
                }
                clock.Stop();
                if (Samples != null)
                    Debug.Log(string.Format("[Music] rendered {0:0.0} s in {1} ms",
                        _song.Length, clock.ElapsedMilliseconds));
                Done = true;
            }
        }

        private static float[] Render(Music song, GenMidi patches, bool soft, RenderJob job, float maxSeconds)
        {
            double length = Math.Min(song.Length + TailSeconds, maxSeconds);
            int total = (int)(length * SampleRate);
            if (total < SampleRate) total = SampleRate;

            float dt = 1f / SampleRate;
            var notes = CollectNotes(song, total);
            int dropped;
            var raw = RenderNotes(song, notes, patches, soft, total, job, dt, out dropped);
            if (raw == null) return null;

            // The OPL2's half- and quarter-wave shapes are not symmetric, so a
            // bank of them carries a DC offset; the chip's output stage blocks
            // it, and so does this one-pole high-pass at about 17 Hz.
            float dcX1 = 0f, dcY1 = 0f;
            for (int i = 0; i < total; i++)
            {
                float mix = raw[i];
                float y = mix - dcX1 + 0.995f * dcY1;
                dcX1 = mix;
                dcY1 = y;
                raw[i] = y;
            }

            Balance(raw);

            float peak = 0f;
            for (int i = 0; i < raw.Length; i++)
            {
                float a = Math.Abs(raw[i]);
                if (a > peak) peak = a;
            }
            float gain = peak > 0.0001f ? 0.85f / peak : 0f;
            for (int i = 0; i < raw.Length; i++)
                raw[i] = (float)Math.Tanh(raw[i] * gain * 1.15f) * 0.92f * OutputGain;

            // Ten milliseconds at each end: the track loops and a hard cut clicks.
            int fade = Math.Min(SampleRate / 100, total / 2);
            for (int i = 0; i < fade; i++)
            {
                float k = i / (float)fade;
                raw[i] *= k;
                raw[total - 1 - i] *= k;
            }

            Debug.Log(string.Format("[Music] {0} notes, {1} stolen, {2} samples", notes.Count, dropped, total));
            return raw;
        }

        /// <summary>High-pass at 80 Hz: the OPL patches carry a heavy sub-bass.</summary>
        private static void Balance(float[] samples)
        {
            float rc = 1f / (2f * Mathf.PI * 80f);
            float dt = 1f / SampleRate;
            float a = rc / (rc + dt);
            float prevIn = 0f, prevOut = 0f;
            for (int i = 0; i < samples.Length; i++)
            {
                float x = samples[i];
                float y = a * (prevOut + x - prevIn);
                prevIn = x;
                prevOut = y;
                samples[i] = y;
            }
        }

        // -------------------------------------------------------------- notes

        private sealed class Note
        {
            public int Start, End;
            /// <summary>Where the key comes up, before the release tail is added to End.</summary>
            public int OffSample;
            public int Channel, Key, Velocity;
            public int Program = -1, Volume = 100, Bend;
            public int Event;
        }

        /// <summary>
        /// Every note with the sample range it sounds over: what the key-off
        /// says, plus the release tail — an OPL key-off is not the end of the
        /// sound. Notes a broken track never releases are capped.
        /// </summary>
        private static List<Note> CollectNotes(Music song, int total)
        {
            var notes = new List<Note>(4096);
            var channels = new Channel[16];
            var open = new List<Note>[16];
            for (int i = 0; i < 16; i++)
            {
                channels[i] = new Channel();
                open[i] = new List<Note>();
            }

            for (int ei = 0; ei < song.Events.Count; ei++)
            {
                var e = song.Events[ei];
                var ch = channels[e.Channel];
                switch (e.Kind)
                {
                    case MusicEvent.Program:
                        ch.Program = e.Key;
                        break;
                    case MusicEvent.Volume:
                        ch.Volume = e.Key;
                        break;
                    case MusicEvent.Bend:
                        ch.Bend = e.Key - 8192;
                        break;
                    case MusicEvent.AllOff:
                        for (int k = 0; k < open[e.Channel].Count; k++)
                        {
                            open[e.Channel][k].End = e.Sample;
                            open[e.Channel][k].OffSample = e.Sample;
                        }
                        open[e.Channel].Clear();
                        break;
                    case MusicEvent.NoteOff:
                    {
                        var list = open[e.Channel];
                        for (int k = list.Count - 1; k >= 0; k--)
                        {
                            if (list[k].Key != e.Key) continue;
                            list[k].End = e.Sample;
                            list[k].OffSample = e.Sample;
                            list.RemoveAt(k);
                            break;
                        }
                        break;
                    }
                    case MusicEvent.NoteOn:
                    {
                        var note = new Note
                        {
                            Start = e.Sample, End = total, OffSample = total, Event = ei,
                            Channel = e.Channel, Key = e.Key, Velocity = e.Value,
                            Program = ch.Program, Volume = ch.Volume, Bend = ch.Bend,
                        };
                        notes.Add(note);
                        open[e.Channel].Add(note);
                        break;
                    }
                }
            }

            int tail = SampleRate;      // a second of release
            for (int i = 0; i < notes.Count; i++)
            {
                var note = notes[i];
                if (note.End < total) note.End = Math.Min(total, note.End + tail);
                else note.End = Math.Min(total, note.Start + 15 * SampleRate);
            }
            return notes;
        }

        /// <summary>
        /// Applies the voice limits once, before anything is rendered: a MIDI
        /// channel is one OPL voice, so a new note replaces the channel's
        /// previous note, and the kit keeps a few voices of its own. Truncating
        /// the ends here is what makes a song cost only the notes it sounds.
        /// </summary>
        private static int ApplyLimits(List<Note> notes)
        {
            var active = new List<Note>(MelodicVoices + DrumVoices);
            int dropped = 0;

            for (int n = 0; n < notes.Count; n++)
            {
                var note = notes[n];
                for (int k = active.Count - 1; k >= 0; k--)
                    if (active[k].End <= note.Start) active.RemoveAt(k);

                if (note.Channel == 9)
                {
                    int drums = 0;
                    for (int k = 0; k < active.Count; k++)
                        if (active[k].Channel == 9) drums++;

                    while (drums >= DrumVoices)
                    {
                        int victim = -1;
                        for (int k = 0; k < active.Count; k++)
                        {
                            if (active[k].Channel != 9) continue;
                            if (victim < 0 || active[k].Start < active[victim].Start) victim = k;
                        }
                        if (victim < 0) break;
                        active[victim].End = note.Start;
                        active.RemoveAt(victim);
                        drums--;
                        dropped++;
                    }
                }
                else
                {
                    for (int k = active.Count - 1; k >= 0; k--)
                    {
                        if (active[k].Channel != note.Channel) continue;
                        if (active[k].Key == note.Key) continue;
                        active[k].End = note.Start;
                        active.RemoveAt(k);
                        dropped++;
                    }
                }

                active.Add(note);
            }
            return dropped;
        }

        /// <summary>
        /// Renders the notes, one over the lifetime it has left after the
        /// limits, into one mix.
        /// </summary>
        private static float[] RenderNotes(Music song, List<Note> notes, GenMidi patches, bool soft,
            int total, RenderJob job, float dt, out int dropped)
        {
            dropped = ApplyLimits(notes);
            var raw = new float[total];

            for (int n = 0; n < notes.Count; n++)
            {
                if ((n & 63) == 0 && job != null && job.Cancel) return null;

                var note = notes[n];
                if (note.Start >= total || note.End <= note.Start) continue;

                var voice = MakeVoice(note, patches, soft);
                if (voice != null) RenderVoice(song, note, voice, raw, dt);
            }
            return raw;
        }


        /// <summary>
        /// Adds one note to the mix for the range it sounds over. Bend of the
        /// note's own channel is applied where it falls.
        /// </summary>
        private static void RenderVoice(Music song, Note note, IMelodicVoice voice, float[] raw, float dt)
        {
            int i = note.Start;
            int end = Math.Min(note.End, raw.Length);
            int off = Math.Min(note.OffSample, end);
            int next = note.Event + 1;

            while (i < end)
            {
                while (next < song.Events.Count && song.Events[next].Sample <= i)
                {
                    var m = song.Events[next];
                    if (m.Channel == note.Channel && m.Kind == MusicEvent.Bend)
                        voice.Retune(m.Key - 8192);
                    next++;
                }

                // The release used to never happen: KeyOff existed but no
                // caller reached it, so every note rang at sustain level
                // until its tail sample and cut off hard.
                if (i >= off) voice.KeyOff();
                raw[i] += voice.Step(dt);
                if (!voice.Active) return;
                i++;
            }
        }

        private static IMelodicVoice MakeVoice(Note note, GenMidi patches, bool soft)
        {
            var ch = new Channel { Program = note.Program, Volume = note.Volume, Bend = note.Bend };
            if (note.Channel == 9)
            {
                var drum = new Voice();
                drum.StartDrum(note.Key, note.Velocity, ch);
                return drum;
            }

            if (soft)
            {
                var sv = new SoftVoice();
                sv.Start(note.Program, note.Key, note.Velocity, ch);
                return sv;
            }

            var instr = patches.Melodic[ch.Program & 0x7F];
            if (instr == null || instr.Voices == null || instr.Voices[0] == null) return null;
            var voice = new Voice();
            voice.Start(instr, note.Key, note.Velocity, ch, note.Channel, note.Key);
            return voice;
        }



        // ------------------------------------------------------------- channels

        private sealed class Channel
        {
            public int Program;
            public int Volume = 100;    // Doom starts a channel at 100
            public int Bend;
        }

        // --------------------------------------------------------------- voices

        /// <summary>One sounding note, whichever engine renders it.</summary>
        private interface IMelodicVoice
        {
            bool Active { get; }
            float Step(float dt);
            void Retune(int bend);
            void KeyOff();
        }

        private sealed class Voice : IMelodicVoice
        {
            public bool Active { get; set; }
            public int Channel;
            public int Key;
            public float StartedAt;

            private GmOp _mod, _car;
            private int _feedback;
            private float _modFreq, _carFreq;
            private float _pitch;
            private int _waveMod, _waveCar;
            private float _modDepth;
            private float _amp;
            private float _carLevel, _modLevel;
            private bool _additive;
            private float _modPhase, _carPhase, _prevMod;
            private readonly Envelope _modEnv = new Envelope();
            private readonly Envelope _carEnv = new Envelope();

            private const int DrumKick = 1, DrumSnare = 2, DrumTom = 3, DrumHat = 4, DrumCymbal = 5;
            private int _drum;
            private int _drumKind;
            private float _drumTime, _drumEnv, _drumAmp, _drumDecay;
            private float _drumFrom, _drumTo, _drumPhase, _noisePrev;
            private float _drumK, _drumFreq, _drumSweepK, _drumSweepTau;
            private float _noiseEnv, _noiseK, _snarePhase, _metalPhase;
            private uint _noiseState;

            public float Level()
            {
                if (!Active) return 0f;
                return _drum != 0 ? _drumEnv * _drumAmp : _carEnv.Level * _amp;
            }

            public void Start(GenInstrument instr, int note, int velocity, Channel ch, int channel, int key)
            {
                var patch = instr.Voices[0];

                Active = true;
                Channel = channel;
                Key = key;
                _mod = patch.Mod;
                _car = patch.Car;
                _feedback = patch.Feedback;

                _additive = (_feedback & 0x01) != 0;
                _waveMod = _mod.Wave;
                _waveCar = _car.Wave;
                _modLevel = _mod.LevelAmp;
                _carLevel = Mathf.Max(0.10f, _car.LevelAmp);
                _modDepth = 5f;
                _drum = 0;

                float vel = Mathf.Clamp01(velocity / 127f);
                float chan = Mathf.Clamp01(ch.Volume / 127f);
                _amp = 0.40f * Mathf.Pow(vel, 1.4f) * chan;
                _pitch = Mathf.Pow(2f, ch.Bend / 49152f);

                int played = note;
                if ((instr.Flags & 0x0001) == 0) played += patch.BaseNoteOffset;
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

                // One factor per sample, worked out once per hit.
                float dt = 1f / SampleRate;
                _drumK = (float)Math.Exp(-dt / _drumDecay);
                _drumFreq = _drumFrom;
                _drumSweepTau = _drumKind == DrumKick ? 0.04f : (_drumKind == DrumTom ? 0.06f : 0f);
                _drumSweepK = _drumSweepTau > 0f ? (float)Math.Exp(-dt / _drumSweepTau) : 0f;
                _noiseEnv = 1f;
                _noiseK = (float)Math.Exp(-dt / 0.005f);
                _snarePhase = 0f;
                _metalPhase = 0f;
            }

            private float StepDrum(float dt)
            {
                _drumTime += dt;
                _drumEnv *= _drumK;
                if (_drumEnv < 0.0015f) { _drumEnv = 0f; Active = false; return 0f; }

                float env = _drumEnv;
                float v;
                switch (_drumKind)
                {
                    case DrumKick:
                    {
                        _drumFreq = _drumTo + (_drumFreq - _drumTo) * _drumSweepK;
                        _drumPhase = Advance(_drumPhase, _drumFreq, dt);
                        v = SineAt(_drumPhase) * env;
                        v += Noise() * _noiseEnv * 0.35f;
                        _noiseEnv *= _noiseK;
                        break;
                    }
                    case DrumTom:
                    {
                        _drumFreq = _drumTo + (_drumFreq - _drumTo) * _drumSweepK;
                        _drumPhase = Advance(_drumPhase, _drumFreq, dt);
                        v = SineAt(_drumPhase) * env;
                        break;
                    }
                    case DrumSnare:
                        _snarePhase = Advance(_snarePhase, 185f, dt);
                        v = (Noise() * 0.8f + SineAt(_snarePhase) * 0.35f) * env;
                        break;
                    default:
                    {
                        float n = Noise();
                        v = (n - _noisePrev * 0.9f) * env;
                        _noisePrev = n;
                        if (_drumKind == DrumCymbal)
                        {
                            _metalPhase = Advance(_metalPhase, 3200f, dt);
                            v += SineAt(_metalPhase) * env * 0.15f;
                        }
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

            public static float Frequency(int note)
            {
                return 440f * Mathf.Pow(2f, (note - 69) / 12f);
            }

            public void Retune(int bend)
            {
                _pitch = Mathf.Pow(2f, bend / 49152f);
            }

            public void KeyOff()
            {
                if (_drum != 0) return;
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

            private static float Oscillator(int type, float phase)
            {
                float s = SineAt(phase);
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
        /// The second engine: plain oscillators with a per-category ADSR and
        /// a one-pole lowpass, no GENMIDI patches. Brighter and more legible
        /// than the FM bank on small speakers, at the cost of not sounding
        /// like an OPL chip at all. Drums are shared with the FM engine.
        /// </summary>
        private sealed class SoftVoice : IMelodicVoice
        {
            public bool Active { get; private set; }

            private const int WaveSaw = 0, WaveSquare = 1, WaveTriangle = 2, WaveSine = 3;
            private const int Att = 0, Dec = 1, Sus = 2, Rel = 3, Done = 4;

            private int _wave;
            private float _freq, _phase, _pitch = 1f, _amp, _lp, _lpK;
            private int _stage;
            private float _t, _aT, _dT, _brief, _sLvl, _decK, _relK, _env;

            public void Start(int program, int note, int velocity, Channel ch)
            {
                Active = true;
                float vel = Mathf.Clamp01(velocity / 127f);
                float chan = Mathf.Clamp01(ch.Volume / 127f);
                _amp = 0.30f * Mathf.Pow(vel, 1.3f) * chan;
                _freq = Voice.Frequency(note) * Mathf.Pow(2f, ch.Bend / 49152f);
                _pitch = Mathf.Pow(2f, ch.Bend / 49152f);

                // GM program groups of eight, each with its own wave, envelope
                // times (attack, decay to sustain, release) and brightness.
                float cutoff;
                switch ((program & 0x7F) >> 3)
                {
                    case 0: _wave = WaveTriangle; _aT = 0.005f; _dT = 0.25f; _sLvl = 0.55f; _brief = 0.35f; cutoff = 3500f; break;
                    case 1: _wave = WaveSquare;   _aT = 0.003f; _dT = 0.15f; _sLvl = 0.40f; _brief = 0.20f; cutoff = 3000f; break;
                    case 2: _wave = WaveSine;     _aT = 0.020f; _dT = 0.10f; _sLvl = 0.85f; _brief = 0.25f; cutoff = 2500f; break;
                    case 3: _wave = WaveSaw;      _aT = 0.004f; _dT = 0.20f; _sLvl = 0.50f; _brief = 0.30f; cutoff = 2800f; break;
                    case 4: _wave = WaveTriangle; _aT = 0.004f; _dT = 0.15f; _sLvl = 0.70f; _brief = 0.25f; cutoff = 1200f; break;
                    case 5: _wave = WaveSaw;      _aT = 0.080f; _dT = 0.20f; _sLvl = 0.80f; _brief = 0.40f; cutoff = 2200f; break;
                    case 6: _wave = WaveSaw;      _aT = 0.060f; _dT = 0.20f; _sLvl = 0.75f; _brief = 0.40f; cutoff = 2000f; break;
                    case 7: _wave = WaveSaw;      _aT = 0.030f; _dT = 0.15f; _sLvl = 0.80f; _brief = 0.30f; cutoff = 4200f; break;
                    case 8: _wave = WaveSquare;   _aT = 0.020f; _dT = 0.15f; _sLvl = 0.70f; _brief = 0.30f; cutoff = 2600f; break;
                    case 9: _wave = WaveSine;     _aT = 0.030f; _dT = 0.10f; _sLvl = 0.80f; _brief = 0.30f; cutoff = 2000f; break;
                    case 10: _wave = WaveSquare;  _aT = 0.005f; _dT = 0.10f; _sLvl = 0.70f; _brief = 0.20f; cutoff = 5000f; break;
                    case 11: _wave = WaveTriangle; _aT = 0.120f; _dT = 0.30f; _sLvl = 0.70f; _brief = 0.50f; cutoff = 1800f; break;
                    case 12: _wave = WaveSaw;     _aT = 0.010f; _dT = 0.20f; _sLvl = 0.60f; _brief = 0.30f; cutoff = 4500f; break;
                    case 14: _wave = WaveSquare;  _aT = 0.003f; _dT = 0.08f; _sLvl = 0.30f; _brief = 0.15f; cutoff = 3000f; break;
                    default: _wave = WaveTriangle; _aT = 0.010f; _dT = 0.20f; _sLvl = 0.60f; _brief = 0.30f; cutoff = 2400f; break;
                }

                float dt = 1f / SampleRate;
                _decK = (float)Math.Exp(-dt / Mathf.Max(0.02f, _dT));
                _relK = (float)Math.Exp(-dt / Mathf.Max(0.02f, _brief));
                _lpK = (float)Math.Exp(-dt * TwoPi * cutoff);
                _stage = Att;
                _t = 0f;
                _env = 0f;
                _lp = 0f;
                _phase = 0f;
            }

            public void Retune(int bend)
            {
                _pitch = Mathf.Pow(2f, bend / 49152f);
            }

            public void KeyOff()
            {
                if (_stage < Rel) { _stage = Rel; _t = 0f; }
            }

            public float Step(float dt)
            {
                if (!Active) return 0f;
                _t += dt;
                switch (_stage)
                {
                    case Att:
                        _env = Mathf.Clamp01(_t / _aT);
                        if (_env >= 1f) { _stage = Dec; _t = 0f; }
                        break;
                    case Dec:
                        _env = _sLvl + (_env - _sLvl) * _decK;
                        if (_env <= _sLvl + 0.004f) { _env = _sLvl; _stage = Sus; }
                        break;
                    case Sus:
                        _env = _sLvl;
                        break;
                    case Rel:
                        _env *= _relK;
                        if (_env <= 0.0006f) { _env = 0f; _stage = Done; Active = false; return 0f; }
                        break;
                }

                float f = _freq * _pitch;
                if (f > SampleRate * 0.45f) f = SampleRate * 0.45f;
                _phase += TwoPi * f * dt;
                if (_phase >= TwoPi) _phase -= TwoPi;
                float v;
                switch (_wave)
                {
                    case WaveSaw: v = 2f * (_phase / TwoPi) - 1f; break;
                    case WaveSquare: v = _phase < Mathf.PI ? 0.8f : -0.8f; break;
                    case WaveTriangle: v = _phase < Mathf.PI ? (_phase / Mathf.PI) * 2f - 1f : 3f - (_phase / Mathf.PI) * 2f; break;
                    default: v = SineAt(_phase); break;
                }
                _lp = v + (_lp - v) * _lpK;
                return _lp * _env * _amp;
            }
        }

        private sealed class Envelope
        {
            private const int Attack = 0, Decay = 1, Sustain = 2, Release = 3, DoneStage = 4;

            private int _stage;
            private float _time;
            private float _attackTime, _decayTime, _releaseTime;
            private float _decayK = 0.999f, _releaseK = 0.999f;
            private float _sustainAmp = 1f;
            public float Level { get; private set; }

            public bool Done { get { return _stage == DoneStage; } }

            public void Start(GmOp op, float attackScale)
            {
                _attackTime = Mathf.Max(0.001f, RateToSeconds(op.AttackRate) * attackScale);
                _decayTime = Mathf.Max(0.02f, RateToSeconds(op.DecayRate) * 1.5f);
                // OPL release at rate 0 sweeps for half a minute; past two
                // seconds the tail is below the mix and only costs samples.
                _releaseTime = Mathf.Clamp(RateToSeconds(op.ReleaseRate) * 1.5f, 0.01f, 1f);
                _sustainAmp = Mathf.Pow(10f, -(op.SustainLevel * 3f) / 20f);
                float dt = 1f / SampleRate;
                _decayK = (float)Math.Exp(-dt / _decayTime);
                _releaseK = (float)Math.Exp(-dt / _releaseTime);
                _stage = Attack;
                _time = 0f;
                Level = 0f;
            }

            public void KeyOff()
            {
                if (_stage == DoneStage) return;
                _stage = Release;
                _time = 0f;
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
                        Level = _sustainAmp + (Level - _sustainAmp) * _decayK;
                        if (Level <= _sustainAmp + 0.004f) { Level = _sustainAmp; _stage = Sustain; }
                        break;
                    case Sustain:
                        Level = _sustainAmp;
                        break;
                    case Release:
                        Level *= _releaseK;
                        if (Level <= 0.0006f) { Level = 0f; _stage = DoneStage; }
                        break;
                }
                return Level;
            }

            private static float RateToSeconds(int rate)
            {
                if (rate <= 0) return 30f;
                return 0.00024f * Mathf.Pow(2f, 15 - rate);
            }
        }

        // ------------------------------------------------------------- GENMIDI

        private sealed class GmOp
        {
            public int Tremolo;
            public int Attack;
            public int Sustain;
            public int Waveform;
            public int Scale;
            public int Level;

            public float Multiple
            {
                get { int m = Tremolo & 0x0F; return m == 0 ? 0.5f : m; }
            }

            public int AttackRate { get { return (Attack >> 4) & 0x0F; } }
            public int DecayRate { get { return Attack & 0x0F; } }
            public int SustainLevel { get { return (Sustain >> 4) & 0x0F; } }
            public int ReleaseRate { get { return Sustain & 0x0F; } }
            public int Wave { get { return Waveform & 0x03; } }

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

        private sealed class GenMidi
        {
            public GenInstrument[] Melodic = new GenInstrument[128];

            public static GenMidi Load(byte[] data)
            {
                if (data == null || data.Length < 0x400)
                    throw new InvalidDataException("GENMIDI lump is missing or empty");

                var set = new GenMidi();
                int pos = 8;    // "#OPL_II#"
                for (int i = 0; i < 128; i++)
                    set.Melodic[i] = ReadInstrument(data, ref pos);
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

            /// <summary>A plain sine bank, for a WAD that carries no GENMIDI.</summary>
            public static GenMidi Default()
            {
                var set = new GenMidi();
                for (int i = 0; i < 128; i++)
                {
                    var car = new GmOp { Tremolo = 0x21, Attack = 0xF3, Sustain = 0x26, Waveform = 0, Level = 0 };
                    var mod = new GmOp { Tremolo = 0x21, Attack = 0xF3, Sustain = 0x26, Waveform = 0, Level = 63 };
                    set.Melodic[i] = new GenInstrument
                    {
                        Flags = 1,
                        Voices = new[]
                        {
                            new GmVoice { Mod = mod, Car = car, Feedback = 0, BaseNoteOffset = 0 },
                            new GmVoice { Mod = mod, Car = car, Feedback = 0, BaseNoteOffset = 0 },
                        },
                    };
                }
                return set;
            }
        }

        // --------------------------------------------------------------- music

        private sealed class MusicEvent
        {
            public const byte NoteOn = 0, NoteOff = 1, Program = 2, Volume = 3, Bend = 4, AllOff = 5;

            public double Tick;
            public int Order;
            public int Sample;
            public byte Kind;
            public int Channel;
            public int Key;
            public int Value;
            public double Time;
        }

        private sealed class Music
        {
            public readonly List<MusicEvent> Events = new List<MusicEvent>();
            public double Length;

            public static Music Load(byte[] d)
            {
                if (d.Length >= 4 && d[0] == 'M' && d[1] == 'T' && d[2] == 'h' && d[3] == 'd')
                    return LoadMidi(d);
                if (d.Length >= 4 && d[0] == 'M' && d[1] == 'U' && d[2] == 'S' && d[3] == 0x1A)
                    return LoadMus(d);
                throw new InvalidDataException("the lump is neither MIDI nor MUS");
            }

            private static Music LoadMidi(byte[] d)
            {
                var r = new Reader(d) { Pos = 4 };
                r.U32();
                int format = r.U16();
                int tracks = r.U16();
                int division = r.U16();
                if (division <= 0) throw new InvalidDataException("MIDI time division is 0");

                var raw = new List<MusicEvent>();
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
                            r.Skip(r.Vlq());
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
                                raw.Add(new MusicEvent
                                {
                                    Tick = tick, Order = order++,
                                    Kind = on ? MusicEvent.NoteOn : MusicEvent.NoteOff,
                                    Channel = channel, Key = key, Value = velocity,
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
                                if (controller == 7) kind = MusicEvent.Volume;
                                else if (controller == 123 || controller == 120) kind = MusicEvent.AllOff;
                                if (kind != 0xFF)
                                    raw.Add(new MusicEvent { Tick = tick, Order = order++, Kind = kind, Channel = channel, Key = value });
                                break;
                            }
                            case 0xC0:
                                raw.Add(new MusicEvent { Tick = tick, Order = order++, Kind = MusicEvent.Program, Channel = channel, Key = r.U8() });
                                break;
                            case 0xD0:
                                r.Skip(1);
                                break;
                            case 0xE0:
                            {
                                int lo = r.U8();
                                int hiBend = r.U8();
                                raw.Add(new MusicEvent { Tick = tick, Order = order++, Kind = MusicEvent.Bend, Channel = channel, Key = (hiBend << 7) | lo });
                                break;
                            }
                            default:
                                r.Skip(2);
                                break;
                        }
                    }
                    r.Pos = end;
                }

                tempos.Sort((a, b) => a.Key.CompareTo(b.Key));
                raw.Sort((a, b) => a.Tick != b.Tick ? a.Tick.CompareTo(b.Tick) : a.Order.CompareTo(b.Order));

                int ti = 0;
                double curUs = 500000;
                double curTick = 0;
                double curTime = 0;

                var song = new Music();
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
                    e.Sample = (int)(e.Time * SampleRate);
                    song.Events.Add(e);
                    if (e.Time > song.Length) song.Length = e.Time;
                }
                return song;
            }

            /// <summary>
            /// A DMX MUS lump, the format the original game uses. Events are
            /// groups; a group ends on a byte with bit 7 set, then one time
            /// delay follows in 1/140 s. Channel 15 is percussion.
            /// </summary>
            private static Music LoadMus(byte[] d)
            {
                if (d.Length < 16) throw new InvalidDataException("MUS header is short");
                int scoreStart = d[6] | (d[7] << 8);
                if (scoreStart < 16 || scoreStart >= d.Length) throw new InvalidDataException("MUS score offset is bad");

                var song = new Music();
                var velocity = new int[16];
                for (int i = 0; i < 16; i++) velocity[i] = 127;

                int p = scoreStart;
                double time = 0;

                while (p < d.Length)
                {
                    bool groupEnd = false;
                    while (!groupEnd && p < d.Length)
                    {
                        int b = d[p++];
                        int type = (b & 0x70) >> 4;
                        int musChannel = b & 0x0F;
                        int channel = musChannel == 15 ? 9 : (musChannel == 9 ? 8 : musChannel);
                        groupEnd = (b & 0x80) != 0;

                        switch (type)
                        {
                            case 0:     // release note
                            {
                                int key = d[p++] & 0x7F;
                                song.Events.Add(new MusicEvent { Time = time, Kind = MusicEvent.NoteOff, Channel = channel, Key = key });
                                break;
                            }
                            case 1:     // play note
                            {
                                int key = d[p++];
                                if ((key & 0x80) != 0) velocity[musChannel] = d[p++] & 0x7F;
                                song.Events.Add(new MusicEvent { Time = time, Kind = MusicEvent.NoteOn, Channel = channel, Key = key & 0x7F, Value = velocity[musChannel] });
                                break;
                            }
                            case 2:     // pitch wheel, centred on 128
                            {
                                int bend = d[p++];
                                song.Events.Add(new MusicEvent { Time = time, Kind = MusicEvent.Bend, Channel = channel, Key = bend * 64 });
                                break;
                            }
                            case 3:     // system event (pan and the like)
                                p += 2;
                                break;
                            case 4:     // controller
                            {
                                int controller = d[p++];
                                int value = d[p++];
                                if (controller == 0)
                                    song.Events.Add(new MusicEvent { Time = time, Kind = MusicEvent.Program, Channel = channel, Key = value });
                                else if (controller == 3)
                                    song.Events.Add(new MusicEvent { Time = time, Kind = MusicEvent.Volume, Channel = channel, Key = value });
                                break;
                            }
                            default:    // score end
                                groupEnd = true;
                                p = d.Length;
                                break;
                        }
                    }

                    if (p >= d.Length) break;

                    int delay = 0, c;
                    do
                    {
                        c = d[p++];
                        delay = delay * 128 + (c & 0x7F);
                    }
                    while ((c & 0x80) != 0);
                    time += delay / 140.0;
                }

                for (int i = 0; i < song.Events.Count; i++)
                    song.Events[i].Sample = (int)(song.Events[i].Time * SampleRate);

                song.Length = time;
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

            public int U16()
            {
                int v = (_d[Pos] << 8) | _d[Pos + 1];
                Pos += 2;
                return v;
            }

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
