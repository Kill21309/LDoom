using UnityEngine;
using UnityEngine.Scripting;
using UnityEngine.UI;
using XLua;

namespace DoomEtmr.Runtime
{
    /// <summary>
    /// Doom's main and pause menus.
    ///
    /// Both are baked into one prefab: the labels and the skull cursor are
    /// textures composed from the WAD's own font, so the layout is fixed at bake
    /// time and this component only has to move the selection and show or hide
    /// the whole thing. Which item is chosen is the script's business — this
    /// reports the index and waits to be told what it means.
    /// </summary>
    [LuaCallCSharp]
    [Preserve]
    public sealed class DoomMenu : MonoBehaviour
    {
        /// <summary>Which page is up: 0 the title page, 1 the pause list, 2 the level list.</summary>
        public const int PageMain = 0;
        public const int PagePause = 1;
        public const int PageLevels = 2;

        /// <summary>Toggled to show and hide; the component itself stays active.</summary>
        public GameObject panel;

        public GameObject mainGroup;
        public GameObject pauseGroup;
        public GameObject levelGroup;

        public RawImage mainTitle;
        public RawImage levelTitle;
        public RawImage[] mainItems = new RawImage[0];
        public RawImage[] mainCursors = new RawImage[0];

        public RawImage[] pauseItems = new RawImage[0];
        public RawImage[] pauseCursors = new RawImage[0];

        public RawImage[] levelItems = new RawImage[0];
        public RawImage[] levelCursors = new RawImage[0];

        public int selected;
        /// <summary>Page currently shown; see <see cref="PageMain"/> and friends.</summary>
        public int page;

        /// <summary>Number of items on the page currently shown.</summary>
        public int Count()
        {
            if (page == PagePause) return pauseItems.Length;
            if (page == PageLevels) return levelItems.Length;
            return mainItems.Length;
        }

        public int Selected() { return selected; }

        public bool IsOpen()
        {
            return panel != null && panel.activeSelf;
        }

        /// <summary>True while the level list is the page on screen.</summary>
        public bool IsLevels()
        {
            return IsOpen() && page == PageLevels;
        }

        public void OpenMain()
        {
            Open(PageMain);
        }

        public void OpenPause()
        {
            Open(PagePause);
        }

        /// <summary>
        /// The level list, reached from New Game on either menu. The script
        /// decides what each entry means; this only shows the page.
        /// </summary>
        public void OpenLevels()
        {
            Open(PageLevels);
        }

        private void Open(int newPage)
        {
            page = newPage;
            selected = 0;
            if (panel != null) panel.SetActive(true);
            Apply();
        }

        public void Close()
        {
            if (panel != null) panel.SetActive(false);
        }

        /// <summary>Moves the cursor, wrapping at both ends as the original does.</summary>
        public void Move(int delta)
        {
            int n = Count();
            if (n <= 0) return;
            selected = ((selected + delta) % n + n) % n;
            Apply();
        }

        private void Apply()
        {
            if (mainGroup != null) mainGroup.SetActive(page == PageMain);
            if (pauseGroup != null) pauseGroup.SetActive(page == PagePause);
            if (levelGroup != null) levelGroup.SetActive(page == PageLevels);

            RawImage[] items, cursors;
            if (page == PagePause) { items = pauseItems; cursors = pauseCursors; }
            else if (page == PageLevels) { items = levelItems; cursors = levelCursors; }
            else { items = mainItems; cursors = mainCursors; }

            for (int i = 0; i < items.Length; i++)
            {
                if (items[i] == null) continue;
                items[i].color = i == selected
                    ? Color.white
                    : new Color(0.62f, 0.62f, 0.62f, 1f);
            }

            for (int i = 0; i < cursors.Length; i++)
                if (cursors[i] != null) cursors[i].enabled = i == selected;
        }
    }
}
