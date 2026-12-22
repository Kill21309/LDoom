using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>
    /// Builds the status bar and first-person weapon for the VR build as plain
    /// quads, with no C# component on them.
    ///
    /// The window build draws these as UI driven by <c>DoomHud</c>, a C# class of
    /// this project. On the device the platform's player does not carry that
    /// class, so the component never runs and the bar shows no digits. Here every
    /// state a slot can be in is its own child quad, already textured and
    /// placed; the Lua script only switches children on and off. The picture is
    /// laid out on a virtual Doom screen (320x200 units, one metre wide) that the
    /// script hangs in front of the head.
    ///
    /// Textures are the ones <see cref="HudBuilder"/> already baked, so run
    /// Doom/Bake All before this. The prefab it writes, DoomVrHud, is read by
    /// nothing else.
    /// </summary>
    public static class VrHudBuilder
    {
        public const string HudName = "DoomVrHud";
        public const string MenuName = "DoomVrMenu";
        public const string FontName = "DoomVrFont";
        public const string ShaderName = "Doom/HudUnlit";

        /// <summary>Metres per unit of Doom's 320x200 screen.</summary>
        public const float Px = 1f / 320f;

        // The bar is the bottom 32 rows of the screen.
        private const float BarTop = 168f;

        // Layers, in metres toward the eye. The shader ignores depth, so these
        // only decide which quad is drawn over which.
        private const float ZWeapon = 0f;
        private const float ZFlash = -0.001f;
        private const float ZBar = -0.004f;
        private const float ZArms = -0.006f;
        private const float ZSlot = -0.008f;
        private const float ZSmall = -0.010f;
        private const float ZTint = -0.35f;

        // The same order as render queues. Transparent quads are sorted by the
        // distance of their centres from the camera, and a digit at the left
        // edge of the bar is farther than the bar's own centre, so the bar would
        // paint over it whatever the z offsets say. A queue per layer fixes the
        // order outright; within a layer nothing overlaps.
        private const int QueueWeapon = 4000;
        private const int QueueFlash = 4001;
        private const int QueueBar = 4002;
        private const int QueueArms = 4003;
        private const int QueueSlot = 4004;
        private const int QueueSmall = 4005;
        // The aiming reticle sits over the gun and its flash, under the tint
        // and the menus: a pain flash still covers the whole picture.
        private const int QueueCrosshair = 4006;
        private const int QueueTint = 4010;
        // The menu draws over the bar and the screen flashes. The title art
        // sits under the dim so the words still read over it.
        private const int QueueBackdrop = 4018;
        private const int QueueDim = 4019;
        // The gamepad notice's card sits over the dim and under its words.
        private const int QueueCard = 4020;
        private const int QueueMenu = 4021;
        private const int QueueCursor = 4022;

        // Menu layout in Doom's own screen units, as MenuBuilder lays it out.
        private const int MenuTitleTop = 8;
        private const int MenuItemLeft = 97;
        private const int MenuFirstItemTop = 64;
        private const int MenuItemSpacing = 16;
        private const int MenuCursorRightGap = 4;
        private const int MenuCursorTopNudge = 2;

        // The bar's wells, from the artwork (see HudBuilder): pixel rectangles
        // inside the 320x32 bar.
        private const int DigitWidth = 13;
        private const int DigitHeight = 16;
        private const int SmallDigitWidth = 4;
        private const int SmallDigitHeight = 6;
        private const int AmmoX = 5, AmmoY = 3;
        private const int HealthX = 50, HealthY = 3;
        private const int HealthPercentX = 89;
        private const int ArmorX = 274, ArmorY = 3;
        private const int FaceX = 147, FaceY = 2, FaceWidth = 24, FaceHeight = 29;
        private const int ArmsX = 188, ArmsY = 0, ArmsWidth = 38, ArmsHeight = 32;
        private static readonly int[] WeaponColumnX = { 193, 205, 217 };
        private const int WeaponRowTop = 5;
        private const int WeaponRowBottom = 17;
        private const int KeyX = 239, KeyTopY = 3, KeyStep = 10;
        private const int KeyWidth = 7, KeyCardHeight = 5, KeySkullHeight = 7;

        /// <summary>Idle faces: five health tiers, three frames each.</summary>
        public const int FaceFrames = 15;

        private sealed class Context
        {
            public Shader Shader;
            public Mesh Quad;
            public string TextureFolder;
            public string MaterialFolder;
            public readonly Dictionary<string, Material> Materials = new Dictionary<string, Material>();
        }

        [MenuItem("Doom/VR/Bake VR HUD", false, 30)]
        public static void BakeMenu()
        {
            Debug.Log("[VrHud] " + Build(HudBuilder.DefaultWadPath, HudBuilder.DefaultWadKey));
        }

        public static string Build(string wadPath, string wadKey)
        {
            if (!File.Exists(wadPath))
                throw new FileNotFoundException("WAD not found: " + wadPath);

            var shader = Shader.Find(ShaderName);
            if (shader == null)
                throw new InvalidOperationException(
                    "Shader '" + ShaderName + "' not found. Has Unity finished importing it?");

            var c = new Context
            {
                Shader = shader,
                Quad = Resources.GetBuiltinResource<Mesh>("Quad.fbx"),
                TextureFolder = MapBaker.GeneratedRoot + "/Hud/" + wadKey,
                MaterialFolder = MapBaker.GeneratedRoot + "/Hud/" + wadKey + "/Vr"
            };
            if (c.Quad == null) throw new InvalidOperationException("Built-in Quad mesh not found");
            if (!AssetDatabase.IsValidFolder(c.TextureFolder))
                throw new DirectoryNotFoundException(
                    c.TextureFolder + " missing. Run Doom/Bake All first.");
            EnsureFolder(c.MaterialFolder);

            var gfx = new DoomGraphics(new WadFile(wadPath));

            var root = new GameObject(HudName);
            try
            {
                BuildWeapons(c, gfx, root.transform);
                BuildCrosshair(c, root.transform);
                BuildBar(c, root.transform);
                BuildTint(c, root.transform);

                EnsureFolder(MapBaker.GeneratedRoot + "/App");
                string path = MapBaker.GeneratedRoot + "/App/" + HudName + ".prefab";
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, path);
                if (prefab == null) throw new InvalidOperationException("Failed to save " + path);
                string hud = path + " (" + root.GetComponentsInChildren<MeshRenderer>(true).Length + " quads)";
                // Two menu labels the original does not have: OPTIONS opens the
                // settings page and CUSTOM WAD the list of files in the app's
                // folder. The title art is the same picture the hub shows.
                HudBuilder.ImportTexture(DoomText.Compose(gfx, "OPTIONS"), "TXT_OPTIONS", c.TextureFolder);
                HudBuilder.ImportTexture(DoomText.Compose(gfx, "CUSTOM WAD"), "TXT_CUSTOM_WAD", c.TextureFolder);
                HudBuilder.ImportTexture(gfx.GetGraphic("TITLEPIC"), "TITLEPIC", c.TextureFolder);
                AssetDatabase.SaveAssets();
                string menu = BuildMenu(c);
                string font = BuildFont(c, gfx);
                AssetDatabase.SaveAssets();
                return hud + " | " + menu + " | " + font;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        // ------------------------------------------------------------ weapons

        /// <summary>
        /// One quad per weapon and one per muzzle flash, placed where the WAD
        /// puts the sprite on the 320x200 screen and dropped like the window
        /// build drops them. All off; the script shows the one in hand.
        /// </summary>
        private static void BuildWeapons(Context c, DoomGraphics gfx, Transform parent)
        {
            var layer = new GameObject("Weapons").transform;
            layer.SetParent(parent, false);

            foreach (int w in ThingCatalog.Weapons)
            {
                string idleName = ThingCatalog.WeaponIdle(w);
                string flashName = ThingCatalog.WeaponFlash(w);

                Vector4 idle = PlaceOf(gfx, idleName);
                Vector4 flash = PlaceOf(gfx, flashName);
                flash = HudBuilder.AlignFlash(flash, idle);

                var idleMat = Clip(MaterialFor(c, idleName, QueueWeapon));
                Quad(c, layer, "Weapon" + w, idleMat,
                     idle.x, idle.y + HudBuilder.WeaponDropRows, idle.z, idle.w, ZWeapon, false);

                // The firing frames sit beside the idle one, named Weapon<w>_<f>;
                // the script shows exactly one at a time and the idle frame is
                // Weapon<w> itself. A lump missing from the WAD is skipped.
                string[] frames = ThingCatalog.WeaponFrames(w);
                for (int f = 1; f < frames.Length; f++)
                {
                    Vector4 p = PlaceOf(gfx, frames[f]);
                    if (p.z <= 0f || p.w <= 0f) continue;
                    Quad(c, layer, "Weapon" + w + "_" + f,
                         Clip(MaterialFor(c, frames[f], QueueWeapon)),
                         p.x, p.y + HudBuilder.WeaponDropRows, p.z, p.w, ZWeapon, false);
                }

                if (!string.IsNullOrEmpty(flashName))
                    Quad(c, layer, "Flash" + w, Clip(MaterialFor(c, flashName, QueueFlash)),
                         flash.x, flash.y + HudBuilder.WeaponDropRows, flash.z, flash.w, ZFlash, false);
            }
        }

        /// <summary>
        /// Where the view draws a sprite: the WAD keeps its origin as left/top
        /// offsets into the 320x200 screen, the picture's own corner being at
        /// (1, 1). Returns (left edge, top edge, width, height).
        /// </summary>
        private static Vector4 PlaceOf(DoomGraphics gfx, string name)
        {
            if (string.IsNullOrEmpty(name)) return Vector4.zero;
            var pic = gfx.GetPatch(name);
            if (pic == null) return Vector4.zero;
            return new Vector4(1 - pic.LeftOffset, 1 - pic.TopOffset, pic.Width, pic.Height);
        }

        // ----------------------------------------------------------- crosshair

        /// <summary>Side of the reticle in Doom screen units.</summary>
        private const float CrosshairSize = 11f;

        /// <summary>
        /// The aiming reticle: four short arms and a centre dot on a small
        /// texture, as its own quad in the HUD. The script moves it over the
        /// virtual screen to where the aim line meets it — centre for the head,
        /// toward the palm when the gun in the hand aims — and hides it in 2D.
        /// </summary>
        private static void BuildCrosshair(Context c, Transform parent)
        {
            string path = c.TextureFolder + "/VrCrosshair.asset";
            var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (tex == null)
            {
                const int n = 11;
                var source = new Texture2D(n, n, TextureFormat.RGBA32, false);
                var pixels = new Color32[n * n];
                var clear = new Color32(255, 255, 255, 0);
                var ink = new Color32(255, 255, 255, 255);
                for (int i = 0; i < pixels.Length; i++) pixels[i] = clear;
                int mid = n / 2;
                for (int i = 0; i < n; i++)
                {
                    if (i <= mid - 2 || i >= mid + 2 || i == mid)
                    {
                        pixels[mid * n + i] = ink;   // horizontal arms and dot
                        pixels[i * n + mid] = ink;   // vertical arms
                    }
                }
                source.SetPixels32(pixels);
                source.Apply(false, false);
                tex = HudBuilder.ImportTexture(source, "VrCrosshair", c.TextureFolder);
            }
            var mat = MaterialFor(c, "VrCrosshair", QueueCrosshair);
            if (mat == null) return;
            mat.color = new Color(0.55f, 1f, 0.55f, 1f);
            EditorUtility.SetDirty(mat);
            Quad(c, parent, "Crosshair", mat,
                 160f - CrosshairSize * 0.5f, 100f - CrosshairSize * 0.5f,
                 CrosshairSize, CrosshairSize, ZWeapon, false);
        }

        // ---------------------------------------------------------------- bar

        private static void BuildBar(Context c, Transform parent)
        {
            Quad(c, parent, "Bar", MaterialFor(c, "STBAR", QueueBar), 0f, BarTop, 320f, 32f, ZBar, true);

            Digits(c, parent, "Ammo", AmmoX, AmmoY);
            Digits(c, parent, "Health", HealthX, HealthY);
            Digits(c, parent, "Armor", ArmorX, ArmorY);

            Quad(c, parent, "HealthPercent", MaterialFor(c, "STTPRCNT", QueueSlot),
                 HealthPercentX, BarTop + HealthY, DigitWidth, DigitHeight, ZSlot, true);

            // Every idle face, plus the dead one. The script shows one at a time.
            var face = new GameObject("Face").transform;
            face.SetParent(parent, false);
            for (int i = 0; i < FaceFrames; i++)
                Quad(c, face, "f" + i, MaterialFor(c, "STFST" + (i / 3) + (i % 3), QueueSlot),
                     FaceX, BarTop + FaceY, FaceWidth, FaceHeight, ZSlot, false);
            Quad(c, face, "dead", MaterialFor(c, "STFDEAD0", QueueSlot),
                 FaceX, BarTop + FaceY, FaceWidth, FaceHeight, ZSlot, false);

            Quad(c, parent, "Arms", MaterialFor(c, "STARMS", QueueArms),
                 ArmsX, BarTop + ArmsY, ArmsWidth, ArmsHeight, ZArms, true);

            // Weapon numbers 2..7 in the arms panel's grid. They start lit; the
            // script dims all but the weapon in hand.
            for (int i = 0; i < 6; i++)
            {
                int column = i % 3;
                int row = i / 3;
                Quad(c, parent, "W" + (i + 2), MaterialFor(c, "STGNUM" + (i + 2), QueueSmall),
                     WeaponColumnX[column], BarTop + (row == 0 ? WeaponRowTop : WeaponRowBottom),
                     SmallDigitWidth, SmallDigitHeight, ZSmall, true);
            }

            // Keys: a card and a skull per colour, in the box the bar paints.
            for (int i = 0; i < 3; i++)
            {
                float top = BarTop + KeyTopY + i * KeyStep;
                Quad(c, parent, "KeyCard" + i, MaterialFor(c, "STKEYS" + i, QueueSlot),
                     KeyX, top, KeyWidth, KeyCardHeight, ZSlot, false);
                Quad(c, parent, "KeySkull" + i, MaterialFor(c, "STKEYS" + (i + 3), QueueSlot),
                     KeyX, top, KeyWidth, KeySkullHeight, ZSlot, false);
            }
        }

        /// <summary>
        /// A three-slot number well. Each slot holds one quad per digit, named
        /// d0..d9, and the script shows the one that is needed.
        /// </summary>
        private static void Digits(Context c, Transform parent, string name, int x, int y)
        {
            for (int slot = 0; slot < 3; slot++)
            {
                var group = new GameObject(name + (slot + 1)).transform;
                group.SetParent(parent, false);
                for (int d = 0; d < 10; d++)
                    Quad(c, group, "d" + d, MaterialFor(c, "STTNUM" + d, QueueSlot),
                         x + slot * DigitWidth, BarTop + y, DigitWidth, DigitHeight, ZSlot, false);
            }
        }

        // --------------------------------------------------------------- tint

        /// <summary>
        /// The screen flash: a soft-edged frame held close to the eyes. Its
        /// colour and alpha are set from the script; off when the strength is 0.
        /// </summary>
        private static void BuildTint(Context c, Transform parent)
        {
            var mat = MaterialFor(c, "Tint", MapBaker.GeneratedRoot + "/Hud", QueueTint);
            if (mat == null) return;

            var go = new GameObject("Tint");
            go.transform.SetParent(parent, false);
            go.transform.localPosition = new Vector3(0f, 0f, ZTint);
            // Big enough to cover the view from a third of a metre in front of
            // the eyes whatever the field of view is.
            go.transform.localScale = new Vector3(1.8f, 1.8f, 1f);
            go.AddComponent<MeshFilter>().sharedMesh = c.Quad;
            var r = go.AddComponent<MeshRenderer>();
            Configure(r, mat);
            go.SetActive(false);
        }


        // --------------------------------------------------------------- menu

        /// <summary>
        /// The menu as quads: a dim over the view, and three pages (the title
        /// page, the pause list, the level list) each with its items and one
        /// skull cursor per item. The script shows a page, lights the chosen
        /// item and the cursor beside it. Pictures are the ones MenuBuilder
        /// already baked.
        /// </summary>
        private static string BuildMenu(Context c)
        {
            var root = new GameObject(MenuName);
            try
            {
                var panel = new GameObject("Panel").transform;
                panel.SetParent(root.transform, false);

                // A dim, big enough to cover the view whatever the field of view.
                var dim = DimMaterial(c);
                Quad(c, panel, "Dim", dim, -480f, -300f, 1280f, 800f, 0f, true);

                NoticeChrome(c, panel);

                var main = Page(panel, "Main");
                // The title page wears the game's own title art behind the
                // words, the same TITLEPIC the hub puts on its wall. It replaces
                // M_DOOM, which the picture already carries.
                MenuBackdrop(c, main);
                MenuItems(c, main,
                    new[] { "M_NEWG", "TXT_OPTIONS", "TXT_CUSTOM_WAD", "M_RDTHIS", "M_QUITG" });

                var pause = Page(panel, "Pause");
                MenuItems(c, pause,
                    new[] { "TXT_RESUME", "M_NEWG", "TXT_OPTIONS", "TXT_CUSTOM_WAD", "TXT_SAVE_GAME", "TXT_LOAD_GAME", "M_RDTHIS", "M_QUITG" });

                var levels = Page(panel, "Levels");
                MenuTitle(c, levels, "M_EPISOD");
                MenuItems(c, levels, new[] { "TXT_FREEDOOM_E1M1", "TXT_TEST_MAP" });

                string path = MapBaker.GeneratedRoot + "/App/" + MenuName + ".prefab";
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, path);
                if (prefab == null) throw new InvalidOperationException("Failed to save " + path);
                return path + " (" + root.GetComponentsInChildren<MeshRenderer>(true).Length + " quads)";
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        private static Transform Page(Transform parent, string name)
        {
            var page = new GameObject(name).transform;
            page.SetParent(parent, false);
            return page;
        }

        /// <summary>
        /// The title picture behind the main page. It is four screens wide and
        /// tall so it covers the view from the menu's distance; the 8:5 aspect
        /// is kept, so the art is magnified rather than stretched. Lua shrinks
        /// it to one screen in the 2D mode, where the menu sits on the panel.
        /// </summary>
        private static void MenuBackdrop(Context c, Transform page)
        {
            var mat = MaterialFor(c, "TITLEPIC", QueueBackdrop);
            if (mat == null || mat.mainTexture == null) return;
            Quad(c, page, "Backdrop", mat, -480f, -300f, 1280f, 800f, 0f, true);
        }

        private static void MenuTitle(Context c, Transform page, string texture)
        {
            var mat = MaterialFor(c, texture, QueueMenu);
            if (mat == null || mat.mainTexture == null) return;
            float w = mat.mainTexture.width;
            float h = mat.mainTexture.height;
            Quad(c, page, "Title", mat, 160f - w * 0.5f, MenuTitleTop, w, h, 0f, true);
        }

        /// <summary>One left-aligned item per picture, each with its own cursor.</summary>
        private static void MenuItems(Context c, Transform page, string[] textures)
        {
            var cursor = MaterialFor(c, "M_SKULL1", QueueCursor);
            for (int i = 0; i < textures.Length; i++)
            {
                var mat = MaterialFor(c, textures[i], QueueMenu);
                if (mat == null || mat.mainTexture == null) continue;

                float w = mat.mainTexture.width;
                float h = mat.mainTexture.height;
                float top = MenuFirstItemTop + i * MenuItemSpacing;
                Quad(c, page, "Item" + i, mat, MenuItemLeft, top, w, h, 0f, true);

                if (cursor == null || cursor.mainTexture == null) continue;

                // The skull sits left of the words, centred on them vertically
                // because it is taller than a line of type.
                float cw = cursor.mainTexture.width;
                float ch = cursor.mainTexture.height;
                float cursorTop = top + h * 0.5f - ch * 0.5f - MenuCursorTopNudge;
                Quad(c, page, "Cursor" + i, cursor,
                     MenuItemLeft - MenuCursorRightGap - cw, cursorTop, cw, ch, 0f, false);
            }
        }

        /// <summary>A plain translucent black, drawn over everything the menu covers.</summary>
        private static Material DimMaterial(Context c)
        {
            return FlatMaterial(c, "MenuDim", new Color(0f, 0f, 0f, 0.45f), QueueDim);
        }

        /// <summary>A material with a colour and no texture: the menu's chrome.</summary>
        private static Material FlatMaterial(Context c, string name, Color color, int queue)
        {
            string path = c.MaterialFolder + "/" + name + ".mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat == null)
            {
                mat = new Material(c.Shader) { name = name };
                AssetDatabase.CreateAsset(mat, path);
            }
            mat.shader = c.Shader;
            // A material with no texture samples as fully transparent on the
            // device, so the flat colours get a real white picture to tint.
            mat.mainTexture = WhiteTexture(c);
            mat.color = color;
            mat.renderQueue = queue;
            EditorUtility.SetDirty(mat);
            return mat;
        }

        /// <summary>One white texture for every flat colour the menu paints.</summary>
        private static Texture2D WhiteTexture(Context c)
        {
            string path = c.TextureFolder + "/VrWhite.asset";
            var existing = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (existing != null) return existing;

            var source = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            var pixels = new Color32[16];
            for (int i = 0; i < pixels.Length; i++) pixels[i] = new Color32(255, 255, 255, 255);
            source.SetPixels32(pixels);
            source.Apply(false, false);
            source.name = "VrWhite";
            return HudBuilder.ImportTexture(source, "VrWhite", c.TextureFolder);
        }

        // The gamepad notice's card, in Doom's screen units. The script lays the
        // words out inside it: the title at 42, four lines from 72, the button
        // at 122. The card is wide enough for the WAD font's wide capitals,
        // which the English page is set in.
        private const float NoticeLeft = 34f;
        private const float NoticeTop = 34f;
        private const float NoticeWidth = 252f;
        private const float NoticeHeight = 112f;

        /// <summary>
        /// The gamepad notice as a page of its own: a dark card with a tan frame
        /// and a rule under the title, the same two colours the rest of the
        /// interface is made of. Hidden until the script shows the notice.
        /// </summary>
        private static void NoticeChrome(Context c, Transform panel)
        {
            var notice = new GameObject("Notice").transform;
            notice.SetParent(panel, false);

            var card = FlatMaterial(c, "MenuCard",
                new Color(0.04f, 0.035f, 0.03f, 0.88f), QueueCard);
            Quad(c, notice, "Card", card, NoticeLeft, NoticeTop,
                 NoticeWidth, NoticeHeight, 0f, true);

            var edge = FlatMaterial(c, "MenuEdge",
                new Color(0.74f, 0.58f, 0.24f, 0.95f), QueueCard);
            const float t = 3f;
            Quad(c, notice, "EdgeTop", edge, NoticeLeft, NoticeTop, NoticeWidth, t, 0f, true);
            Quad(c, notice, "EdgeBottom", edge, NoticeLeft, NoticeTop + NoticeHeight - t,
                 NoticeWidth, t, 0f, true);
            Quad(c, notice, "EdgeLeft", edge, NoticeLeft, NoticeTop + t,
                 t, NoticeHeight - 2f * t, 0f, true);
            Quad(c, notice, "EdgeRight", edge, NoticeLeft + NoticeWidth - t, NoticeTop + t,
                 t, NoticeHeight - 2f * t, 0f, true);

            // The rule under the title, the same tan as the frame.
            Quad(c, notice, "Rule", edge, NoticeLeft + 28f, NoticeTop + 28f,
                 NoticeWidth - 56f, 1.5f, 0f, true);

            notice.gameObject.SetActive(false);
        }


        // --------------------------------------------------------------- font

        /// <summary>
        /// Doom's status font as one quad per character, for the lists the script
        /// writes at runtime (WAD files, map names), which cannot be baked ahead.
        /// Each glyph sits where DoomText.Compose would put it relative to the pen:
        /// the quad's centre carries the left offset, its scale the glyph's size,
        /// so the script can read both back and lay a line out by advancing the
        /// pen by each width. Glyphs run '!' (33) to '_' (95); a space is 4 units.
        /// </summary>
        private static string BuildFont(Context c, DoomGraphics gfx)
        {
            // Was Doom's own STCFN pictures, which have no Cyrillic and no lower
            // case. The Russian UI needs a real face; VrFontBuilder bakes it to
            // the same prefab shape, so the script reads it back unchanged (plus
            // the pen advance it now keeps in the quad's z scale). The same
            // prefab carries the WAD's own font for English.
            return VrFontBuilder.Build(
                c.TextureFolder, c.MaterialFolder, c.Shader, c.Quad,
                MapBaker.GeneratedRoot + "/App/" + FontName + ".prefab", gfx);
        }

        // ------------------------------------------------------------ helpers

        private static Material MaterialFor(Context c, string textureName, int queue)
        {
            return MaterialFor(c, textureName, c.TextureFolder, queue);
        }

        private static Material MaterialFor(
            Context c, string textureName, string textureFolder, int queue)
        {
            return MaterialFor(c, textureName, textureFolder, queue, 1f);
        }

        /// <summary>
        /// A material for one texture. <paramref name="level"/> below 1 darkens it:
        /// an item of a runtime list that is not the chosen one is drawn this way,
        /// which costs no work at runtime and leaves no per-object material behind.
        /// </summary>
        private static Material MaterialFor(
            Context c, string textureName, string textureFolder, int queue, float level)
        {
            if (string.IsNullOrEmpty(textureName)) return null;

            string key = textureFolder + "/" + textureName + (level < 1f ? "@dim" : "");
            if (c.Materials.TryGetValue(key, out var cached)) return cached;

            string texturePath = textureFolder + "/" + textureName + ".asset";
            var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(texturePath);
            if (tex == null)
            {
                Debug.LogWarning("[VrHud] texture '" + texturePath + "' missing; that slot stays empty");
                c.Materials[key] = null;
                return null;
            }

            string path = c.MaterialFolder + "/" + textureName + (level < 1f ? "_dim" : "") + ".mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat == null)
            {
                mat = new Material(c.Shader) { name = textureName + (level < 1f ? "_dim" : "") };
                AssetDatabase.CreateAsset(mat, path);
            }
            mat.shader = c.Shader;
            mat.mainTexture = tex;
            mat.color = new Color(level, level, level, 1f);
            mat.renderQueue = queue;
            EditorUtility.SetDirty(mat);

            c.Materials[key] = mat;
            return mat;
        }

        /// <summary>
        /// One quad on the virtual screen. x and top are the rectangle's left
        /// and top edge in Doom's screen units (top counted from the top row),
        /// w and h its size; z is how far toward the eye it sits.
        /// </summary>
        private static GameObject Quad(
            Context c, Transform parent, string name, Material mat,
            float x, float top, float w, float h, float z, bool active)
        {
            if (mat == null || w <= 0f || h <= 0f) return null;

            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = new Vector3(
                (x + w * 0.5f - 160f) * Px, (100f - (top + h * 0.5f)) * Px, z);
            go.transform.localScale = new Vector3(w * Px, h * Px, 1f);
            go.AddComponent<MeshFilter>().sharedMesh = c.Quad;
            Configure(go.AddComponent<MeshRenderer>(), mat);
            go.SetActive(active);
            return go;
        }

        /// <summary>
        /// Marks a material as one of the gun's: the shader drops its pixels
        /// below the world plane the script sets at the status bar's top edge.
        /// The bar and the menu keep their pixels.
        /// </summary>
        private static Material Clip(Material mat)
        {
            if (mat == null) return null;
            mat.SetFloat("_HudClip", 1f);
            EditorUtility.SetDirty(mat);
            return mat;
        }

        private static void Configure(MeshRenderer r, Material mat)
        {
            r.sharedMaterial = mat;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
            r.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            r.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
        }

        private static void EnsureFolder(string assetPath)
        {
            if (AssetDatabase.IsValidFolder(assetPath)) return;
            string parent = Path.GetDirectoryName(assetPath).Replace('\\', '/');
            string leaf = Path.GetFileName(assetPath);
            if (!AssetDatabase.IsValidFolder(parent)) EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, leaf);
        }
    }
}