using System.Collections.Generic;
using UnityEngine;

namespace DoomEtmr.Runtime
{
    /// <summary>
    /// Draws what the weapons leave behind: the puff a hitscan shot knocks off a
    /// wall, and the shells the launcher, the plasma gun and the BFG throw.
    ///
    /// None of it has any rules of its own - the script decides what is fired,
    /// where it travels and what it hits - so this only makes the billboard,
    /// steps it through its frames and takes it away again. Keeping the
    /// gameplay out of here is what lets the script's aim drift without the
    /// picture changing with it.
    /// </summary>
    public sealed class DoomEffects : MonoBehaviour
    {
        /// <summary>Baked frames of each animation, in play order.</summary>
        public Mesh quad;
        public Material[] puff;
        public Material[] plasmaBall;
        public Material[] plasmaBurst;
        public Material[] rocket;
        public Material[] rocketBoom;
        public Material[] bfgBall;
        public Material[] bfgBoom;
        public Material[] impBall;
        public Material[] impBoom;

        /// <summary>The shells the script asks for, matching MISSILE_KIND in doom.lua.</summary>
        public const int KindRocket = 0;
        public const int KindPlasma = 1;
        public const int KindBfg = 2;
        public const int KindImp = 3;

        // Doom's state tables hold these for four tics a frame, except the
        // rocket's explosion, which holds each of its three for eight.
        private const float Tic = 1f / 35f;
        private const float PuffHold = 4f * Tic;
        private const float BallHold = 4f * Tic;
        private const float BurstHold = 4f * Tic;
        private const float BoomHold = 8f * Tic;

        // The BFG's blast has no sprite of its own in this WAD, so it plays the
        // plasma burst twice the size - which is the colour the original's
        // green flash is, unlike the launcher's fireball.
        private const float BfgBurstScale = 2f;

        /// <summary>One sprite in flight or playing out, and where it is in its frames.</summary>
        private sealed class Play
        {
            public GameObject Go;
            public Renderer Renderer;
            public Material[] Frames;
            public float Hold;
            public float Elapsed;
            public int Frame;
            public bool OneShot;
            public int Kind;
            /// <summary>One texture pixel in metres, with the shell's own size factor in it.</summary>
            public float Metres;
            /// <summary>The point the sprite is drawn around: where it hit, or where it is.</summary>
            public Vector3 At;
        }

        private readonly List<Play> _plays = new List<Play>();
        private readonly Dictionary<int, Play> _shells = new Dictionary<int, Play>();
        private int _nextId = 1;
        private Transform _root;

        /// <summary>
        /// Where the billboards are parented. The script hands over the level it
        /// has just loaded, so a puff dies with the map it was fired in.
        /// </summary>
        public void SetRoot(Transform root)
        {
            // Anything still playing belongs to the level that has just been
            // taken down, so it goes now rather than being left behind.
            foreach (var play in _plays)
                if (play.Go != null) Destroy(play.Go);

            _plays.Clear();
            _shells.Clear();
            _root = root;
        }

        /// <summary>A puff of dust where a shot met a wall.</summary>
        public void SpawnPuff(Vector3 at)
        {
            Spawn(puff, at, PuffHold, true, 1f, 0);
        }

        /// <summary>
        /// A shell on its way, and the handle the script moves it by. Zero means
        /// there was nothing to draw it with.
        /// </summary>
        public int Launch(int kind, Vector3 at)
        {
            Material[] frames;
            switch (kind)
            {
                case KindRocket: frames = rocket; break;
                case KindPlasma: frames = plasmaBall; break;
                case KindBfg: frames = bfgBall; break;
                case KindImp: frames = impBall; break;
                default: frames = bfgBall; break;
            }

            var play = Spawn(frames, at, BallHold, false, 1f, kind);
            if (play == null) return 0;

            int id = _nextId++;
            _shells[id] = play;
            return id;
        }

        public void MoveShell(int id, Vector3 to)
        {
            Play play;
            if (!_shells.TryGetValue(id, out play) || play.Go == null) return;
            play.At = to;
            ApplyFrame(play);
        }

        /// <summary>The shell met a wall: it goes, its explosion takes over there.</summary>
        public void BurstShell(int id, Vector3 at)
        {
            Play play;
            if (!_shells.TryGetValue(id, out play)) return;
            _shells.Remove(id);
            Remove(play);

            switch (play.Kind)
            {
                case KindRocket: Spawn(rocketBoom, at, BoomHold, true, 1f, play.Kind); break;
                case KindPlasma: Spawn(plasmaBurst, at, BurstHold, true, 1f, play.Kind); break;
                case KindBfg: Spawn(bfgBoom, at, BurstHold, true, BfgBurstScale, play.Kind); break;
                case KindImp: Spawn(impBoom, at, BurstHold, true, 1f, play.Kind); break;
                default: Spawn(bfgBoom, at, BurstHold, true, BfgBurstScale, play.Kind); break;
            }
        }

        /// <summary>The shell ran out of range without meeting anything.</summary>
        public void KillShell(int id)
        {
            Play play;
            if (!_shells.TryGetValue(id, out play)) return;
            _shells.Remove(id);
            Remove(play);
        }

        private Play Spawn(Material[] frames, Vector3 at, float hold, bool oneShot,
                           float scale, int kind)
        {
            if (quad == null || frames == null || frames.Length == 0) return null;

            // A sprite is one map unit a pixel, the same as the items on the
            // floor, so a 19x16 shell is about 60x50 cm.
            const float metresPerUnit = 1f / 32f;

            var go = new GameObject(oneShot ? "DoomBurst" : "DoomShell");
            // Plain world parenting: the window it is asked from is a canvas and
            // would scale the quads with it.
            go.transform.SetParent(_root, false);
            go.transform.rotation = Quaternion.identity;

            go.AddComponent<MeshFilter>().sharedMesh = quad;

            var renderer = go.AddComponent<MeshRenderer>();
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            renderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;

            var play = new Play
            {
                Go = go,
                Renderer = renderer,
                Frames = frames,
                Hold = hold,
                OneShot = oneShot,
                Kind = kind,
                Metres = metresPerUnit * scale,
                At = at
            };
            ApplyFrame(play);
            _plays.Add(play);
            return play;
        }

        /// <summary>
        /// Draws a play's current frame. Each frame carries its own size, so the
        /// billboard takes the texture's dimensions rather than a box chosen
        /// once: the puff grows as it plays, and a rocket's explosion is bigger
        /// than any frame of its shell.
        /// </summary>
        private void ApplyFrame(Play play)
        {
            var material = play.Frames[play.Frame];
            play.Renderer.sharedMaterial = material;

            var texture = material != null ? material.mainTexture : null;
            float width = (texture != null ? texture.width : 16) * play.Metres;
            float height = (texture != null ? texture.height : 16) * play.Metres;
            play.Go.transform.localScale = new Vector3(width, height, width);

            // The mesh stands on its origin, so half a sprite is taken off to
            // put the middle of the picture on the point that was hit.
            play.Go.transform.position = play.At + Vector3.down * (height * 0.5f);
        }

        private void Remove(Play play)
        {
            _plays.Remove(play);
            if (play.Go != null) Destroy(play.Go);
        }

        private void Update()
        {
            float dt = Time.deltaTime;

            for (int i = _plays.Count - 1; i >= 0; i--)
            {
                var play = _plays[i];
                if (play.Hold <= 0f || play.Frames == null || play.Frames.Length < 2) continue;

                play.Elapsed += dt;
                bool finished = false;
                while (play.Elapsed >= play.Hold)
                {
                    play.Elapsed -= play.Hold;
                    play.Frame++;
                    if (play.Frame < play.Frames.Length) continue;

                    if (play.OneShot)
                    {
                        // The last frame stays up for its own hold, then the
                        // sprite is gone, which is what the state table does
                        // when it runs off the end.
                        _plays.RemoveAt(i);
                        if (play.Go != null) Destroy(play.Go);
                        finished = true;
                        break;
                    }

                    play.Frame = 0;
                }

                if (finished || play.Renderer == null) continue;
                ApplyFrame(play);
            }
        }

        private void OnDisable()
        {
            // The level is going away; nothing here should outlive it.
            foreach (var play in _plays)
                if (play.Go != null) Destroy(play.Go);
            _plays.Clear();
            _shells.Clear();
            _root = null;
        }
    }
}