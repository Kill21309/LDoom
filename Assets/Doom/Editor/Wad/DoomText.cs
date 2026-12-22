using System;
using UnityEngine;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>
    /// Composes a line of Doom's status-bar font into a single texture.
    ///
    /// The font lives in the WAD as one picture per printable character
    /// ("STCFN033" for '!', through "STCFN095" for '_'), all uppercase. Laying
    /// them out at bake time means the menus need no font asset at runtime and
    /// look exactly like the original, which also keeps the bundle free of
    /// Unity's legacy font machinery.
    /// </summary>
    public static class DoomText
    {
        private const int FirstChar = 33;   // '!'
        private const int LastChar = 95;    // '_'
        private const int SpaceWidth = 4;

        /// <summary>Renders <paramref name="text"/> onto a transparent texture.</summary>
        public static Texture2D Compose(DoomGraphics gfx, string text)
        {
            if (string.IsNullOrEmpty(text)) text = " ";

            var pics = new DoomPicture[text.Length];
            int width = 0;
            int height = 1;

            for (int i = 0; i < text.Length; i++)
            {
                var pic = Glyph(gfx, text[i]);
                pics[i] = pic;
                if (pic == null) { width += SpaceWidth; continue; }

                width += pic.Width;
                if (pic.Height > height) height = pic.Height;
            }

            if (width < 1) width = 1;

            // Palette indices, -1 transparent, top-down like the pictures.
            var canvas = new int[width * height];
            for (int i = 0; i < canvas.Length; i++) canvas[i] = -1;

            int x = 0;
            for (int i = 0; i < text.Length; i++)
            {
                var pic = pics[i];
                if (pic == null) { x += SpaceWidth; continue; }

                int ox = x + pic.LeftOffset;
                for (int py = 0; py < pic.Height; py++)
                {
                    if (py >= height) break;
                    int row = py * pic.Width;
                    int dst = py * width;
                    for (int px = 0; px < pic.Width; px++)
                    {
                        int idx = pic.Indices[row + px];
                        if (idx < 0) continue;
                        int cx = ox + px;
                        if (cx < 0 || cx >= width) continue;
                        canvas[dst + cx] = idx;
                    }
                }
                x += pic.Width;
            }

            var pal = gfx.Palette.Main;
            var tex = new Texture2D(width, height, TextureFormat.RGBA32, false)
            {
                name = text,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                anisoLevel = 0
            };

            // Pictures run top-down; Unity textures run bottom-up.
            for (int y = 0; y < height; y++)
            {
                int src = y * width;
                int dst = height - 1 - y;
                for (int xx = 0; xx < width; xx++)
                {
                    int idx = canvas[src + xx];
                    var c = idx < 0 ? new Color32(0, 0, 0, 0) : pal[idx];
                    tex.SetPixel(xx, dst, c);
                }
            }

            tex.Apply(false, false);
            return tex;
        }

        private static DoomPicture Glyph(DoomGraphics gfx, char ch)
        {
            char c = char.ToUpperInvariant(ch);
            int code = c;
            if (code < FirstChar || code > LastChar) return null;
            return gfx.GetPatch("STCFN" + code.ToString("000"));
        }
    }
}
