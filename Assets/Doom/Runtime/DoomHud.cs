using UnityEngine;
using UnityEngine.Scripting;
using UnityEngine.UI;
using XLua;

namespace DoomEtmr.Runtime
{
    /// <summary>
    /// Doom's status bar, plus the first-person weapon held above it.
    ///
    /// The graphics are extracted from the WAD by "Doom/Bake HUD" and travel in
    /// the bundle as texture assets, so this component only decides which
    /// texture each slot shows. The slot rectangles are laid out at bake time
    /// with anchors relative to the bar, which keeps the whole thing
    /// proportional however the platform sizes the window.
    ///
    /// The game logic lives in Lua, which owns the player's health, ammo and
    /// weapon and drives this component through SetValues. Marked LuaCallCSharp
    /// so the script can reach it as a C# object, the same way it reaches
    /// EMRAPI.
    /// </summary>
    [LuaCallCSharp]
    [Preserve]
    public sealed class DoomHud : MonoBehaviour
    {
        [Header("Background")]
        public RawImage bar;

        [Header("Big numbers (STTNUM)")]
        public Texture2D[] bigDigits = new Texture2D[10];
        public Texture2D percent;                       // STTPRCNT
        public RawImage[] ammoDigits = new RawImage[3];
        public RawImage[] healthDigits = new RawImage[3];
        public RawImage healthPercent;
        public RawImage[] armorDigits = new RawImage[3];

        [Header("Face (STFST)")]
        public RawImage face;
        /// <summary>
        /// Idle faces for every health tier, best to worst: three frames each,
        /// indexed tier * 3 + variant. The original shifts between them about
        /// once a second, which is all the face does when nothing happens.
        /// STFDEAD0 covers zero health.
        /// </summary>
        public Texture2D[] faceFrames = new Texture2D[15];
        public Texture2D faceDead;
        /// <summary>Seconds the face holds one frame; the original uses one.</summary>
        public float faceHold = 1f;

        [Header("Arms (STARMS)")]
        public RawImage arms;
        public Texture2D armsPanel;
        public Texture2D[] smallDigits = new Texture2D[10];     // STGNUM
        public RawImage[] weaponNumbers = new RawImage[6];       // weapons 2..7

        [Header("Keys (STKEYS)")]
        /// <summary>One box per colour, stacked down the right of the bar.</summary>
        public RawImage[] keyCards = new RawImage[3];
        /// <summary>The same three boxes drawn as skull keys.</summary>
        public RawImage[] keySkulls = new RawImage[3];
        public Texture2D[] keyCardTextures = new Texture2D[3];   // STKEYS0..2
        public Texture2D[] keySkullTextures = new Texture2D[3];  // STKEYS3..5

        [Header("Values")]
        public int health = 100;
        public int ammo = 50;
        public int armor = 0;
        [Range(2, 7)] public int weapon = 2;
        /// <summary>Blue, yellow, red - the order the menu and pickups use.</summary>
        public bool[] keys = new bool[3];
        public bool[] skullKeys = new bool[3];

        [Header("First-person weapon")]
        /// <summary>
        /// Everything held in first person hangs off this one rect, so the whole
        /// weapon plus its muzzle flash can be swayed as a piece.
        /// </summary>
        public RectTransform weaponLayer;
        public RawImage[] weaponImages = new RawImage[9];
        /// <summary>Muzzle flash, drawn over the weapon while the trigger fires.</summary>
        public RawImage[] weaponFlashImages = new RawImage[9];
        public Texture2D[] weaponIdle = new Texture2D[9];
        public Texture2D[] weaponFlash = new Texture2D[9];
        /// <summary>
        /// Every firing frame of every weapon, flattened. weaponFrameStart[w]
        /// is where weapon w's run begins, weaponFrameCount[w] how long it is;
        /// frame 0 is the idle art. Placements are already shifted down by the
        /// same rows the idle gun uses.
        /// </summary>
        public Texture2D[] weaponFrames = new Texture2D[0];
        public Vector4[] weaponFramePlaces = new Vector4[0];
        public int[] weaponFrameStart = new int[9];
        public int[] weaponFrameCount = new int[9];
        public bool flash;
        private int weaponFrame;

        [Header("Screen flash")]
        /// <summary>
        /// The edge-glow frame. Its colour carries the tint and its alpha the
        /// strength, so the script can paint damage red and a pickup yellow
        /// without another component.
        /// </summary>
        public RawImage tint;

        /// <summary>
        /// Doom's screen is 320x200 units wide, whatever size the window ends up;
        /// this is the scale from those units to canvas units.
        /// </summary>
        private const float ScreenWidth = 320f;
        private float _weaponX;
        private float _weaponY;

        private int _lastHealth = int.MinValue;
        private int _lastAmmo = int.MinValue;
        private int _lastArmor = int.MinValue;
        private int _lastWeapon = int.MinValue;
        private bool _lastFlash;
        private int _lastKeyMask = -1;
        private int _faceVariant;
        private float _faceNextTime;

        private void OnEnable()
        {
            _faceNextTime = Time.unscaledTime + faceHold;
            Refresh();
        }

        private void Update()
        {
            // The face idles on its own clock, so a still player still has
            // something alive on the bar: pick a new frame once per faceHold.
            bool faceTick = health > 0 && Time.unscaledTime >= _faceNextTime;
            if (faceTick)
            {
                _faceNextTime = Time.unscaledTime + Mathf.Max(0.05f, faceHold);
                _faceVariant = Random.Range(0, 3);
            }

            if (!faceTick &&
                health == _lastHealth && ammo == _lastAmmo &&
                armor == _lastArmor && weapon == _lastWeapon &&
                flash == _lastFlash && KeyMask() == _lastKeyMask) return;
            Refresh();
        }

        /// <summary>
        /// The weapon sway is applied here rather than when it is set: the layer
        /// is stretched over the window, so its size - and with it the scale from
        /// Doom's screen units - is only known once the canvas has laid out.
        /// </summary>
        private void LateUpdate()
        {
            if (weaponLayer == null) return;

            float scale = weaponLayer.rect.width / ScreenWidth;
            weaponLayer.anchoredPosition = new Vector2(_weaponX * scale, -_weaponY * scale);
        }

        /// <summary>Pushes a new game state in; the bar redraws on the next frame.</summary>
        public void SetValues(int newHealth, int newAmmo, int newArmor, int newWeapon)
        {
            // A new weapon comes up on its idle frame: the firing frame left
            // over from the old gun would be the wrong art and the wrong
            // placement for the new one.
            if (newWeapon != weapon) weaponFrame = 0;
            health = newHealth;
            ammo = newAmmo;
            armor = newArmor;
            weapon = newWeapon;
            Refresh();
        }

        /// <summary>
        /// Which of the three keys the player holds. The skull flag picks the
        /// skull drawing over the card; the original shows whichever was picked
        /// up, and a key is only ever taken once.
        /// </summary>
        public void SetKeys(bool blue, bool yellow, bool red,
                            bool blueSkull, bool yellowSkull, bool redSkull)
        {
            keys[0] = blue; keys[1] = yellow; keys[2] = red;
            skullKeys[0] = blueSkull; skullKeys[1] = yellowSkull; skullKeys[2] = redSkull;
            Refresh();
        }

        /// <summary>
        /// Where the held weapon sits relative to its resting place, in Doom's
        /// 320x200 screen units with +y downwards: the sway from running and the
        /// kick from firing.
        /// </summary>
        public void SetWeaponMotion(float x, float y)
        {
            _weaponX = x;
            _weaponY = y;
        }

        /// <summary>
        /// The colour of the screen's edge glow. Strength is the alpha, so 0
        /// switches the overlay off completely.
        /// </summary>
        public void SetTint(float r, float g, float b, float a)
        {
            if (tint == null) return;
            bool on = a > 0.002f;
            tint.enabled = on;
            if (on) tint.color = new Color(r, g, b, Mathf.Clamp01(a));
        }

        /// <summary>Raises or lowers the muzzle flash, drawn as the firing sprite.</summary>
        public void SetFlash(bool on)
        {
            if (flash == on) return;
            flash = on;
            Refresh();
        }

        private void Refresh()
        {
            _lastHealth = health;
            _lastAmmo = ammo;
            _lastArmor = armor;
            _lastWeapon = weapon;
            _lastFlash = flash;
            _lastKeyMask = KeyMask();

            SetNumber(ammoDigits, ammo);
            SetNumber(healthDigits, health);
            SetNumber(armorDigits, armor);

            if (healthPercent != null)
            {
                healthPercent.texture = percent;
                healthPercent.enabled = percent != null;
            }

            UpdateFace();
            UpdateWeaponNumbers();
            UpdateWeaponSprite();
            UpdateKeys();
        }

        /// <summary>
        /// The key boxes, one per colour. A card and a skull share a box, so
        /// only the variant the player actually picked up is shown.
        /// </summary>
        private void UpdateKeys()
        {
            for (int i = 0; i < 3; i++)
            {
                SetKeyImage(keyCards, keyCardTextures, i, keys[i] && !skullKeys[i]);
                SetKeyImage(keySkulls, keySkullTextures, i, keys[i] && skullKeys[i]);
            }
        }

        private static void SetKeyImage(RawImage[] slots, Texture2D[] textures, int index, bool show)
        {
            if (slots == null || index >= slots.Length || slots[index] == null) return;

            var image = slots[index];
            Texture2D tex = show && textures != null && index < textures.Length ? textures[index] : null;
            image.enabled = tex != null;
            if (tex != null) image.texture = tex;
        }

        /// <summary>Packs the key state so the redraw can tell when it changed.</summary>
        private int KeyMask()
        {
            int mask = 0;
            for (int i = 0; i < 3; i++)
            {
                if (keys[i]) mask |= 1 << i;
                if (skullKeys[i]) mask |= 1 << (i + 3);
            }
            return mask;
        }

        /// <summary>
        /// The held weapon, drawn as a sprite over the view, with the muzzle
        /// flash as a second sprite on top of it. In the WAD the flash is its
        /// own small lump sitting where the barrel is, not a redraw of the whole
        /// weapon, so it is composited instead of replacing the gun. Only the
        /// weapon in hand is shown; the others are switched off so their
        /// uprights do not stack.
        /// </summary>
        private void UpdateWeaponSprite()
        {
            if (weaponImages == null) return;

            for (int w = 1; w < weaponImages.Length; w++)
            {
                var image = weaponImages[w];
                if (image != null)
                {
                    if (w != weapon)
                    {
                        image.enabled = false;
                    }
                    else
                    {
                        ApplyWeaponFrame(w);
                    }
                }

                var muzzle = weaponFlashImages != null && w < weaponFlashImages.Length
                    ? weaponFlashImages[w] : null;
                if (muzzle == null) continue;

                Texture2D flashTex = null;
                if (w == weapon && flash && weaponFlash != null && w < weaponFlash.Length)
                    flashTex = weaponFlash[w];

                muzzle.enabled = flashTex != null;
                if (flashTex != null) muzzle.texture = flashTex;
            }
        }

        /// <summary>
        /// Shows one frame of the held weapon's firing state. 0 is the idle
        /// frame, 1 the first flash or recoil frame; the Lua schedule decides
        /// how long each stays up. The weapon's own art is used when the WAD
        /// had fewer frames than the schedule asks for.
        /// </summary>
        public void SetWeaponFrame(int frame)
        {
            weaponFrame = frame;
            if (weapon > 0) ApplyWeaponFrame(weapon);
        }

        private void ApplyWeaponFrame(int w)
        {
            if (weaponImages == null || w >= weaponImages.Length) return;
            var image = weaponImages[w];
            if (image == null) return;

            int count = weaponFrameCount != null && w < weaponFrameCount.Length ? weaponFrameCount[w] : 0;
            int start = weaponFrameStart != null && w < weaponFrameStart.Length ? weaponFrameStart[w] : 0;
            bool haveRun = weaponFrames != null && weaponFramePlaces != null
                && count > 0 && start + count <= weaponFrames.Length
                && start + count <= weaponFramePlaces.Length;

            Texture2D tex;
            if (haveRun)
            {
                int i = Mathf.Clamp(weaponFrame, 0, count - 1);
                tex = weaponFrames[start + i];
                if (tex != null) ApplyWeaponPlace(image.rectTransform, weaponFramePlaces[start + i]);
            }
            else
            {
                tex = weaponIdle != null && w < weaponIdle.Length ? weaponIdle[w] : null;
            }
            image.enabled = tex != null;
            if (tex != null) image.texture = tex;
        }

        /// <summary>The screen-space placement the editor baked for a frame.</summary>
        private static void ApplyWeaponPlace(RectTransform rect, Vector4 place)
        {
            if (rect == null) return;
            float x = place.x;
            float top = place.y;
            float w = Mathf.Max(1f, place.z);
            float h = Mathf.Max(1f, place.w);
            rect.anchorMin = new Vector2(x / ScreenWidth, (200f - (top + h)) / 200f);
            rect.anchorMax = new Vector2((x + w) / ScreenWidth, (200f - top) / 200f);
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
        }

        /// <summary>
        /// Writes a value into a three-slot well. Leading zeros stay blank, as
        /// they do in the original, so 50 reads as " 50" rather than "050".
        /// </summary>
        private void SetNumber(RawImage[] slots, int value)
        {
            if (slots == null) return;

            // A negative value blanks the well: the fists and the chainsaw show
            // no ammo count in the original.
            if (value < 0)
            {
                for (int i = 0; i < slots.Length; i++)
                    if (slots[i] != null) slots[i].enabled = false;
                return;
            }
            if (value > 999) value = 999;

            SetSlot(slots, 0, value >= 100, value / 100);
            SetSlot(slots, 1, value >= 10, (value / 10) % 10);
            SetSlot(slots, 2, true, value % 10);
        }

        private void SetSlot(RawImage[] slots, int index, bool show, int digit)
        {
            if (index >= slots.Length || slots[index] == null) return;

            var image = slots[index];
            Texture2D tex = null;
            if (show && bigDigits != null && digit >= 0 && digit < bigDigits.Length)
                tex = bigDigits[digit];

            image.enabled = tex != null;
            if (tex != null) image.texture = tex;
        }

        private void UpdateFace()
        {
            if (face == null) return;

            Texture2D tex;
            if (health <= 0)
            {
                tex = faceDead;
            }
            else
            {
                // The original only changes expression every 20 health, and only
                // really looks alarmed below 40. Within a tier it steps through
                // its three idle frames, which is what _faceVariant picks.
                int tier = health > 80 ? 0 : health > 60 ? 1 : health > 40 ? 2 : health > 20 ? 3 : 4;
                int index = tier * 3 + Mathf.Clamp(_faceVariant, 0, 2);
                tex = faceFrames != null && index < faceFrames.Length ? faceFrames[index] : null;
            }

            face.enabled = tex != null;
            if (tex != null) face.texture = tex;
        }

        /// <summary>
        /// All six weapon slots carry their number; the one in hand is drawn at
        /// full brightness and the rest are dimmed, which is how the original
        /// marks the selected weapon.
        /// </summary>
        private void UpdateWeaponNumbers()
        {
            if (weaponNumbers == null) return;

            for (int i = 0; i < weaponNumbers.Length; i++)
            {
                var image = weaponNumbers[i];
                if (image == null) continue;

                int number = i + 2;                 // slots run 2..7
                Texture2D tex = null;
                if (smallDigits != null && number < smallDigits.Length)
                    tex = smallDigits[number];

                image.enabled = tex != null;
                if (tex == null) continue;

                image.texture = tex;
                image.color = number == weapon ? Color.white : new Color(1f, 1f, 1f, 0.45f);
            }
        }
    }
}