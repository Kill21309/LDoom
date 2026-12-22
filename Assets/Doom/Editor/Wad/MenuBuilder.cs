using System;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using DoomEtmr.Runtime;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>
    /// Builds the DoomMenu prefab: the title, the item graphics and the skull
    /// cursor, all lifted straight from the WAD.
    ///
    /// The menu items are the WAD's own word graphics ("M_NEWG" for New Game,
    /// "M_OPTION", "M_RDTHIS", "M_QUITG"), exactly the pictures the original
    /// engine draws, so the type matches. Freedoom ships no "M_RESUME", so the
    /// one item that is unique to the in-game menu is composed from the WAD's
    /// status font instead, which keeps its colour in step with the rest.
    ///
    /// Three pages share the prefab: the title page, the pause list and the
    /// level list that New Game opens. Their positions follow Doom's 320x200
    /// screen written as anchor fractions, so the whole menu scales with the
    /// window instead of drifting off it.
    ///
    /// WindowPrefabBuilder drops the result into DoomWindow as a nested prefab;
    /// the script decides which page is open and what each item means.
    /// </summary>
    public static class MenuBuilder
    {
        // Doom's screen, which the menu coordinates are measured in.
        private const int ScreenWidth = 320;
        private const int ScreenHeight = 200;

        // Layout, in pixels of that screen: the original's menu geometry.
        private const int TitleTop = 8;
        private const int ItemLeft = 97;
        private const int FirstItemTop = 64;
        private const int ItemSpacing = 16;
        private const int CursorRightGap = 4;
        private const int CursorTopNudge = 2;

        /// <summary>
        /// Item order matches the Lua: 0 New Game, 1 Options, 2 Custom WAD,
        /// 3 Read This!, 4 Quit. The WAD list is this port's addition.
        /// </summary>
        private static readonly string[] MainGraphics =
        {
            "M_NEWG", "M_OPTION", null, "M_RDTHIS", "M_QUITG"
        };
        private static readonly string[] MainLabels =
        {
            "NEW GAME", "OPTIONS", "CUSTOM WAD", "READ THIS!", "QUIT"
        };

        /// <summary>In game the original puts Resume on top of the same list.</summary>
        private static readonly string[] PauseGraphics =
        {
            null, "M_NEWG", "M_OPTION", null, "M_RDTHIS", "M_QUITG"
        };
        private static readonly string[] PauseLabels =
        {
            "RESUME", "NEW GAME", "OPTIONS", "CUSTOM WAD", "READ THIS!", "QUIT"
        };

        /// <summary>
        /// The level page, reached from New Game. The original asks which
        /// episode here ("M_EPISOD"); this port has no episode split, so the
        /// same heading introduces the maps it can start. The order is the one
        /// the script builds its level list in, and every label is composed from
        /// the status font because Freedoom ships no word graphic for a map name.
        /// </summary>
        private const string LevelTitleGraphic = "M_EPISOD";
        private static readonly string[] LevelGraphics = { null, null };
        private static readonly string[] LevelLabels = { "FREEDOOM E1M1", "TEST MAP" };

        public static string Build(string wadPath, string wadKey)
        {
            if (!File.Exists(wadPath))
                throw new FileNotFoundException("WAD not found: " + wadPath);

            var wad = new WadFile(wadPath);
            var gfx = new DoomGraphics(wad);

            string hudRoot = MapBaker.GeneratedRoot + "/Hud";
            string folder = hudRoot + "/" + wadKey;
            EnsureFolder(MapBaker.GeneratedRoot);
            EnsureFolder(hudRoot);
            EnsureFolder(folder);

            Texture2D title, titlePic, cursor, levelTitle;
            Texture2D[] mainLabels, pauseLabels, levelLabels;

            AssetDatabase.StartAssetEditing();
            try
            {
                title = ImportGraphic(gfx, "M_DOOM", folder);
                titlePic = ImportGraphic(gfx, "TITLEPIC", folder, false);
                cursor = ImportGraphic(gfx, "M_SKULL1", folder);
                levelTitle = ImportGraphic(gfx, LevelTitleGraphic, folder, false);
                mainLabels = ImportItems(gfx, folder, MainGraphics, MainLabels);
                pauseLabels = ImportItems(gfx, folder, PauseGraphics, PauseLabels);
                levelLabels = ImportItems(gfx, folder, LevelGraphics, LevelLabels);
            }
            finally
            {
                AssetDatabase.StopAssetEditing();
                AssetDatabase.SaveAssets();
            }

            if (title == null) Debug.LogWarning("[MenuBuilder] M_DOOM missing; the menu will have no title");
            if (cursor == null) Debug.LogWarning("[MenuBuilder] M_SKULL1 missing; the cursor will be blank");
            if (levelTitle == null) Debug.LogWarning("[MenuBuilder] M_EPISOD missing; the level page will have no title");

            return BuildPrefab(title, titlePic, cursor, levelTitle, mainLabels, pauseLabels, levelLabels);
        }

        [MenuItem("Doom/Bake Menu", false, 21)]
        public static void BakeMenu()
        {
            string result = Build(HudBuilder.DefaultWadPath, HudBuilder.DefaultWadKey);
            EditorUtility.DisplayDialog("Doom", "Menu baked.\n" + result, "OK");
        }

        /// <summary>
        /// One picture per item: the WAD's word graphic where it ships one, and
        /// a composed line of the status font where it does not.
        /// </summary>
        private static Texture2D[] ImportItems(
            DoomGraphics gfx, string folder, string[] graphics, string[] labels)
        {
            var result = new Texture2D[labels.Length];
            for (int i = 0; i < labels.Length; i++)
            {
                Texture2D tex = null;
                if (graphics[i] != null) tex = ImportGraphic(gfx, graphics[i], folder, false);
                if (tex == null) tex = Store(DoomText.Compose(gfx, labels[i]), folder, "TXT_" + Safe(labels[i]));
                result[i] = tex;
            }
            return result;
        }

        // -------------------------------------------------------------- prefab

        private static string BuildPrefab(
            Texture2D title, Texture2D titlePic, Texture2D cursor, Texture2D levelTitle,
            Texture2D[] mainLabels, Texture2D[] pauseLabels, Texture2D[] levelLabels)
        {
            EnsureFolder(MapBaker.GeneratedRoot + "/App");
            string path = MapBaker.GeneratedRoot + "/App/DoomMenu.prefab";

            var root = new GameObject("DoomMenu", typeof(RectTransform));
            try
            {
                // The root fills the window, so every child's anchor fraction
                // below is a fraction of the screen rather than of a default
                // 100x100 rect.
                Stretch(root.GetComponent<RectTransform>());

                var menu = root.AddComponent<DoomMenu>();

                var panel = new GameObject("Panel", typeof(RectTransform));
                panel.transform.SetParent(root.transform, false);
                Stretch(panel.GetComponent<RectTransform>());
                menu.panel = panel;

                // A slight dim so the words read over a bright level without
                // hiding it, which is far more legible on a headset.
                var dimGo = new GameObject("Dim", typeof(RectTransform));
                dimGo.transform.SetParent(panel.transform, false);
                Stretch(dimGo.GetComponent<RectTransform>());
                var dim = dimGo.AddComponent<Image>();
                dim.color = new Color(0f, 0f, 0f, 0.45f);
                dim.raycastTarget = false;

                var main = new GameObject("Main", typeof(RectTransform));
                main.transform.SetParent(panel.transform, false);
                Stretch(main.GetComponent<RectTransform>());
                menu.mainGroup = main;

                var pause = new GameObject("Pause", typeof(RectTransform));
                pause.transform.SetParent(panel.transform, false);
                Stretch(pause.GetComponent<RectTransform>());
                menu.pauseGroup = pause;

                // The level page: the same heading the original uses to ask
                // which episode, over one item per map the app ships.
                var levels = new GameObject("Levels", typeof(RectTransform));
                levels.transform.SetParent(panel.transform, false);
                Stretch(levels.GetComponent<RectTransform>());
                menu.levelGroup = levels;

                // The main page wears the game's own title art, as the hub does.
                // M_DOOM is not drawn over it: the picture carries the logo.
                if (titlePic != null)
                    MakeImage(main.transform, "Backdrop", titlePic,
                        new Vector2(0f, 1f), new Vector2(0f, 1f));

                if (levelTitle != null)
                    menu.levelTitle = MakeImage(levels.transform, "Title", levelTitle,
                        CentredX(levelTitle.width), TitleTop);

                RawImage[] mainCursors, pauseCursors, levelCursors;
                menu.mainItems = MakeItems(main.transform, mainLabels, cursor, out mainCursors);
                menu.mainCursors = mainCursors;

                menu.pauseItems = MakeItems(pause.transform, pauseLabels, cursor, out pauseCursors);
                menu.pauseCursors = pauseCursors;

                menu.levelItems = MakeItems(levels.transform, levelLabels, cursor, out levelCursors);
                menu.levelCursors = levelCursors;

                menu.OpenMain();

                var prefab = PrefabUtility.SaveAsPrefabAsset(root, path);
                if (prefab == null) throw new InvalidOperationException("Failed to save " + path);
                return path;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        /// <summary>One left-aligned item per label, each with its own skull cursor.</summary>
        private static RawImage[] MakeItems(
            Transform parent, Texture2D[] labels, Texture2D cursor, out RawImage[] cursors)
        {
            var items = new RawImage[labels.Length];
            cursors = new RawImage[labels.Length];

            for (int i = 0; i < labels.Length; i++)
            {
                int top = FirstItemTop + i * ItemSpacing;
                var tex = labels[i];
                if (tex == null) continue;

                float xMin = ItemLeft / (float)ScreenWidth;
                float xMax = (ItemLeft + tex.width) / (float)ScreenWidth;
                items[i] = MakeImage(parent, "Item" + i, tex, new Vector2(xMin, xMax), TopAnchors(top, tex.height));

                if (cursor == null) continue;

                // The skull sits to the left of the words and is centred on
                // them vertically, since it is taller than a line of type.
                float cursorTop = top + tex.height / 2f - cursor.height / 2f - CursorTopNudge;
                float cursorRight = ItemLeft - CursorRightGap;
                float cursorLeft = cursorRight - cursor.width;

                cursors[i] = MakeImage(parent, "Cursor" + i, cursor,
                    new Vector2(cursorLeft / ScreenWidth, cursorRight / ScreenWidth),
                    TopAnchors(cursorTop, cursor.height));
            }
            return items;
        }

        /// <summary>Vertical anchors for a band that starts this far below the top edge.</summary>
        private static Vector2 TopAnchors(float topPx, int heightPx)
        {
            return new Vector2(
                1f - (topPx + heightPx) / ScreenHeight,
                1f - topPx / ScreenHeight);
        }

        private static Vector2 CentredX(int width)
        {
            float half = width / 2f / ScreenWidth;
            return new Vector2(0.5f - half, 0.5f + half);
        }

        private static RawImage MakeImage(
            Transform parent, string name, Texture2D tex, Vector2 x, int topPx)
        {
            return MakeImage(parent, name, tex, x, TopAnchors(topPx, tex.height));
        }

        private static RawImage MakeImage(
            Transform parent, string name, Texture2D tex, Vector2 x, Vector2 y)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);

            var rect = go.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2(x.x, y.x);
            rect.anchorMax = new Vector2(x.y, y.y);
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;

            var image = go.AddComponent<RawImage>();
            image.texture = tex;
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

        // -------------------------------------------------------------- assets

        private static Texture2D ImportGraphic(DoomGraphics gfx, string name, string folder)
        {
            return ImportGraphic(gfx, name, folder, true);
        }

        private static Texture2D ImportGraphic(DoomGraphics gfx, string name, string folder, bool warn)
        {
            var source = gfx.GetGraphic(name);
            if (source == null)
            {
                if (warn) Debug.LogWarning("[MenuBuilder] graphic '" + name + "' not in this WAD");
                return null;
            }
            return Store(source, folder, name);
        }

        /// <summary>Writes a generated texture, reusing the asset in place when one of the same size exists.</summary>
        private static Texture2D Store(Texture2D source, string folder, string name)
        {
            string path = folder + "/" + name + ".asset";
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
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                anisoLevel = 0
            };
            tex.SetPixels32(pixels);
            tex.Apply(false, false);

            AssetDatabase.CreateAsset(tex, path);
            UnityEngine.Object.DestroyImmediate(source);
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        private static string Safe(string s)
        {
            var sb = new System.Text.StringBuilder(s.Length);
            foreach (char c in s)
                sb.Append(char.IsLetterOrDigit(c) ? c : '_');
            return sb.ToString();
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