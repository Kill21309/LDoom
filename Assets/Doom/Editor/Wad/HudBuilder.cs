using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using DoomEtmr.Runtime;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>
    /// Extracts Doom's status-bar graphics from a WAD and builds the DoomHud
    /// prefab: the bar itself, the three number wells, the face and the arms
    /// panel with its six weapon slots.
    ///
    /// The slot rectangles are measured against the bar's own 320x32 layout as
    /// the wells sit in the artwork, then written as normalised anchors. That
    /// way the whole bar scales as one piece whatever size the platform gives
    /// the window, instead of drifting apart at a fixed pixel size.
    ///
    /// WindowPrefabBuilder drops the resulting prefab into DoomWindow on top of
    /// the render target, so a map bake followed by "Doom/Bake HUD" is all the
    /// status bar needs.
    /// </summary>
    public static class HudBuilder
    {
        /// <summary>The WAD the rest of the pipeline bakes from.</summary>
        public const string DefaultWadPath = "DoomWads/freedoom-0.13.0/freedoom1.wad";
        public const string DefaultWadKey = "FREEDOOM1";

        // The status bar's own coordinate space, straight from STBAR.
        private const int BarWidth = 320;
        private const int BarHeight = 32;

        private const int DigitWidth = 13;
        private const int DigitHeight = 16;
        private const int SmallDigitWidth = 4;
        private const int SmallDigitHeight = 6;

        // Wells, as pixel rectangles inside the bar.
        private const int AmmoX = 5;
        private const int AmmoY = 3;
        private const int HealthX = 50;
        private const int HealthY = 3;
        private const int HealthPercentX = 89;
        private const int ArmorX = 274;
        private const int ArmorY = 3;
        private const int FaceX = 147;
        private const int FaceY = 2;
        private const int FaceWidth = 24;
        private const int FaceHeight = 29;
        private const int ArmsX = 188;
        private const int ArmsY = 0;
        private const int ArmsWidth = 38;
        private const int ArmsHeight = 32;

        // The six weapon slots are a 3x2 grid on the arms panel.
        private static readonly int[] WeaponColumnX = { 193, 205, 217 };
        private const int WeaponRowTop = 5;
        private const int WeaponRowBottom = 17;

        // The three key slots are the boxes the bar itself paints down the right
        // of the arms panel. The original puts them at ST_KEY0X/ST_KEY0Y and
        // then steps ten rows down per key, and Freedoom's STBAR draws its boxes
        // in exactly that place - a card lands in one, a skull over the same
        // top-left corner and simply hangs two rows lower.
        private const int KeyX = 239;
        private const int KeyTopY = 3;
        private const int KeyStep = 10;
        private const int KeyWidth = 7;
        private const int KeyCardHeight = 5;
        private const int KeySkullHeight = 7;

        /// <summary>
        /// Rows every first-person weapon is pushed down by. Freedoom draws its
        /// weapons much larger than the originals did, and at the WAD's own
        /// offset the pistol alone covers the lower half of the view. Dropping
        /// them keeps the barrel in the same relation to the status bar while
        /// giving the view back; the muzzle flash drops with its gun.
        /// </summary>
        internal const float WeaponDropRows = 26f;

        /// <summary>
        /// Rows a muzzle flash has to reach into its own weapon. In the WAD the
        /// flash is a small lump placed where the barrel would be if it replaced
        /// the whole gun, so on its own it floats clear above the slide.
        /// Anchoring its bottom edge this far into the gun puts it on the
        /// barrel, which is where the original's light appears.
        /// </summary>
        private const float FlashOverlapRows = 12f;

        /// <summary>Resolution of the generated edge-glow frame.</summary>
        private const int TintSize = 64;

        /// <summary>Idle frames per health tier: STFST00..02, STFST10..12, ...</summary>
        private const int FaceVariants = 3;

        /// <summary>
        /// The face lumps to bake: five health tiers from full down to nearly
        /// dead, three idle frames each. The original steps between the three
        /// about once a second, so without all of them the face is a still
        /// picture. STFDEAD0 is baked separately.
        /// </summary>
        private static string[] FaceFrameNames()
        {
            var names = new string[5 * FaceVariants];
            for (int tier = 0; tier < 5; tier++)
                for (int variant = 0; variant < FaceVariants; variant++)
                    names[tier * FaceVariants + variant] = "STFST" + tier + variant;
            return names;
        }

        public static string Build(string wadPath, string wadKey)
        {
            if (!File.Exists(wadPath))
                throw new FileNotFoundException("WAD not found: " + wadPath);

            var wad = new WadFile(wadPath);
            var gfx = new DoomGraphics(wad);

            string hudRoot = MapBaker.GeneratedRoot + "/Hud";
            string textureFolder = hudRoot + "/" + wadKey;
            EnsureFolder(MapBaker.GeneratedRoot);
            EnsureFolder(hudRoot);
            EnsureFolder(textureFolder);

            // Textures go in under asset editing to keep the import cost down,
            // but the prefab has to be saved afterwards: SaveAsPrefabAsset
            // cannot see assets that are still pending in that batch.
            Texture2D bar, arms, percent, dead;
            Texture2D[] bigDigits, smallDigits, faces;
            var weaponIdle = new Texture2D[9];
            var weaponFlash = new Texture2D[9];
            // Where the view draws each sprite: the WAD keeps it as left/top
            // offsets into Doom's 320x200 screen, and the flash needs them just
            // as much as the weapon does.
            var idlePlace = new Vector4[9];
            var flashPlace = new Vector4[9];
            // Every frame of the firing state, flattened: the WAD's frames have
            // their own offsets, so each one keeps its own placement.
            var weaponFrames = new List<Texture2D>();
            var weaponFramePlaces = new List<Vector4>();
            var weaponFrameStart = new int[9];
            var weaponFrameCount = new int[9];

            // Key icons: a card and a skull per colour, in blue/yellow/red order.
            var keyCards = new Texture2D[3];
            var keySkulls = new Texture2D[3];

            AssetDatabase.StartAssetEditing();
            try
            {
                bar = ImportGraphic(gfx, "STBAR", textureFolder);
                arms = ImportGraphic(gfx, "STARMS", textureFolder);
                percent = ImportGraphic(gfx, "STTPRCNT", textureFolder);
                dead = ImportGraphic(gfx, "STFDEAD0", textureFolder);

                bigDigits = new Texture2D[10];
                smallDigits = new Texture2D[10];
                for (int i = 0; i < 10; i++)
                {
                    bigDigits[i] = ImportGraphic(gfx, "STTNUM" + i, textureFolder);
                    smallDigits[i] = ImportGraphic(gfx, "STGNUM" + i, textureFolder);
                }

                var faceNames = FaceFrameNames();
                faces = new Texture2D[faceNames.Length];
                for (int i = 0; i < faceNames.Length; i++)
                    faces[i] = ImportGraphic(gfx, faceNames[i], textureFolder);

                // STKEYS0..2 are the cards, 3..5 the skulls, each trio running
                // blue, yellow, red - the same order the pickups report.
                for (int i = 0; i < 3; i++)
                {
                    keyCards[i] = ImportGraphic(gfx, "STKEYS" + i, textureFolder);
                    keySkulls[i] = ImportGraphic(gfx, "STKEYS" + (i + 3), textureFolder);
                }

                // First-person weapon frames, held above the bar. Slot 2 is the
                // pistol the player starts with; the rest arrive as pickups.
                foreach (int w in ThingCatalog.Weapons)
                {
                    weaponIdle[w] = ImportSprite(gfx, ThingCatalog.WeaponIdle(w), textureFolder, out idlePlace[w]);
                    weaponFlash[w] = ImportSprite(gfx, ThingCatalog.WeaponFlash(w), textureFolder, out flashPlace[w]);
                    flashPlace[w] = AlignFlash(flashPlace[w], idlePlace[w]);

                    // Frame 0 is the idle art already imported; the rest are
                    // the flash and recoil frames. A lump the WAD lacks is
                    // skipped and the schedule is clamped at runtime.
                    weaponFrameStart[w] = weaponFrames.Count;
                    if (weaponIdle[w] != null)
                    {
                        weaponFrames.Add(weaponIdle[w]);
                        weaponFramePlaces.Add(Dropped(idlePlace[w]));
                    }
                    string[] frames = ThingCatalog.WeaponFrames(w);
                    for (int f = 1; f < frames.Length; f++)
                    {
                        Vector4 place;
                        Texture2D tex = ImportSprite(gfx, frames[f], textureFolder, out place);
                        if (tex == null) continue;
                        weaponFrames.Add(tex);
                        weaponFramePlaces.Add(Dropped(place));
                    }
                    weaponFrameCount[w] = weaponFrames.Count - weaponFrameStart[w];
                }
            }
            finally
            {
                AssetDatabase.StopAssetEditing();
                AssetDatabase.SaveAssets();
            }

            if (bar == null) throw new InvalidOperationException("STBAR missing; not a status bar WAD?");
            if (arms == null) Debug.LogWarning("[HudBuilder] STARMS missing; the arms panel will be empty");

            // The effect sprites are baked with the HUD because the window is
            // the only object the script is handed at runtime: they ride in it
            // as a component, and the billboards that component makes belong to
            // the level rather than to the window.
            EffectBaker.Baked effects = null;
            var shader = Shader.Find(MapBaker.ShaderName);
            if (shader == null)
                Debug.LogWarning("[HudBuilder] shader " + MapBaker.ShaderName +
                                 " not found; bullets and shells will have no effect sprites");
            else
                effects = EffectBaker.Bake(gfx, wadKey, shader);

            return BuildPrefab(bar, arms, percent, dead, bigDigits, smallDigits, faces,
                               weaponIdle, weaponFlash, idlePlace, flashPlace,
                               weaponFrames.ToArray(), weaponFramePlaces.ToArray(),
                               weaponFrameStart, weaponFrameCount,
                               keyCards, keySkulls, ImportTint(), effects);
        }

        [MenuItem("Doom/Bake HUD", false, 20)]
        public static void BakeMenu()
        {
            string result = Build(DefaultWadPath, DefaultWadKey);
            EditorUtility.DisplayDialog("Doom", "HUD baked.\n" + result, "OK");
        }

        /// <summary>
        /// The whole pipeline in one step: every level the app ships, then the
        /// status bar that hangs off them, then the window that carries all of
        /// it. The level menu picks between them at runtime, so both are baked
        /// here rather than one replacing the other.
        /// </summary>
        [MenuItem("Doom/Bake All (FREEDOOM1 E1M1 + TEST MAP)", false, 19)]
        public static void BakeAllMenu()
        {
            var bake = MapBaker.Bake(DefaultWadPath, "E1M1");
            var test = TestMapBuilder.Bake();
            string hud = Build(DefaultWadPath, DefaultWadKey);
            string menu = MenuBuilder.Build(DefaultWadPath, DefaultWadKey);
            string app = WindowPrefabBuilder.BuildApp();

            var sb = new StringBuilder();
            sb.AppendLine("BAKE " + bake.MapName);
            sb.AppendLine("  objects    : " + bake.OwnerObjects + " (" + bake.MoverObjects + " movers)");
            sb.AppendLine("  submeshes  : " + bake.SubMeshes);
            sb.AppendLine("  triangles  : " + bake.Triangles);
            sb.AppendLine("  items      : " + bake.ThingCount);
            sb.AppendLine("  switches   : " + bake.SwitchWalls);
            sb.AppendLine("  actions    : " + bake.ActionLines);
            sb.AppendLine("BAKE " + test.MapName);
            sb.AppendLine("  objects    : " + test.OwnerObjects + " (" + test.MoverObjects + " movers)");
            sb.AppendLine("  triangles  : " + test.Triangles);
            sb.AppendLine("  items      : " + test.ThingCount);
            sb.AppendLine("  actions    : " + test.ActionLines);
            sb.AppendLine("  hud        : " + hud);
            sb.AppendLine("  menu       : " + menu);
            sb.AppendLine("  app        : " + app);

            Debug.Log(sb.ToString());
            EditorUtility.DisplayDialog("Doom", sb.ToString(), "OK");
        }

        // -------------------------------------------------------------- import

        /// <summary>
        /// Writes one graphic lump out as a texture asset. Re-baking reuses the
        /// asset in place so the prefabs referencing it keep their link.
        /// </summary>
        private static Texture2D ImportGraphic(DoomGraphics gfx, string name, string folder)
        {
            var source = gfx.GetGraphic(name);
            if (source == null)
            {
                Debug.LogWarning("[HudBuilder] graphic '" + name + "' not in this WAD");
                return null;
            }
            return ImportTexture(source, name, folder);
        }

        /// <summary>
        /// Writes one sprite lump out as a texture asset and reports where the
        /// view draws it. A first-person sprite is placed by the WAD's own
        /// left/top offsets, which are screen coordinates on Doom's 320x200
        /// screen with the picture's origin at (1, 1): the left edge lands at
        /// 1 - leftOffset and the top edge at 1 - topOffset. Keeping that is what
        /// puts a muzzle flash on the barrel instead of stretching it across the
        /// whole weapon.
        /// </summary>
        private static Texture2D ImportSprite(DoomGraphics gfx, string name, string folder, out Vector4 placement)
        {
            placement = Vector4.zero;
            if (string.IsNullOrEmpty(name)) return null;

            var pic = gfx.GetPatch(name);
            if (pic == null)
            {
                Debug.LogWarning("[HudBuilder] sprite '" + name + "' not in this WAD");
                return null;
            }

            placement = new Vector4(1 - pic.LeftOffset, 1 - pic.TopOffset, pic.Width, pic.Height);

            var source = gfx.GetSprite(name);
            if (source == null)
            {
                Debug.LogWarning("[HudBuilder] sprite '" + name + "' could not be decoded");
                return null;
            }
            return ImportTexture(source, name, folder);
        }

        /// <summary>
        /// Moves a muzzle flash so it sits on its weapon's barrel rather than
        /// floating above it. Both rectangles are (left edge, top edge, width,
        /// height) in Doom's 320x200 screen: the flash is centred horizontally
        /// on the gun and its bottom edge is pulled down until it overlaps the
        /// gun's top by <see cref="FlashOverlapRows"/> rows. A flash that
        /// already reaches into its weapon - the shotgun's does - is left where
        /// the WAD put it.
        /// </summary>
        internal static Vector4 AlignFlash(Vector4 flash, Vector4 gun)
        {
            if (flash.z <= 0f || flash.w <= 0f || gun.z <= 0f || gun.w <= 0f) return flash;

            flash.x = gun.x + (gun.z - flash.z) * 0.5f;

            float minTop = gun.y + FlashOverlapRows - flash.w;
            if (flash.y < minTop) flash.y = minTop;

            return flash;
        }

        /// <summary>
        /// The edge-glow frame the screen flashes are drawn with: clear through
        /// the middle and opaque at the border, so a colour over it reads as a
        /// glow round the view rather than a wash over the whole picture. Cut
        /// from a radial ramp, which is what makes the corners deepest.
        /// </summary>
        private static Texture2D BuildVignette()
        {
            var tex = new Texture2D(TintSize, TintSize, TextureFormat.RGBA32, false)
            {
                name = "Tint",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                anisoLevel = 0
            };

            for (int y = 0; y < TintSize; y++)
            {
                for (int x = 0; x < TintSize; x++)
                {
                    float u = (x + 0.5f) / TintSize * 2f - 1f;
                    float v = (y + 0.5f) / TintSize * 2f - 1f;
                    float r = Mathf.Sqrt(u * u + v * v) * 0.7071067f;   // 0 centre, 1 corner
                    float a = Mathf.Clamp01((r - 0.22f) / 0.62f);
                    tex.SetPixel(x, y, new Color(1f, 1f, 1f, a * a));
                }
            }

            tex.Apply(false, false);
            return tex;
        }

        /// <summary>
        /// Bakes the glow frame. It is WAD-independent, so it lives beside the
        /// per-WAD graphics rather than inside one of their folders.
        /// </summary>
        private static Texture2D ImportTint()
        {
            string folder = MapBaker.GeneratedRoot + "/Hud";
            EnsureFolder(MapBaker.GeneratedRoot);
            EnsureFolder(folder);
            return ImportTexture(BuildVignette(), "Tint", folder);
        }

        internal static Texture2D ImportTexture(Texture2D source, string name, string folder)
        {            string path = folder + "/" + name + ".asset";
            var pixels = source.GetPixels32();

            var existing = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (existing != null && existing.width == source.width && existing.height == source.height)
            {
                existing.SetPixels32(pixels);
                existing.Apply(false, false);
                EditorUtility.SetDirty(existing);
                UnityEngine.Object.DestroyImmediate(source);
                return existing;
            }

            if (existing != null) AssetDatabase.DeleteAsset(path);

            var tex = new Texture2D(source.width, source.height, TextureFormat.RGBA32, false)
            {
                name = name,
                filterMode = FilterMode.Point,      // keep the palette pixel edges
                wrapMode = TextureWrapMode.Clamp,
                anisoLevel = 0
            };
            tex.SetPixels32(pixels);
            tex.Apply(false, false);

            AssetDatabase.CreateAsset(tex, path);
            UnityEngine.Object.DestroyImmediate(source);
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        // -------------------------------------------------------------- prefab

        private static string BuildPrefab(
            Texture2D bar, Texture2D arms, Texture2D percent, Texture2D dead,
            Texture2D[] bigDigits, Texture2D[] smallDigits, Texture2D[] faces,
            Texture2D[] weaponIdle, Texture2D[] weaponFlash,
            Vector4[] idlePlace, Vector4[] flashPlace,
            Texture2D[] weaponFrames, Vector4[] weaponFramePlaces,
            int[] weaponFrameStart, int[] weaponFrameCount,
            Texture2D[] keyCards, Texture2D[] keySkulls, Texture2D tintTex,
            EffectBaker.Baked effects)
        {
            EnsureFolder(MapBaker.GeneratedRoot + "/App");
            string path = MapBaker.GeneratedRoot + "/App/DoomHud.prefab";

            var root = new GameObject("DoomHud", typeof(RectTransform));
            try
            {
                Stretch(root.GetComponent<RectTransform>());

                var hud = root.AddComponent<DoomHud>();
                hud.bigDigits = bigDigits;
                hud.percent = percent;
                hud.smallDigits = smallDigits;
                hud.faceDead = dead;
                hud.faceFrames = faces;
                hud.armsPanel = arms;
                hud.weaponIdle = weaponIdle;
                hud.weaponFlash = weaponFlash;
                hud.weaponFrames = weaponFrames;
                hud.weaponFramePlaces = weaponFramePlaces;
                hud.weaponFrameStart = weaponFrameStart;
                hud.weaponFrameCount = weaponFrameCount;
                hud.weaponImages = new RawImage[9];
                hud.weaponFlashImages = new RawImage[9];
                hud.keyCardTextures = keyCards;
                hud.keySkullTextures = keySkulls;
                hud.keyCards = new RawImage[3];
                hud.keySkulls = new RawImage[3];

                // The effect component the script calls to draw a puff or throw
                // a shell. It carries the baked frames, so a shot at runtime
                // needs no lookup.
                if (effects != null)
                {
                    var fx = root.AddComponent<DoomEffects>();
                    EffectBaker.Attach(fx, effects);
                }

                // Weapons first, inside a layer of their own: the layer is the
                // one RectTransform the running game moves to bob the gun, and
                // the status bar then draws over the weapon's base, the way it
                // covers the bottom of the view in the original. Each weapon
                // gets a second slot for its muzzle flash, created right after
                // the gun so the flash draws on top of it.
                var layerGo = new GameObject("Weapons", typeof(RectTransform));
                layerGo.transform.SetParent(root.transform, false);
                Stretch(layerGo.GetComponent<RectTransform>());
                hud.weaponLayer = layerGo.GetComponent<RectTransform>();

                for (int w = 1; w <= 8; w++)
                {
                    if (weaponIdle[w] == null) continue;
                    hud.weaponImages[w] = MakeWeaponSlot(layerGo.transform, "Weapon" + w, idlePlace[w]);
                    if (weaponFlash[w] != null)
                        hud.weaponFlashImages[w] = MakeWeaponSlot(layerGo.transform, "Flash" + w, flashPlace[w]);
                }

                var barGo = new GameObject("Bar", typeof(RectTransform));
                barGo.transform.SetParent(root.transform, false);
                var barRect = barGo.GetComponent<RectTransform>();
                // The bar is the bottom 32 of Doom's 200 screen rows.
                barRect.anchorMin = new Vector2(0f, 0f);
                barRect.anchorMax = new Vector2(1f, (float)BarHeight / 200f);
                barRect.offsetMin = Vector2.zero;
                barRect.offsetMax = Vector2.zero;

                var barImage = barGo.AddComponent<RawImage>();
                barImage.texture = bar;
                barImage.raycastTarget = false;
                hud.bar = barImage;

                hud.ammoDigits = MakeDigitRow(barGo.transform, "Ammo", AmmoX, AmmoY);
                hud.healthDigits = MakeDigitRow(barGo.transform, "Health", HealthX, HealthY);
                hud.armorDigits = MakeDigitRow(barGo.transform, "Armor", ArmorX, ArmorY);

                hud.healthPercent = MakeSlot(barGo.transform, "HealthPercent",
                    HealthPercentX, HealthY, DigitWidth, DigitHeight);
                hud.healthPercent.texture = percent;

                hud.face = MakeSlot(barGo.transform, "Face", FaceX, FaceY, FaceWidth, FaceHeight);

                hud.arms = MakeSlot(barGo.transform, "Arms", ArmsX, ArmsY, ArmsWidth, ArmsHeight);
                hud.arms.texture = arms;
                hud.weaponNumbers = MakeWeaponNumbers(barGo.transform);

                // Keys: one box per colour, card and skull each, all switched
                // off until the player picks one up.
                for (int i = 0; i < 3; i++)
                {
                    int top = KeyTopY + i * KeyStep;
                    hud.keyCards[i] = MakeSlot(barGo.transform, "KeyCard" + i,
                        KeyX, top, KeyWidth, KeyCardHeight);
                    hud.keySkulls[i] = MakeSlot(barGo.transform, "KeySkull" + i,
                        KeyX, top, KeyWidth, KeySkullHeight);
                    hud.keyCards[i].texture = keyCards[i];
                    hud.keySkulls[i].texture = keySkulls[i];
                    hud.keyCards[i].enabled = false;
                    hud.keySkulls[i].enabled = false;
                }

                // The screen flashes last, so they cover the view and the bar
                // alike - as the original's palette shift does.
                var tintGo = new GameObject("Tint", typeof(RectTransform));
                tintGo.transform.SetParent(root.transform, false);
                Stretch(tintGo.GetComponent<RectTransform>());
                var tint = tintGo.AddComponent<RawImage>();
                tint.texture = tintTex;
                tint.raycastTarget = false;
                tint.color = new Color(1f, 1f, 1f, 0f);
                tint.enabled = false;
                hud.tint = tint;

                var prefab = PrefabUtility.SaveAsPrefabAsset(root, path);
                if (prefab == null) throw new InvalidOperationException("Failed to save " + path);
                return path;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        private static RawImage[] MakeDigitRow(Transform parent, string prefix, int x, int y)
        {
            var slots = new RawImage[3];
            for (int i = 0; i < 3; i++)
                slots[i] = MakeSlot(parent, prefix + (i + 1), x + i * DigitWidth, y, DigitWidth, DigitHeight);
            return slots;
        }

        private static RawImage[] MakeWeaponNumbers(Transform parent)
        {
            var slots = new RawImage[6];
            for (int i = 0; i < 6; i++)
            {
                int column = i % 3;
                int row = i / 3;
                slots[i] = MakeSlot(parent, "Weapon" + (i + 2),
                    WeaponColumnX[column], row == 0 ? WeaponRowTop : WeaponRowBottom,
                    SmallDigitWidth, SmallDigitHeight);
            }
            return slots;
        }

        /// <summary>
        /// One first-person slot, anchored to the pixel rectangle the WAD puts
        /// the sprite in on Doom's 320x200 screen (x, top edge, width, height),
        /// dropped by <see cref="WeaponDropRows"/> to clear the view.
        /// Using the sprite's own size and place rather than a fixed centred box
        /// keeps every weapon, and its smaller muzzle flash, where the original
        /// draws them.
        /// </summary>
        /// <summary>A placement shifted down by the same rows every gun is.</summary>
        private static Vector4 Dropped(Vector4 place)
        {
            return new Vector4(place.x, place.y + WeaponDropRows, place.z, place.w);
        }

        private static RawImage MakeWeaponSlot(Transform parent, string name, Vector4 place)
        {
            const int ScreenWidth = 320;
            const int ScreenHeight = 200;

            float x = place.x;
            float top = place.y + WeaponDropRows;
            float w = Mathf.Max(1f, place.z);
            float h = Mathf.Max(1f, place.w);

            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);

            var rect = go.GetComponent<RectTransform>();
            // Unity's rect origin is the bottom left, Doom's is the top left.
            rect.anchorMin = new Vector2(x / ScreenWidth, (ScreenHeight - (top + h)) / ScreenHeight);
            rect.anchorMax = new Vector2((x + w) / ScreenWidth, (ScreenHeight - top) / ScreenHeight);
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;

            var image = go.AddComponent<RawImage>();
            image.raycastTarget = false;
            image.enabled = false;
            return image;
        }

        /// <summary>
        /// Creates a RawImage anchored to a pixel rectangle of the 320x32 bar.
        /// Both anchors are set, so the slot tracks the bar's size rather than
        /// sitting at a fixed pixel offset.
        /// </summary>
        private static RawImage MakeSlot(Transform parent, string name, int x, int y, int w, int h)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);

            var rect = go.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2((float)x / BarWidth, (float)(BarHeight - y - h) / BarHeight);
            rect.anchorMax = new Vector2((float)(x + w) / BarWidth, (float)(BarHeight - y) / BarHeight);
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;

            var image = go.AddComponent<RawImage>();
            image.raycastTarget = false;
            return image;
        }

        private static void Stretch(RectTransform rect)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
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