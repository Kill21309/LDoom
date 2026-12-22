using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using DoomEtmr.Runtime;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>
    /// Bakes the sprites the level's effects are drawn with: the puff a hitscan
    /// shot knocks off a wall, and the shells and blasts of the launcher, the
    /// plasma gun and the BFG.
    ///
    /// The frames are just textures and materials under Generated/, in the order
    /// the original's state tables play them. What happens when - how far a
    /// rocket flies, what it hits - stays in the script, and DoomEffects only
    /// walks the frames.
    /// </summary>
    public static class EffectBaker
    {
        // Frame lumps, in play order. Everything is a normal rotation-1 sprite
        // except the rocket, which the WAD only draws for a few of the eight
        // rotations; MISLA1 is the one that faces the player.

        /// <summary>Puff a bullet leaves on a wall: S_PUFF1..4.</summary>
        private static readonly string[] PuffFrames =
            { "PUFFA0", "PUFFB0", "PUFFC0", "PUFFD0" };

        /// <summary>The plasma bolt in flight: S_PLASBALL1..2.</summary>
        private static readonly string[] PlasmaBallFrames = { "PLSSA0", "PLSSB0" };

        /// <summary>Its burst: S_PLASEXP1..5, growing a frame at a time.</summary>
        private static readonly string[] PlasmaBurstFrames =
            { "PLSEA0", "PLSEB0", "PLSEC0", "PLSED0", "PLSEE0" };

        /// <summary>The rocket in flight; it has a single frame.</summary>
        private static readonly string[] RocketFrames = { "MISLA1" };

        /// <summary>Its explosion: MISLB0..D0, eight tics a frame.</summary>
        private static readonly string[] RocketBoomFrames = { "MISLB0", "MISLC0", "MISLD0" };

        /// <summary>The BFG's ball: BFGGA0..C0.</summary>
        private static readonly string[] BfgBallFrames = { "BFGGA0", "BFGGB0", "BFGGC0" };

        /// <summary>The imp's fireball in flight: BAL1A0..E0.</summary>
        private static readonly string[] ImpBallFrames =
            { "BAL1A0", "BAL1B0", "BAL1C0", "BAL1D0", "BAL1E0" };

        /// <summary>Its burst: BAL2A0..E0.</summary>
        private static readonly string[] ImpBoomFrames =
            { "BAL2A0", "BAL2B0", "BAL2C0", "BAL2D0", "BAL2E0" };

        /// <summary>The baked frames, waiting to be hung on a DoomEffects.</summary>
        public sealed class Baked
        {
            public Mesh Quad;
            public Material[] Puff;
            public Material[] PlasmaBall;
            public Material[] PlasmaBurst;
            public Material[] Rocket;
            public Material[] RocketBoom;
            public Material[] BfgBall;
            public Material[] BfgBoom;
            public Material[] ImpBall;
            public Material[] ImpBoom;
        }

        /// <summary>
        /// Bakes every effect sprite out of the WAD. Existing assets are reused,
        /// so this is safe to run with a bake in front of it.
        /// </summary>
        public static Baked Bake(DoomGraphics gfx, string wadKey, Shader shader)
        {
            if (shader == null)
                throw new System.InvalidOperationException(
                    "Shader '" + MapBaker.ShaderName + "' not found; run a map bake first");

            EnsureFolder(MapBaker.GeneratedRoot + "/Meshes");

            var result = new BakeResult();
            var baked = new Baked
            {
                Quad = MapBaker.CreateThingQuad(MapBaker.GeneratedRoot + "/Meshes/EffectQuad.asset"),
                Puff = Frames(gfx, wadKey, shader, PuffFrames, result, "Puff"),
                PlasmaBall = Frames(gfx, wadKey, shader, PlasmaBallFrames, result, "PlasmaBall"),
                PlasmaBurst = Frames(gfx, wadKey, shader, PlasmaBurstFrames, result, "PlasmaBurst"),
                Rocket = Frames(gfx, wadKey, shader, RocketFrames, result, "Rocket"),
                RocketBoom = Frames(gfx, wadKey, shader, RocketBoomFrames, result, "RocketBoom"),
                BfgBall = Frames(gfx, wadKey, shader, BfgBallFrames, result, "BfgBall"),
                ImpBall = Frames(gfx, wadKey, shader, ImpBallFrames, result, "ImpBall"),
                ImpBoom = Frames(gfx, wadKey, shader, ImpBoomFrames, result, "ImpBoom")
            };

            // The BFG's blast reuses the plasma burst rather than baking the
            // same five materials under a second name.
            baked.BfgBoom = baked.PlasmaBurst;

            AssetDatabase.SaveAssets();
            return baked;
        }

        /// <summary>
        /// Hands a baked set to the component the script calls into. The frames
        /// travel with the window prefab, so nothing has to be found at runtime.
        /// </summary>
        public static void Attach(DoomEffects target, Baked baked)
        {
            target.quad = baked.Quad;
            target.puff = baked.Puff;
            target.plasmaBall = baked.PlasmaBall;
            target.plasmaBurst = baked.PlasmaBurst;
            target.rocket = baked.Rocket;
            target.rocketBoom = baked.RocketBoom;
            target.bfgBall = baked.BfgBall;
            target.bfgBoom = baked.BfgBoom;
            target.impBall = baked.ImpBall;
            target.impBoom = baked.ImpBoom;
        }

        /// <summary>
        /// One animation's worth of materials. A frame the WAD does not have is
        /// skipped rather than leaving a null in the middle of the sequence,
        /// which would blank the sprite for that frame.
        /// </summary>
        private static Material[] Frames(
            DoomGraphics gfx, string wadKey, Shader shader,
            string[] names, BakeResult result, string what)
        {
            var list = new List<Material>(names.Length);
            foreach (var name in names)
            {
                if (!gfx.HasSprite(name)) continue;

                var tex = MapBaker.GetOrCreateSpriteTexture(gfx, wadKey, name, result);
                if (tex == null) continue;

                // Cutout, like the item billboards: the sprite's holes have to
                // be holes, and a crossed pair seen from behind has to show its
                // face rather than vanish.
                list.Add(MapBaker.GetOrCreateMaterial(shader, wadKey, name, tex, true, false, result));
            }

            if (list.Count == 0)
                Debug.LogWarning("[EffectBaker] no frames for " + what + " in " + wadKey);
            return list.ToArray();
        }

        private static void EnsureFolder(string assetPath)
        {
            if (AssetDatabase.IsValidFolder(assetPath)) return;
            string parent = System.IO.Path.GetDirectoryName(assetPath).Replace('\\', '/');
            string leaf = System.IO.Path.GetFileName(assetPath);
            if (!AssetDatabase.IsValidFolder(parent)) EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, leaf);
        }
    }
}