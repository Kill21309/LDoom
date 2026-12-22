using System.Collections.Generic;

namespace DoomEtmr.Editor
{
    /// <summary>
    /// A monster the baker can turn into an animated billboard. Frame names are
    /// generated from the sprite prefix and the counts of the original state
    /// table: A.. walk, then attack, one pain frame, then the death frames,
    /// which are the only ones without a rotation suffix ("H0", not "H1").
    ///
    /// The counts match the Doom state table: a zombieman walks on A-D, fires
    /// from E and F, flinches on G and dies through H-K; an imp walks A-D, fires
    /// from E-G (the last frame is the fireball), flinches on H and dies I-M.
    /// </summary>
    public sealed class MonsterDef
    {
        public int Type;
        public string Prefix;

        /// <summary>
        /// Barrels are the one billboard whose frames carry no rotation: the
        /// WAD stores BAR1A0 and BAR1B0, so the usual "1" suffix would ask for
        /// lumps that do not exist.
        /// </summary>
        public bool NoRotation;
        public int Walk;
        public int Attack;
        public int Pain = 1;
        public int Death;

        /// <summary>Collision size in map units, from the original info.c.</summary>
        public float Radius = 20f;
        public float Height = 56f;

        private string[] _frames;
        private int[] _walk, _attack, _pain, _death;

        public string[] Frames
        {
            get
            {
                if (_frames == null) Build();
                return _frames;
            }
        }

        public int[] WalkFrames { get { FramesGet(); return _walk; } }
        public int[] AttackFrames { get { FramesGet(); return _attack; } }
        public int[] PainFrames { get { FramesGet(); return _pain; } }
        public int[] DeathFrames { get { FramesGet(); return _death; } }

        private void FramesGet() { if (_frames == null) Build(); }

        private void Build()
        {
            var frames = new List<string>();
            var walk = new List<int>();
            var attack = new List<int>();
            var pain = new List<int>();
            var death = new List<int>();

            char letter = 'A';
            for (int i = 0; i < Walk; i++) walk.Add(Add(frames, letter++, "1"));
            for (int i = 0; i < Attack; i++) attack.Add(Add(frames, letter++, "1"));
            for (int i = 0; i < Pain; i++) pain.Add(Add(frames, letter++, "1"));
            for (int i = 0; i < Death; i++) death.Add(Add(frames, letter++, "0"));

            _frames = frames.ToArray();
            _walk = walk.ToArray();
            _attack = attack.ToArray();
            _pain = pain.ToArray();
            _death = death.ToArray();
        }

        private int Add(List<string> frames, char letter, string rotation)
        {
            if (NoRotation) rotation = "0";
            frames.Add(Prefix + letter + rotation);
            return frames.Count;
        }
    }

    public static class MonsterCatalog
    {
        private static readonly Dictionary<int, MonsterDef> All = new Dictionary<int, MonsterDef>
        {
            // Death counts are the normal dying sequence only: SPOSM0 / CPOSO0
            // are the first XDeath (gib) frames and stand upright, so ending a
            // corpse on them leaves a standing body. SPOS H0-L0, CPOS H0-N0.
            { 3004, new MonsterDef { Type = 3004, Prefix = "POSS", Walk = 4, Attack = 2, Death = 5 } },
            { 9,    new MonsterDef { Type = 9,    Prefix = "SPOS", Walk = 4, Attack = 2, Death = 5 } },
            { 3001, new MonsterDef { Type = 3001, Prefix = "TROO", Walk = 4, Attack = 3, Death = 5 } },
            // 3002 is the demon (Pinky), not the chaingunner: SARG walks A-D,
            // bites on E-G, flinches on H and dies I-N. Freedoom keeps those
            // sprites; the chaingunner is type 65 and CPOS, which this WAD
            // happens not to ship.
            { 3002, new MonsterDef { Type = 3002, Prefix = "SARG", Walk = 4, Attack = 3, Death = 6, Radius = 30f } },
            { 65,   new MonsterDef { Type = 65,   Prefix = "CPOS", Walk = 4, Attack = 2, Death = 7 } },
            // 2035 is the explosive barrel: BAR1A0 lies there until a shot
            // takes its 20 health, BAR1B0 is the blast, and the script does the
            // 128-point, 128-unit damage and sets off the neighbouring barrels.
            // It has no attack or pain state, and no rotation suffix.
            { 2035, new MonsterDef { Type = 2035, Prefix = "BAR1", Walk = 1, Attack = 0, Pain = 0, Death = 1, Radius = 13f, Height = 42f, NoRotation = true } },
        };

        public static bool TryGet(int type, out MonsterDef def)
        {
            return All.TryGetValue(type, out def);
        }
    }
}