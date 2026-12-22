using System;
using System.Collections.Generic;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>What picking a thing up does to the player.</summary>
    public enum PickupKind
    {
        None,
        Ammo,
        Health,
        Armor,
        Weapon,
        Key,
        Backpack,
        Powerup
    }

    /// <summary>
    /// One item's behaviour: which sprite to draw, what it gives and how it is
    /// reported. The numbers follow Doom's own items so the status bar moves the
    /// way the original does.
    /// </summary>
    public sealed class PickupDef
    {
        public PickupKind Kind;
        /// <summary>Sprite lump name, e.g. "STIMA0".</summary>
        public string Sprite;
        /// <summary>Amount for ammo/health/armor.</summary>
        public int Amount;
        /// <summary>Weapon slot (2..7) for a weapon pickup.</summary>
        public int Weapon;
        /// <summary>Ammo type: "bullets", "shells", "cells" or "rockets".</summary>
        public string Ammo;
        /// <summary>Key index: 0 blue, 1 yellow, 2 red.</summary>
        public int Key;
        /// <summary>Name shown in the pickup message.</summary>
        public string Name;
    }

    /// <summary>
    /// The subset of Doom's thing types the port treats as items, plus the
    /// sprite names its first-person weapons are drawn from. Thing numbers and
    /// sprite names come from the original info.c state table.
    /// </summary>
    public static class ThingCatalog
    {
        private static readonly Dictionary<int, PickupDef> Items = new Dictionary<int, PickupDef>
        {
            // ---- weapons ----
            { 2001, new PickupDef { Kind = PickupKind.Weapon, Sprite = "SHOTA0", Weapon = 3, Ammo = "shells", Amount = 8,  Name = "shotgun" } },
            { 2002, new PickupDef { Kind = PickupKind.Weapon, Sprite = "MGUNA0", Weapon = 4, Ammo = "bullets", Amount = 20, Name = "chaingun" } },
            { 2003, new PickupDef { Kind = PickupKind.Weapon, Sprite = "MISLA0", Weapon = 5, Ammo = "rockets", Amount = 2,  Name = "rocket launcher" } },
            { 2004, new PickupDef { Kind = PickupKind.Weapon, Sprite = "PLASA0", Weapon = 6, Ammo = "cells", Amount = 40, Name = "plasma gun" } },
            { 2006, new PickupDef { Kind = PickupKind.Weapon, Sprite = "BFUGA0", Weapon = 7, Ammo = "cells", Amount = 40, Name = "BFG9000" } },
            // Slot 8: the chainsaw shares number key 1 with the fists in the
            // original, but the port keeps it as its own slot so both stay
            // reachable; it spends no ammo.
            { 2005, new PickupDef { Kind = PickupKind.Weapon, Sprite = "CSAWA0", Weapon = 8, Ammo = "", Amount = 0, Name = "chainsaw" } },

            // ---- ammo ----
            { 2007, new PickupDef { Kind = PickupKind.Ammo, Sprite = "CLIPA0", Ammo = "bullets", Amount = 10,  Name = "clip" } },
            { 2048, new PickupDef { Kind = PickupKind.Ammo, Sprite = "AMMOA0", Ammo = "bullets", Amount = 50,  Name = "box of bullets" } },
            { 2008, new PickupDef { Kind = PickupKind.Ammo, Sprite = "SHELA0", Ammo = "shells",  Amount = 4,   Name = "4 shotgun shells" } },
            { 2049, new PickupDef { Kind = PickupKind.Ammo, Sprite = "SBOXA0", Ammo = "shells",  Amount = 20,  Name = "box of shells" } },
            { 2010, new PickupDef { Kind = PickupKind.Ammo, Sprite = "CELLA0", Ammo = "cells",   Amount = 20,  Name = "cell charge" } },
            { 2047, new PickupDef { Kind = PickupKind.Ammo, Sprite = "CELPA0", Ammo = "cells",   Amount = 100, Name = "cell pack" } },
            { 2046, new PickupDef { Kind = PickupKind.Ammo, Sprite = "ROCKA0", Ammo = "rockets", Amount = 1,   Name = "rocket" } },

            // ---- health ----
            { 2011, new PickupDef { Kind = PickupKind.Health, Sprite = "STIMA0", Amount = 10,  Name = "stimpack" } },
            { 2012, new PickupDef { Kind = PickupKind.Health, Sprite = "MEDIA0", Amount = 25,  Name = "medikit" } },
            { 2013, new PickupDef { Kind = PickupKind.Health, Sprite = "SOULA0", Amount = 100, Name = "supercharge" } },
            { 2014, new PickupDef { Kind = PickupKind.Health, Sprite = "BON1A0", Amount = 1,   Name = "health bonus" } },
            { 2023, new PickupDef { Kind = PickupKind.Health, Sprite = "PSTRA0", Amount = 100, Name = "berserk" } },

            // ---- armor ----
            { 2015, new PickupDef { Kind = PickupKind.Armor, Sprite = "BON2A0", Amount = 1,   Name = "armor bonus" } },
            { 2018, new PickupDef { Kind = PickupKind.Armor, Sprite = "ARM1A0", Amount = 100, Name = "green armor" } },
            { 2019, new PickupDef { Kind = PickupKind.Armor, Sprite = "ARM2A0", Amount = 200, Name = "blue armor" } },

            // ---- keys ----
            { 5,  new PickupDef { Kind = PickupKind.Key, Sprite = "BKEYA0", Key = 0, Name = "blue keycard" } },
            { 6,  new PickupDef { Kind = PickupKind.Key, Sprite = "YKEYA0", Key = 1, Name = "yellow keycard" } },
            { 13, new PickupDef { Kind = PickupKind.Key, Sprite = "RKEYA0", Key = 2, Name = "red keycard" } },
            { 40, new PickupDef { Kind = PickupKind.Key, Sprite = "BSKUA0", Key = 0, Name = "blue skull key" } },
            { 39, new PickupDef { Kind = PickupKind.Key, Sprite = "YSKUA0", Key = 1, Name = "yellow skull key" } },
            { 38, new PickupDef { Kind = PickupKind.Key, Sprite = "RSKUA0", Key = 2, Name = "red skull key" } },

            // ---- misc ----
            { 8,    new PickupDef { Kind = PickupKind.Backpack, Sprite = "BPAKA0", Name = "backpack" } },
            { 2022, new PickupDef { Kind = PickupKind.Powerup, Sprite = "PINSA0", Name = "invulnerability" } },
            { 2024, new PickupDef { Kind = PickupKind.Powerup, Sprite = "PINSB0", Name = "invisibility" } },
            { 2025, new PickupDef { Kind = PickupKind.Powerup, Sprite = "SUITA0", Name = "radiation suit" } },
            { 2026, new PickupDef { Kind = PickupKind.Powerup, Sprite = "PMAPA0", Name = "computer map" } },
        };

        public static bool TryGet(int thingType, out PickupDef def)
        {
            return Items.TryGetValue(thingType, out def);
        }

        /// <summary>Damage dealt and the sector special that deals it.</summary>
        public static bool DamageForSectorSpecial(int special, out int damage)
        {
            switch (special)
            {
                case 5:  damage = 10; return true;   // 10% nukage
                case 7:  damage = 5;  return true;   // 5% nukage
                case 16: damage = 20; return true;   // 20% nukage
                case 11: damage = 20; return true;   // 20% nukage + exit
                default: damage = 0;  return false;
            }
        }

        // ------------------------------------------------------- first person

        /// <summary>Idle sprite of the first-person weapon in slot 1..7.</summary>
        public static string WeaponIdle(int weapon)
        {
            switch (weapon)
            {
                case 1: return "PUNGA0";     // fists
                case 2: return "PISGA0";
                case 3: return "SHTGA0";
                case 4: return "CHGGA0";
                case 5: return "MISGA0";
                case 6: return "PLSGA0";
                case 7: return "BFGGA0";
                case 8: return "SAWGC0";     // chainsaw idle is C in the original (A/B are the attack)
                default: return "PISGA0";
            }
        }

        /// <summary>
        /// Every frame of a weapon's firing state, in the order the original
        /// shows them: the idle frame first, then the flash and recoil frames
        /// from info.c. Missing lumps are skipped by the bakers.
        /// </summary>
        public static string[] WeaponFrames(int weapon)
        {
            switch (weapon)
            {
                case 1: return new[] { "PUNGA0", "PUNGB0", "PUNGC0" };
                case 2: return new[] { "PISGA0", "PISGB0", "PISGC0", "PISGD0" };
                case 3: return new[] { "SHTGA0", "SHTGB0", "SHTGC0", "SHTGD0" };
                case 4: return new[] { "CHGGA0", "CHGGB0" };      // Freedoom has no C
                case 5: return new[] { "MISGA0", "MISGB0" };
                case 6: return new[] { "PLSGA0", "PLSGB0" };
                case 7: return new[] { "BFGGA0", "BFGGB0" };
                // Chainsaw: 0 = C (idle), 1 = A and 2 = B (the attack pair),
                // 3 = D (the idle alternation). Baking A first put the attack
                // pose at rest and mixed the rest poses into the swing.
                case 8: return new[] { "SAWGC0", "SAWGA0", "SAWGB0", "SAWGD0" };
                default: return new[] { "PISGA0" };
            }
        }

        /// <summary>Muzzle-flash sprite of the first-person weapon in slot 2..7.</summary>
        public static string WeaponFlash(int weapon)
        {
            switch (weapon)
            {
                case 1: return "PUNGA0";     // no flash: reuse the fist
                case 2: return "PISFA0";
                case 3: return "SHTFA0";
                case 4: return "CHGFA0";
                case 5: return "MISFA0";
                case 6: return "PLSFA0";
                case 7: return "BFGFA0";
                // The chainsaw has no muzzle flash; asking for the saw again
                // would draw a second copy of it, shifted by AlignFlash.
                case 8: return "";
                default: return "PISFA0";
            }
        }

        /// <summary>Weapon slots the player can hold, in HUD order.</summary>
        public static readonly int[] Weapons = { 1, 2, 3, 4, 5, 6, 7, 8 };

        /// <summary>Ammo type a weapon fires.</summary>
        public static string WeaponAmmo(int weapon)
        {
            switch (weapon)
            {
                case 3: return "shells";
                case 4: return "bullets";
                case 5: return "rockets";
                case 6: return "cells";
                case 7: return "cells";
                default: return "bullets";   // pistol
            }
        }
    }
}