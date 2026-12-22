using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>
    /// The menu font: Latin and Cyrillic from a real typeface, one quad per
    /// glyph, baked once at build time.
    ///
    /// Doom's own status font (STCFN) has no Cyrillic, and its letters are
    /// pictures of a 1993 face, so the Russian UI cannot be laid out from it.
    /// The glyphs keep the shape the script already reads back for the runtime
    /// lists: "g&lt;code&gt;" is the bright copy, "d&lt;code&gt;" the dim one, the quad's
    /// centre carries the left offset of the ink, its scale the glyph size, and
    /// its z scale the pen advance (a 2D quad has no depth to lose).
    ///
    /// The atlas is rasterised from a Font asset, which the Editor builds from
    /// the OTF; nothing of Unity's font machinery ships in the bundle — only
    /// the textures and quads this writes.
    /// </summary>
    public static class VrFontBuilder
    {
        public const string FontAssetPath = "Assets/Doom/Fonts/Inter-Bold.otf";

        /// <summary>Raster height of the em box, in atlas pixels.</summary>
        private const int PixelSize = 32;

        /// <summary>Cap height of the baked glyphs in Doom's 320x200 units.</summary>
        public const float CapUnits = 10f;

        /// <summary>Drawn over the bar and the dim, under the cursor.</summary>
        private const int QueueMenu = 4021;

        /// <summary>Letter the cap height is measured on.</summary>
        private const char CapProbe = 'H';

        /// <summary>
        /// Bakes the font prefab and returns a one-line summary.
        ///
        /// Two alphabets live in the one prefab: the typeface above, drawn as
        /// "g&lt;code&gt;" and "d&lt;code&gt;", and Doom's own WAD font (STCFN, the
        /// pictures the game prints its messages with) as "w&lt;code&gt;" and
        /// "x&lt;code&gt;". English takes the second one: it is the face the
        /// original menus and messages are made of, and the Russian page cannot
        /// use it because the pictures have no Cyrillic.
        /// </summary>
        public static string Build(string textureFolder, string materialFolder,
                                   Shader shader, Mesh quad, string prefabPath,
                                   DoomGraphics gfx)
        {
            var font = AssetDatabase.LoadAssetAtPath<Font>(FontAssetPath);
            if (font == null)
                throw new InvalidOperationException(FontAssetPath + " is missing");
            if (shader == null) throw new InvalidOperationException("font shader is missing");
            if (quad == null) throw new InvalidOperationException("font quad mesh is missing");

            var codes = Charset();
            var chars = new char[codes.Length];
            for (int i = 0; i < codes.Length; i++) chars[i] = (char)codes[i];

            font.RequestCharactersInTexture(new string(chars), PixelSize, FontStyle.Normal);

            int atlasWidth, atlasHeight;
            var atlas = ReadAtlas(font, out atlasWidth, out atlasHeight);

            CharacterInfo probe;
            float capPixels = 0f;
            if (font.GetCharacterInfo(CapProbe, out probe, PixelSize))
                capPixels = probe.maxY - probe.minY;
            if (capPixels < 1f) capPixels = PixelSize * 0.7f;
            float scale = CapUnits / capPixels;

            // Two passes on purpose. Creating an asset makes Unity reimport and
            // rebuild the dynamic font atlas, which drops every character the
            // font has already handed out: the second GetCharacterInfo then says
            // "no such character" for the rest of the set. So the whole set is
            // measured and cut out in memory first, and only then written.
            var glyphs = new List<Glyph>();
            foreach (int code in codes)
            {
                CharacterInfo ci;
                if (!font.GetCharacterInfo((char)code, out ci, PixelSize)) continue;

                float width = (ci.maxX - ci.minX) * scale;
                float height = (ci.maxY - ci.minY) * scale;
                var glyph = new Glyph
                {
                    Code = code,
                    Advance = ci.advance * scale,
                    Width = width,
                    Height = height,
                    Left = ci.minX * scale,
                    // The line's top is the cap line: a diacritic (Й, Ё) sits a
                    // little above it, which is why the offset may go negative.
                    Dy = (capPixels - ci.maxY) * scale,
                };
                if (code != ' ' && width >= 0.2f && height >= 0.2f)
                {
                    glyph.Texture = Crop(atlas, atlasWidth, atlasHeight, ci);
                }
                glyphs.Add(glyph);
            }

            var root = new GameObject("DoomVrFont");
            int baked = 0;
            int advances = 0;
            try
            {
                foreach (var glyph in glyphs)
                {
                    if (glyph.Texture == null)
                    {
                        foreach (var variant in new[] { "g", "d" })
                        {
                            var empty = new GameObject(variant + glyph.Code);
                            empty.transform.SetParent(root.transform, false);
                            empty.transform.localScale =
                                new Vector3(0f, 0f, glyph.Advance * VrHudBuilder.Px);
                        }
                        advances++;
                        continue;
                    }

                    string name = "F" + glyph.Code;
                    HudBuilder.ImportTexture(glyph.Texture, name, textureFolder);
                    glyph.Texture = null;

                    // Anti-aliased text wants a filter; the WAD sprites keep the
                    // pixel edges they were drawn with.
                    var asset = AssetDatabase.LoadAssetAtPath<Texture2D>(
                        textureFolder + "/" + name + ".asset");
                    if (asset != null)
                    {
                        asset.filterMode = FilterMode.Bilinear;
                        asset.wrapMode = TextureWrapMode.Clamp;
                        EditorUtility.SetDirty(asset);
                    }

                    foreach (var variant in new[] { "g", "d" })
                    {
                        bool dim = variant == "d";
                        var mat = MaterialFor(shader, name, textureFolder, materialFolder, dim);
                        if (mat == null) continue;

                        var go = new GameObject(variant + glyph.Code);
                        go.transform.SetParent(root.transform, false);
                        go.transform.localPosition = new Vector3(
                            (glyph.Left + glyph.Width * 0.5f) * VrHudBuilder.Px,
                            -(glyph.Dy + glyph.Height * 0.5f) * VrHudBuilder.Px,
                            0f);
                        go.transform.localScale = new Vector3(
                            glyph.Width * VrHudBuilder.Px,
                            glyph.Height * VrHudBuilder.Px,
                            glyph.Advance * VrHudBuilder.Px);
                        go.AddComponent<MeshFilter>().sharedMesh = quad;

                        var renderer = go.AddComponent<MeshRenderer>();
                        renderer.sharedMaterial = mat;
                        renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                        renderer.receiveShadows = false;
                        renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
                        renderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
                    }
                    baked++;
                }

                int wad = AddWadGlyphs(root, gfx, shader, textureFolder, materialFolder, quad);

                var prefab = PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
                if (prefab == null) throw new InvalidOperationException("Failed to save " + prefabPath);
                return prefabPath + " (" + baked + " glyphs, " + advances + " advances, " +
                       wad + " WAD glyphs)";
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        /// <summary>
        /// Doom's own font from the WAD (STCFN033..STCFN095) as menu quads.
        ///
        /// The pictures are cut to the ink but keep the line box: every glyph in
        /// Freedoom is seven rows tall with the ink already in its place, so the
        /// cap line is the picture's top edge and the pen advances by the
        /// picture's width, exactly as the original menu draws its text. The
        /// seven rows are scaled up to the typeface's cap height so a page does
        /// not change its layout when the language changes.
        /// </summary>
        private static int AddWadGlyphs(GameObject root, DoomGraphics gfx, Shader shader,
                                        string textureFolder, string materialFolder, Mesh quad)
        {
            if (gfx == null) return 0;
            var probe = gfx.GetPatch("STCFN072");        // 'H', the cap line
            if (probe == null || probe.Height <= 0 || probe.Width <= 0) return 0;
            float scale = CapUnits / probe.Height;

            int baked = 0;
            for (int code = 33; code <= 95; code++)
            {
                string lump = "STCFN" + code.ToString("000");
                var pic = gfx.GetPatch(lump);
                if (pic == null || pic.Width <= 0 || pic.Height <= 0) continue;

                var source = gfx.GetGraphic(lump);
                if (source == null) continue;

                string name = "FONTW" + code.ToString("000");
                HudBuilder.ImportTexture(source, name, textureFolder);

                // A WAD picture keeps the pixel edges it was drawn with, so the
                // font is scaled with Point rather than smoothed.
                var asset = AssetDatabase.LoadAssetAtPath<Texture2D>(
                    textureFolder + "/" + name + ".asset");
                if (asset != null)
                {
                    asset.filterMode = FilterMode.Point;
                    asset.wrapMode = TextureWrapMode.Clamp;
                    EditorUtility.SetDirty(asset);
                }

                float width = pic.Width * scale;
                float height = pic.Height * scale;
                foreach (var variant in new[] { "w", "x" })
                {
                    bool dim = variant == "x";
                    var mat = MaterialFor(shader, name, textureFolder, materialFolder, dim);
                    if (mat == null) continue;

                    var go = new GameObject(variant + code);
                    go.transform.SetParent(root.transform, false);
                    go.transform.localPosition = new Vector3(
                        width * 0.5f * VrHudBuilder.Px, -height * 0.5f * VrHudBuilder.Px, 0f);
                    go.transform.localScale = new Vector3(
                        width * VrHudBuilder.Px, height * VrHudBuilder.Px,
                        width * VrHudBuilder.Px);
                    go.AddComponent<MeshFilter>().sharedMesh = quad;

                    var renderer = go.AddComponent<MeshRenderer>();
                    renderer.sharedMaterial = mat;
                    renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    renderer.receiveShadows = false;
                    renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
                    renderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
                }
                baked++;
            }

            // A space is four units wide and has no picture, as in the original.
            foreach (var variant in new[] { "w", "x" })
            {
                var empty = new GameObject(variant + 32);
                empty.transform.SetParent(root.transform, false);
                empty.transform.localScale =
                    new Vector3(0f, 0f, 4f * scale * VrHudBuilder.Px);
            }
            return baked;
        }

        /// <summary>One character as measured on the atlas, before it is written out.</summary>
        private sealed class Glyph
        {
            public int Code;
            public float Advance;
            public float Width;
            public float Height;
            public float Left;
            public float Dy;
            public Texture2D Texture;
        }

        /// <summary>
        /// One line of text as a white-on-transparent texture, for the places
        /// that want a picture of words rather than a quad per letter (the
        /// launcher panel). <paramref name="screenScale"/> converts the texture's
        /// pixels to Doom's 320x200 units, so the caller can keep the cap height
        /// the panel was laid out with.
        /// </summary>
        public static Texture2D Compose(string text, out float screenScale,
                                        float capUnits = 9f)
        {
            screenScale = 1f;
            if (string.IsNullOrEmpty(text)) text = " ";
            var font = AssetDatabase.LoadAssetAtPath<Font>(FontAssetPath);
            if (font == null)
                throw new InvalidOperationException(FontAssetPath + " is missing");

            // The probe keeps the line's top at the capital line even when the
            // string has no tall letters; the accents of Й and Ё rise above it.
            font.RequestCharactersInTexture(text + "HЙЁ", PixelSize, FontStyle.Normal);
            int atlasWidth, atlasHeight;
            var atlas = ReadAtlas(font, out atlasWidth, out atlasHeight);

            CharacterInfo cap, accent;
            font.GetCharacterInfo('H', out cap, PixelSize);
            float capPixels = cap.maxY - cap.minY;
            if (capPixels < 1f) capPixels = PixelSize * 0.7f;
            float ascent = capPixels;
            if (font.GetCharacterInfo('Й', out accent, PixelSize) && accent.maxY > ascent)
                ascent = accent.maxY;
            screenScale = capUnits / capPixels;

            // Measure first: every advance, the deepest descender, the widest ink.
            var glyphs = new List<Measure>();
            float pen = 0f;
            float lowest = 0f;
            foreach (char ch in text)
            {
                CharacterInfo ci;
                if (!font.GetCharacterInfo(ch, out ci, PixelSize))
                {
                    font.GetCharacterInfo(' ', out ci, PixelSize);
                }
                glyphs.Add(new Measure { Info = ci, Pen = pen });
                pen += ci.advance;
                if (ci.minY < lowest) lowest = ci.minY;
            }

            int width = Mathf.Max(1, Mathf.CeilToInt(pen));
            int height = Mathf.Max(1, Mathf.CeilToInt(ascent - lowest));
            var pixels = new Color32[width * height];

            foreach (var m in glyphs)
            {
                var ci = m.Info;
                if (ci.maxX - ci.minX < 0.01f || ci.maxY - ci.minY < 0.01f) continue;

                int glyphWidth = Mathf.RoundToInt(ci.maxX - ci.minX);
                int glyphHeight = Mathf.RoundToInt(ci.maxY - ci.minY);
                if (glyphWidth <= 0 || glyphHeight <= 0) continue;

                int glyphLeft = Mathf.RoundToInt(m.Pen + ci.minX);
                int glyphBottom = Mathf.RoundToInt(ci.minY - lowest);
                for (int iy = 0; iy < glyphHeight; iy++)
                {
                    int dstY = glyphBottom + iy;
                    if (dstY < 0 || dstY >= height) continue;
                    float v = (iy + 0.5f) / glyphHeight;
                    for (int ix = 0; ix < glyphWidth; ix++)
                    {
                        int dstX = glyphLeft + ix;
                        if (dstX < 0 || dstX >= width) continue;
                        float u = (ix + 0.5f) / glyphWidth;
                        int px = Mathf.Clamp(Mathf.RoundToInt(
                            AtlasU(ci, u, v) * atlasWidth), 0, atlasWidth - 1);
                        int py = Mathf.Clamp(Mathf.RoundToInt(
                            AtlasV(ci, u, v) * atlasHeight), 0, atlasHeight - 1);
                        byte a = atlas[py * atlasWidth + px].a;
                        if (a == 0) continue;
                        int dst = dstY * width + dstX;
                        if (pixels[dst].a < a) pixels[dst] = new Color32(255, 255, 255, a);
                    }
                }
            }

            var texture = new Texture2D(width, height, TextureFormat.RGBA32, false, true)
            {
                name = "text",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                anisoLevel = 0,
            };
            texture.SetPixels32(pixels);
            texture.Apply(false, false);
            return texture;
        }

        /// <summary>A character and where the pen was when it was drawn.</summary>
        private struct Measure
        {
            public CharacterInfo Info;
            public float Pen;
        }

        /// <summary>ASCII, Cyrillic and the punctuation the Russian strings use.</summary>
        private static int[] Charset()
        {
            var codes = new List<int>();
            for (int c = 32; c <= 126; c++) codes.Add(c);
            codes.Add(0x401);                       // Ё
            for (int c = 0x410; c <= 0x44F; c++) codes.Add(c);   // А..Я, а..я
            codes.Add(0x451);                       // ё
            codes.Add(0x2014);                      // —
            codes.Add(0x2013);                      // –
            codes.Add(0x00AB);                      // «
            codes.Add(0x00BB);                      // »
            codes.Add(0x2026);                      // …
            return codes.ToArray();
        }

        /// <summary>
        /// The font atlas as RGBA pixels. A dynamic font's texture is alpha
        /// only and not readable, so it is blitted once into a texture that is.
        /// </summary>
        private static Color32[] ReadAtlas(Font font, out int width, out int height)
        {
            var source = font.material != null ? font.material.mainTexture : null;
            if (source == null) throw new InvalidOperationException("font atlas is missing");

            width = source.width;
            height = source.height;
            var render = RenderTexture.GetTemporary(width, height, 0,
                RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var previous = RenderTexture.active;
            try
            {
                Graphics.Blit(source, render);
                RenderTexture.active = render;

                var read = new Texture2D(width, height, TextureFormat.RGBA32, false, true);
                read.ReadPixels(new Rect(0f, 0f, width, height), 0, 0);
                read.Apply(false, false);
                var pixels = read.GetPixels32();
                UnityEngine.Object.DestroyImmediate(read);

                return pixels;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(render);
            }
        }

        /// <summary>
        /// One glyph cut out of the atlas, white with the atlas's coverage in the
        /// alpha channel. The rows keep the atlas order (both are bottom-up).
        /// </summary>
        /// <summary>
        /// One glyph cut out of the atlas.
        ///
        /// Unity's dynamic font atlas is not a plain grid of upright pictures:
        /// a glyph wider than it is tall is stored turned a quarter (a 'W' sits
        /// in a box 26 wide and 35 tall, though the letter itself is 35 by 26),
        /// and every glyph is stored row-reversed, because the face samples v
        /// the other way round. Taking the box's min/max corners and copying
        /// the rows straight therefore turned 'W' into a zigzag and 'М' into
        /// something like 'Ξ' -- the letters the phone showed wrong.
        ///
        /// So the four uv corners are used the way the text mesh uses them:
        /// uvBottomLeft belongs at the glyph's bottom left whatever the atlas
        /// orientation is, and the pixel for any point of the letter is the
        /// bilinear mix of the corners. That undoes both the turn and the row
        /// reversal without a special case.
        /// </summary>
        private static Texture2D Crop(Color32[] atlas, int atlasWidth, int atlasHeight,
                                      CharacterInfo ci)
        {
            int width = Mathf.RoundToInt(ci.maxX - ci.minX);
            int height = Mathf.RoundToInt(ci.maxY - ci.minY);
            if (width <= 0 || height <= 0) return null;

            var texture = new Texture2D(width, height, TextureFormat.RGBA32, false, true)
            {
                name = "glyph",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                anisoLevel = 0,
            };
            var pixels = new Color32[width * height];
            for (int y = 0; y < height; y++)
            {
                // A character wider than it is tall is stored turned a quarter
                // in the atlas, but its four uv corners already describe that
                // turn, so no extra flip is wanted: flipping here turned W into
                // M and Ы into a malformed Р on the phone.
                float v = (y + 0.5f) / height;
                for (int x = 0; x < width; x++)
                {
                    float u = (x + 0.5f) / width;
                    int px = Mathf.Clamp(Mathf.RoundToInt(
                        AtlasU(ci, u, v) * atlasWidth), 0, atlasWidth - 1);
                    int py = Mathf.Clamp(Mathf.RoundToInt(
                        AtlasV(ci, u, v) * atlasHeight), 0, atlasHeight - 1);
                    pixels[y * width + x] =
                        new Color32(255, 255, 255, atlas[py * atlasWidth + px].a);
                }
            }
            texture.SetPixels32(pixels);
            texture.Apply(false, false);
            return texture;
        }

        /// <summary>
        /// Where a point of the letter (u across, v up, both 0..1) sits on the
        /// atlas, read off the four uv corners the text mesh pairs with the
        /// letter's own corners.
        /// </summary>
        private static float AtlasU(CharacterInfo ci, float u, float v)
        {
            return (1f - u) * (1f - v) * ci.uvBottomLeft.x +
                   u * (1f - v) * ci.uvBottomRight.x +
                   (1f - u) * v * ci.uvTopLeft.x +
                   u * v * ci.uvTopRight.x;
        }

        /// <summary>The v of a point of the letter, on the atlas.</summary>
        private static float AtlasV(CharacterInfo ci, float u, float v)
        {
            return (1f - u) * (1f - v) * ci.uvBottomLeft.y +
                   u * (1f - v) * ci.uvBottomRight.y +
                   (1f - u) * v * ci.uvTopLeft.y +
                   u * v * ci.uvTopRight.y;
        }

        /// <summary>A material for one glyph texture; the dim copy is the same quad darkened.</summary>
        private static Material MaterialFor(Shader shader, string textureName,
            string textureFolder, string materialFolder, bool dim)
        {
            string texturePath = textureFolder + "/" + textureName + ".asset";
            var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(texturePath);
            if (texture == null)
            {
                Debug.LogWarning("[VrFont] texture '" + texturePath + "' missing");
                return null;
            }

            string path = materialFolder + "/" + textureName + (dim ? "_dim" : "") + ".mat";
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (material == null)
            {
                material = new Material(shader) { name = textureName + (dim ? "_dim" : "") };
                AssetDatabase.CreateAsset(material, path);
            }

            float level = dim ? 0.62f : 1f;
            material.shader = shader;
            material.mainTexture = texture;
            material.color = new Color(level, level, level, 1f);
            material.renderQueue = QueueMenu;
            EditorUtility.SetDirty(material);
            return material;
        }
    }
}