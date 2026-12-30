-- Doom for ETMR — runtime logic.
--
-- Rendering is native Unity: a camera in a detached 3D world draws into a
-- RenderTexture which a RawImage shows inside the app window. This script moves
-- the player and animates doors, so the frame cost stays in the GPU.
--
-- Movement reproduces Doom's own physics rather than approximating it. Doom
-- steps at a fixed 35 tics per second and treats input as thrust against
-- friction, so the player accelerates, coasts and slides to a halt.
--
-- Doors and lifts are driven by data baked from the WAD: LevelActions resolved
-- every destination height at bake time, and the level mesh was split so each
-- moving sector plane is its own GameObject. Animating one means translating a
-- transform, which is why this stays cheap enough for Lua.
--
-- Heights are compared in the world root's local space, which is the same
-- coordinate space the level was baked in. The root itself sits far below the
-- platform's scene, so world-space Y is meaningless here.
--
-- Gamepad (verified on the device, Xbox layout):
--   left stick   Horizontal / Vertical    move and turn
--   LB   (4)     run
--   B    (1)     hold to strafe instead of turn
--   A    (0)     use: open doors, call lifts, throw switches
--   X    (2)     fire
--   Y    (3)     next weapon
--   Start(7)     pause menu
-- The right stick, D-pad and triggers do not exist in the platform's
-- InputManager, so turning has to live on the left stick.
--
-- Items are baked from the map's THINGS lumps and behave as they do in the
-- original: walking over one changes health, armour, ammo or the weapon in
-- hand, and the status bar follows. The nine damaging sectors of the WAD hurt
-- whoever stands in them.
--
-- The app can ship more than one level. Each arrives as its own world prefab
-- plus its own baked data, and New Game opens a list of them: starting one
-- throws the old world away and builds the new one from its bake.
--
-- The weapon in hand is swayed by the running speed and kicked by each shot,
-- and pickups, keys and damage paint the edges of the view the way the
-- original's palette flashes do.

local Input = CS.UnityEngine.Input
local KeyCode = CS.UnityEngine.KeyCode
local Vector3 = CS.UnityEngine.Vector3
local Quaternion = CS.UnityEngine.Quaternion
local Physics = CS.UnityEngine.Physics

-- World scale used when the level was baked: 32 map units to the metre.
local SCALE = 1.0 / 32.0

local TICRATE = 35.0
local TIC = 1.0 / TICRATE

-- Thrust per tic in map units. Doom applies forwardmove/sidemove * 2048 in
-- 16.16 fixed point, which is the raw value divided by 32.
local FWD_WALK  = 25.0 / 32.0
local FWD_RUN   = 50.0 / 32.0
local SIDE_WALK = 24.0 / 32.0
local SIDE_RUN  = 40.0 / 32.0

-- Ground friction per tic. Steady state works out to thrust * f / (1 - f),
-- which is about 7.6 units/tic walking and 15.1 running: 264 and 528 units per
-- second. This is what gives the slide when the stick is released.
local FRICTION = 0.90625
local STOPSPEED = 0.0625

-- Vanilla clamps the momentum to MAXMOVE (30 units a tic) on each axis before
-- it moves. Friction really holds the speed on the floor, but the clamp is the
-- only thing holding it in the air - see the run tic below.
local MAXMOVE = 30.0

local GRAVITY = 1.0
local GROUND_STICK = 1.0

-- The tallest step Doom lets the player walk up. The controller is built with
-- no step of its own - Unity's lifts the capsule by the step height, and the
-- 64-unit passages have no room above a 56-unit player for that - so the step
-- is done here, the way P_TryMove does it.
local STEP_HEIGHT = 24.0 * SCALE

-- View bob: amplitude is half of min(speed^2 / 4, MAXBOB), cycling every
-- 20 tics, so a full bob takes about 0.57 s.
local MAXBOB = 16.0
local BOB_TICS = 20.0

-- Doom's angleturn values, converted from binary angles to degrees per tic:
-- 640 and 1280 of a 65536-step circle.
local TURN_WALK = 640.0 * 360.0 / 65536.0
local TURN_RUN = 1280.0 * 360.0 / 65536.0

local DEADZONE = 0.18

-- Reach of the use key, as in the original.
local USE_RANGE = 64.0

-- How far above a moving floor the player can be and still be carried by it.
-- The slack only has to cover the controller's skin width plus one tic of
-- travel (about 6.5 units). A wider margin makes ground that merely sits
-- beside the platform rideable too, and a lift then drags whoever stands
-- next to it down the shaft and flings them forward when it lets go.
local RIDE_TOLERANCE = 8.0
-- Sector bounds are a bounding box, so a small margin keeps the player
-- attached while standing right at an edge. It stays small for the same
-- reason: the floor beside the platform shares its height once the lift
-- has descended, and a wide box would carry the player off that floor.
local RIDE_MARGIN = 4.0

local BTN_A = 0
local BTN_B = 1
local BTN_LB = 4

local world
local playerTf
local camTf
local aimTf                 -- what shots are aimed from: the world's camera, or the head in VR
local vr = false             -- display "scene": the level is drawn around the head (see the VR section)
local VR = {}                -- the VR helpers; one table, because a chunk holds at most 200 locals
local controller
local ccHalfHeight = 0.0
local started = false

local yaw = 0.0
local momX, momZ, momY = 0.0, 0.0, 0.0
local grounded = false
local leveltime = 0
local eyeBase = 0.0
local accum = 0.0

-- Previous position in map units, used to test which lines were crossed.
local prevX, prevY = 0.0, 0.0

-- Use is latched rather than consumed in the frame it was pressed: at high
-- frame rates most frames simulate no tic at all, so a press handled per frame
-- would be dropped before any tic could act on it.
local usePressed = false
local usePending = false

-- EMRAPI.Debug exists only under the editor test host; on the device the
-- member is absent, so every report is guarded and simply does not happen.
local dbg = EMRAPI.Debug
local editorInput = false

----------------------------------------------------------------------
-- level scripting state
----------------------------------------------------------------------

local level          -- data table produced by the baker
local movers = {}    -- obj name -> { tf, start, height, busy, isFloor, bounds }
local tasks = {}     -- active plane animations
local lineState = {} -- per action line: true once used, for one-shot lines
local swAnims = {}   -- switch walls waiting to revert their texture
local message = ""
local messageUntil = 0
local lastAction = "-"

-- The maps the app can start. Filled from the injections, so the list can only
-- ever offer levels whose data actually travelled in the bundle.
local levels = {}
local levelIndex = 1

----------------------------------------------------------------------
-- player state — what the status bar shows
----------------------------------------------------------------------

-- Health, armour and ammo live here, as in the original: the status bar is
-- only a view of this, refreshed through SetValues whenever something moves.
local health = 100
local armor = 0
local backpack = false
local keys = { false, false, false }
local skullKeys = { false, false, false }   -- which of them are skull keys

local weapons = { [1] = true, [2] = true }  -- slots the player owns; 1 fists, 2 pistol
local currentWeapon = 2
local ammo = { bullets = 50, shells = 0, cells = 0, rockets = 0 }
local berserk = false          -- fists hit ten times harder after the pack
-- the pack's deadline tic lives on VR (VR.berserkUntil): the chunk is at the
-- 200-local limit and has no room for a local of its own

-- Per-weapon ammo type, cost per shot, and the order Y walks through.
local WEAPON_AMMO = { [2] = "bullets", [3] = "shells", [4] = "bullets",
                      [5] = "rockets", [6] = "cells",  [7] = "cells" }
local WEAPON_COST = { [1] = 0, [2] = 1, [3] = 1, [4] = 1, [5] = 1, [6] = 1, [7] = 40, [8] = 0 }
local WEAPON_ORDER = { 1, 2, 3, 4, 5, 6, 7, 8 }
local AMMO_MAX = { bullets = 200, shells = 50, cells = 300, rockets = 50 }

-- Tics the weapon is busy after a shot, taken from the original's firing
-- states: the pistol and the chaingun are quick, the shotgun and the rocket
-- launcher slow. Without this the trigger emptied the magazine as fast as the
-- key could be hammered.
-- (the chainsaw's two frames both call A_Saw in the original, so it bites
-- every 4 tics, not every 8: that is what lets it hold a demon off).
local WEAPON_REFIRE = { [1] = 12, [2] = 10, [3] = 32, [4] = 4, [5] = 20, [6] = 3, [7] = 50, [8] = 4 }

-- The firing frames the HUD shows after a shot, as { frame, tics } pairs. The
-- numbers come from the original's state tables, sampled down to the frames
-- Freedoom has: 0 is the idle gun, 1 the first flash or recoil frame. The list
-- running out puts the idle frame back, so every schedule must ADD UP to the
-- weapon's refire above: before, the shotgun's list ended at 16 of 32 tics
-- and the gun sat idle with a dead trigger for half a second, the rocket
-- showed its frame 5 of 20, the BFG 10 of 50. Kept on the refire table so
-- the main chunk gains no more locals.
WEAPON_REFIRE.frames = {
    [1] = { 1, 4, 2, 4, 3, 4 },                 -- fists: PUNG B, C, D (D is a fallback in Freedoom)
    [2] = { 1, 3, 2, 3, 3, 4 },                 -- pistol: PISG B, C, D = 10
    [3] = { 1, 6, 2, 6, 3, 4, 2, 5, 1, 5, 0, 6 }, -- shotgun: pump B, C, D, back C, B, rest = 32
    [4] = { 1, 4 },                             -- chaingun: CHGG B
    [5] = { 1, 20 },                            -- rocket: MISG B (8 flash + 12 fire in the original)
    [6] = { 1, 3 },                             -- plasma: PLSG B
    [7] = { 1, 50 },                            -- BFG: BFGG B held for the whole cycle
    [8] = { 1, 4, 2, 4 },                       -- chainsaw: SAWG A, B = 8 (C/D are the rest poses)
}

-- How long the muzzle flash stays up, from the original's flash states.
-- Freedoom ships one flash lump per gun, so the duration is all that can be
-- kept; it was a flat 4 tics for everything before.
WEAPON_REFIRE.flash = { [2] = 7, [3] = 7, [4] = 10, [5] = 15, [6] = 4, [7] = 17 }

-- Which frame of that list is due `elapsed` tics after the shot.
function WEAPON_REFIRE.frameAt(weapon, elapsed)
    local sched = WEAPON_REFIRE.frames[weapon]
    if sched == nil then return 0 end
    local at = 0
    local i = 1
    while i < #sched do
        if elapsed < at + sched[i + 1] then return sched[i] end
        at = at + sched[i + 1]
        i = i + 2
    end
    return 0
end

local BTN_FIRE = 2
local BTN_NEXT = 3
local BTN_START = 7

-- The numbers above are the Android pad layout. The same Xbox-style buttons
-- arrive under other numbers on iOS (read off a Joy-Con on a phone: A 14, B 13,
-- X 15, Y 12, LB 8, RB 9, Start 0), so the map is picked once at start.
local function applyButtonMap(platform)
    if platform == "ios" then
        BTN_A, BTN_B, BTN_LB = 14, 13, 8
        BTN_FIRE, BTN_NEXT, BTN_START = 15, 12, 0
        VR.k.recenterButton = 9
    end
end

local hudRef                 -- DoomHud received by injection; nil without a HUD
local fxRef                  -- DoomEffects received by injection; nil without effects
local missiles = {}          -- shells in flight, moved on the tic clock
local items = { templates = {} }  -- items still on the floor; templates by name
local flashUntil = 0
local flashState = false
local nextFireTic = 0         -- the weapon is in its firing state until here
-- When the current firing animation started, which weapon it belongs to and
-- which frame the HUD is showing. One table: the main chunk has a local limit.
local weaponAnim = { tic = -1, weapon = 0, shown = 0 }
local firePressed = false
local firePending = false
local cyclePressed = false
local cyclePending = false
local spawnPoint             -- where the run began, for a respawn
local spawnYaw = 0.0         -- and the heading it began on
local respawnTic = 0         -- ticks left on the death pause

local menuRef                -- DoomMenu received by injection; nil without menus
local paused = false
local menuMode = "main"
local navState = 0
local navX = 0
local menuAPressed = false
local menuBPressed = false
local startPressed = false
local startPending = false
local lastMenuButton = -1
local levelFrom = "main"     -- which menu opened the level list

-- Defined with the level loading further down; the menus call it.
local startLevel

----------------------------------------------------------------------
-- weapon sway and screen flashes
----------------------------------------------------------------------

-- Where the weapon in hand sits relative to its resting place, in Doom's screen
-- units (+y downwards): the sway from running plus the kick from firing. The
-- sway is the circle A_WeaponReady draws, at 128 fine-angle steps per tic, with
-- a radius that follows the speed; the kick simply decays every tic, so a shot
-- shoves the gun and it settles back over about a fifth of a second.
local WEAPON_BOB_RATE = 128.0 * 6.2831853 / 8192.0
local WEAPON_BOB_X = 0.22
local WEAPON_BOB_Y = 0.11
local WEAPON_KICK_Y = 3.5
local WEAPON_KICK_DECAY = 0.55

local weaponBobX, weaponBobY = 0.0, 0.0
local kickX, kickY = 0.0, 0.0

-- Changing weapon lowers the gun in hand, swaps, and only then raises the new
-- one - the original's A_Lower/A_Raise pair, both at six screen units a tic,
-- which is about half a second for the 96-unit drop. The gun rides down through
-- the same channel the sway uses, so it leaves the view exactly as it does
-- there, and the trigger is dead until it is back.
local WEAPON_SWITCH_SPEED = 6.0
local WEAPON_SWITCH_DEPTH = 96.0

local switchTo = 0        -- the weapon the change is heading for, 0 when idle
local switchDrop = 0.0    -- how far the gun has been lowered, in screen units

local function pushWeaponMotion()
    if hudRef == nil then return end
    hudRef:SetWeaponMotion(weaponBobX + kickX, weaponBobY + kickY + switchDrop)
end

local function switchingWeapon()
    return switchTo ~= 0 or switchDrop > 0.0
end

-- P_CheckAmmo's preference ladder (p_pspr.c): the first owned weapon that
-- can actually fire, chainsaw before the rocket launcher, BFG only above its
-- 40-cell cost, fists as the terminus. Every rung but the last two requires
-- the ammo to be there, so the choice can never land on the empty gun it was
-- asked to replace and loop.
function WEAPON_REFIRE.autoSwitch()
    if berserk then return end
    local cand
    if weapons[6] and (ammo.cells or 0) > 0 then cand = 6
    elseif weapons[4] and (ammo.bullets or 0) > 0 then cand = 4
    elseif weapons[3] and (ammo.shells or 0) > 0 then cand = 3
    elseif (ammo.bullets or 0) > 0 then cand = 2
    elseif weapons[8] then cand = 8
    elseif weapons[5] and (ammo.rockets or 0) > 0 then cand = 5
    elseif weapons[7] and (ammo.cells or 0) > 40 then cand = 7
    else cand = 1 end
    if cand ~= currentWeapon and cand ~= switchTo then switchTo = cand end
end

-- Advances the change by one tic and reports whether the gun in hand actually
-- changed, which is when the HUD's weapon number has to follow.
local function updateWeaponSwitch()
    if switchTo == 0 then
        if switchDrop > 0.0 then
            switchDrop = switchDrop - WEAPON_SWITCH_SPEED
            if switchDrop < 0.0 then switchDrop = 0.0 end
        end
        return false
    end

    switchDrop = switchDrop + WEAPON_SWITCH_SPEED
    if switchDrop < WEAPON_SWITCH_DEPTH then return false end

    -- Past the bottom: swap here, then the raising half runs with switchTo
    -- cleared.
    switchDrop = WEAPON_SWITCH_DEPTH
    local changed = switchTo ~= currentWeapon
    currentWeapon = switchTo
    switchTo = 0
    return changed
end

-- The screen flashes: one tint at a time, the strongest winning, fading out
-- over about a second and a half. Damage paints the edges of the view red, a
-- key paints them its own colour, anything else picked up paints them gold.
local TINT_FADE = 0.018
local TINT_PICKUP = 0.25
local TINT_KEY = 0.4

local tintR, tintG, tintB, tintA = 1.0, 0.0, 0.0, 0.0

-- In the order the pickups report their key: blue, yellow, red.
local KEY_TINTS = {
    { 0.25, 0.45, 1.00 },
    { 1.00, 0.85, 0.20 },
    { 1.00, 0.20, 0.15 },
}

local function flashTint(r, g, b, a)
    -- A weaker flash does not repaint a stronger one, so a key picked up right
    -- after a hit does not wash the red out.
    if a < tintA then return end
    tintR, tintG, tintB, tintA = r, g, b, a
end

local function updateTint()
    -- The pack's minute runs out on the tic clock: the red pulse and the gun
    -- lock lift together (both read `berserk`), the health it gave stays.
    if berserk and leveltime >= (VR.berserkUntil or 0) then berserk = false end
    if tintA > 0.0 then
        tintA = tintA - TINT_FADE
        if tintA < 0.0 then tintA = 0.0 end
    end
    if hudRef ~= nil then
        -- The berserk orb keeps the screen red while it lasts; a
        -- stronger flash (a hit, a key) may paint over it for a moment.
        if berserk then
            local pulse = 0.24 + 0.08 * math.sin((leveltime or 0) * 0.14)
            if pulse > tintA then
                hudRef:SetTint(0.85, 0.02, 0.02, pulse)
                return
            end
        end
        hudRef:SetTint(tintR, tintG, tintB, tintA)
    end
end

local function button(index)
    return Input.GetKey(KeyCode.__CastFrom(330 + index))
end

-- The menu key is the same physical button on every pad but not the same
-- number: the Android layout calls it 7, iOS 0, and a Joy-Con has reported 16.
-- Instead of trusting one number, look for the first held button that gameplay
-- does not use. Only the menu reads this, so an unknown pad loses no control.
local function menuButton()
    if button(BTN_START) then return BTN_START end
    for i = 0, 19 do
        local used = (i == BTN_A) or (i == BTN_B) or (i == BTN_LB) or
            (i == BTN_FIRE) or (i == BTN_NEXT) or (i == VR.k.recenterButton)
        if not used and i ~= BTN_START and button(i) then return i end
    end
    return nil
end

local function deadzone(v)
    if v > DEADZONE then
        return (v - DEADZONE) / (1.0 - DEADZONE)
    elseif v < -DEADZONE then
        return (v + DEADZONE) / (1.0 - DEADZONE)
    end
    return 0.0
end

-- Cheap pads do not all put the stick on axes 0/1: some clones report the
-- stick on the next pair (JoyX2/JoyY2 in InputManager). Take whichever of the
-- two reads stronger, so a pad whose primary axis is silent still walks.
-- A centred extra axis reads 0, so a normal pad is unaffected.
local function axisBest(primary, alternate)
    local a = Input.GetAxisRaw(primary) or 0.0
    local b = Input.GetAxisRaw(alternate) or 0.0
    if math.abs(b) > math.abs(a) then return b end
    return a
end

local function say(text)
    message = text
    messageUntil = leveltime + 70      -- two seconds
    EMRAPI:Log("[Doom] " .. text)
end

-- Sound. The effects are the WAD's own DS* lumps, converted to WAV and shipped
-- beside the bundle (SoundBaker), so only the VR package carries them. A sound
-- that cannot play is simply skipped: nothing here may stop the game.
local SND = {
    audio = false,        -- the platform has an audio module
    enabled = false,      -- effects switched on (settings + platform)
    wantMusic = false,    -- a level is running and its track should play
    wantTrack = nil,      -- "E1M1", "E1M2" ...
    wantMidi = nil,       -- { path, lump, gen }: a track only the WAD has
    musicGo = nil,        -- the prefab carrying the looping AudioSource
    source = nil,
    track = nil,
    midiKey = nil,        -- lump@path of the rendered track, if one is playing
    midiWait = 0,         -- seconds spent waiting for the renderer's clip
    midiFailed = {},      -- lump@path keys that produced no sound on this device
}
SND.weapon = { [1] = "dspunch", [2] = "dspistol", [3] = "dsshotgn", [4] = "dspistol",
               [5] = "dsrlaunc", [6] = "dsplasma", [7] = "dsbfg", [8] = "dssawhit" }
-- Every effect the port asks for by name; SoundBaker.Export ships the same set.
-- A mod that carries one of these lumps replaces the bundled file (the paths
-- are prepared when a level with mods is built).
SND.names = {
    "dspistol", "dsshotgn", "dsrlaunc", "dsplasma", "dsbfg",
    "dsbarexp", "dsfirxpl", "dsfirsht",
    "dsdoropn", "dsdorcls", "dspstart", "dspstop",
    "dsswtchn", "dsswtchx",
    "dsitemup", "dswpnup", "dsgetpow",
    "dsplpain", "dspldeth", "dsnoway", "dspunch", "dssawhit",
    "dssawup", "dssawidl", "dssawful",
}
-- [name] = absolute path of a mod's own file, or nil for the bundled one.
SND.override = nil

-- Saving. Three slots beside the app; the file keeps where the player stands
-- and what they carry, and the level itself is rebuilt from the WAD or the
-- bundle, so a save outlives the app. The functions are attached below, after
-- the runtime loader they need exists.
local SAVE = { slots = 3 }

-- Settings. The platform has no settings page and the original's options
-- screen did not survive the port, so the ones that matter here are the four
-- the player can feel: music, effects, turning speed and walking speed, plus
-- the music level. They are written beside the app and read before the run.
local SET = {
    music = true, sound = true, musicVolume = 0.6,
    turn = 1.0, move = 1.0,
    -- "ru" or "en"; the interface is drawn from the font atlas, which carries
    -- both alphabets, so switching costs nothing at bake time.
    lang = "ru",
    -- The mod files the player switched on, by name; the order is the order
    -- the files page lists them in, and a later file wins.
    mods = {},
    -- "auto" picks a detail level from the device's memory and cores; the three
    -- explicit values are for a player who knows better than the guess.
    gfx = "auto",
    -- Which MIDI renderer plays WAD music and the baked tracks: "fm" is the
    -- GENMIDI two-operator bank, "soft" the plain oscillator synth.
    midi = "fm",
    -- What the shots follow in VR: "hand" aims from the tracked right hand
    -- (the default with hand tracking), "head" from where the head looks.
    aim = "hand",
    -- Split aiming from gestures: "all" plays as before; "aim" keeps the
    -- hand as the pointer but no gesture fires, walks, uses or switches in
    -- play (the Joy-Con mode: aim with the hand, shoot with the buttons);
    -- "off" ignores the hands everywhere, even for aiming.
    gestures = "all",
    -- Index into VR.NICKS: the deathmatch name, cycled from the MULTIPLAYER
    -- page. Stored as a number so the file needs no escaping.
    nick = 1,
    speeds = { 0.5, 0.75, 1.0, 1.25, 1.5, 1.75, 2.0 },
    file = "doom_settings.txt",
    version = 6,
}

-- Every word the interface says, in both languages. The uppercase forms are
-- written out: Lua's string.upper knows ASCII only, and Doom's screens have no
-- lower case anyway.
local TEXT = {
    ru = {
        main = { "НОВАЯ ИГРА", "НАСТРОЙКИ", "СВОИ WAD", "МОДЫ", "МУЛЬТИПЛЕЕР", "ЧИТАТЬ ЭТО!", "ВЫХОД" },
        pause = { "ПРОДОЛЖИТЬ", "НОВАЯ ИГРА", "НАСТРОЙКИ", "СВОИ WAD", "МОДЫ",
                  "СОХРАНИТЬ", "ЗАГРУЗИТЬ", "ЧИТАТЬ ЭТО!", "ВЫХОД" },
        levels = { "FREEDOOM E1M1", "ТЕСТОВАЯ КАРТА" },
        levelsTitle = "ВЫБЕРИТЕ КАРТУ",
        pauseTitle = "ПАУЗА",
        options = "НАСТРОЙКИ",
        save = "СОХРАНИТЬ ИГРУ",
        load = "ЗАГРУЗИТЬ ИГРУ",
        wads = "ФАЙЛЫ WAD",
        maps = "КАРТЫ",
        mods = "МОДЫ",
        modsTitle = "МОДЫ: A - ВКЛ/ВЫКЛ",
        modOn = "[+] ",
        modOff = "[ ] ",
        noMods = "НЕТ ФАЙЛОВ ДЛЯ МОДОВ",
        noModsHint = "ПОЛОЖИТЕ WAD ИЛИ PK3 В ПАПКУ",
        modsApplied = "СПИСОК МОДОВ",
        noWadFiles = { "ФАЙЛЫ WAD НЕ НАЙДЕНЫ", "ПОЛОЖИТЕ ИХ В ПАПКУ ПРИЛОЖЕНИЯ" },
        cannotOpen = "НЕ ОТКРЫТЬ",
        cannotReadPk3 = "НЕ ЧИТАЕТСЯ PK3",
        noMapsPk3 = { "В ЭТОМ PK3 НЕТ КАРТ" },
        noMapsWad = { "В ЭТОМ WAD НЕТ КАРТ" },
        noMapWad = "В ЭТОМ PK3 НЕТ WAD С КАРТОЙ",
        unpackFailed = "НЕ РАСПАКОВАТЬ КАРТУ",
        needsIwad = "НУЖЕН IWAD",
        noGraphics = { "В ЭТОМ WAD НЕТ ГРАФИКИ", "ДОБАВЬТЕ FREEDOOM1 ИЛИ DOOM" },
        loadFailed = "ОШИБКА ЗАГРУЗКИ",
        died = "ВЫ ПОГИБЛИ",
        killed = "УБИТО %d%%", itemsPct = "ПРЕДМЕТЫ %d%%", time = "ВРЕМЯ %d:%02d", nextMap = "ДАЛЬШЕ",
        slot = "СЛОТ %d", slotEmpty = " - ПУСТО", cancel = "ОТМЕНА",
        anyKey = "ЛЮБАЯ КНОПКА",
        complete = "УРОВЕНЬ ПРОЙДЕН",
        next = "ДАЛЬШЕ",
        loading = "ЗАГРУЗКА",
        about = "LDOOM - FREEDOOM1.WAD",
        music = "МУЗЫКА ", sound = "ЗВУК ", on = "ВКЛ", off = "ВЫКЛ",
        volume = "ГРОМКОСТЬ МУЗЫКИ %d%%",
        turn = "СКОРОСТЬ ПОВОРОТА %d%%",
        move = "СКОРОСТЬ ХОДЬБЫ %d%%",
        language = "ЯЗЫК: %s",
        quality = "ГРАФИКА: %s",
        qualityAuto = "АВТО",
        qualityLow = "НИЗКАЯ",
        qualityMedium = "СРЕДНЯЯ",
        qualityHigh = "ВЫСОКАЯ",
        midiEngine = "ЗВУК MIDI: %s", midiFm = "FM", midiSoft = "SOFT",
        aim = "ПРИЦЕЛ: %s", aimHand = "РУКА", aimHead = "ГОЛОВА",
        gestures = "ЖЕСТЫ: %s", gestAll = "ВСЕ", gestAim = "ТОЛЬКО ПРИЦЕЛ", gestOff = "ВЫКЛ",
        dmTitle = "СМЕРТЕЛЬНЫЙ МАТЧ", dmHost = "СОЗДАТЬ ИГРУ", dmJoin = "ВОЙТИ В ИГРУ",
        dmStart = "СТАРТ", dmWait = "ИГРОКОВ:", dmWaiting = "ЖДАТЬ ХОСТА...",
        dmNoRooms = "КОМНАТ НЕТ", dmErr = "МУЛЬТИПЛЕЕР НЕДОСТУПЕН",
        dmFrag = "ФРАГ!", dmDeath = "ВАС УБИЛИ", dmJoined = "ИГРОК ВОШЁЛ",
        dmScore = "ФРАГИ %d:%d",
        nick = "НИК: %s",
        langName = "РУССКИЙ",
        back = "НАЗАД",
        warnTitle = "УПРАВЛЕНИЕ",
        warning = {
            "ГЕЙМПАД ИЛИ ЖЕСТЫ VR:",
            "ЛЕВАЯ ЛАДОНЬ - ХОД/БЕГ;",
            "ПРАВЫЙ КУЛАК - ОГОНЬ;",
            "ДВА КУЛАКА - СМЕНА ОРУЖИЯ;",
            "OK ДЕРЖАТЬ - СМЕНА ОРУЖИЯ;",
            "OK - ДЕЙСТВИЕ.",
            "В МЕНЮ: ЛАДОНЬ/КУЛАК -",
            "СТРОКИ, OK - ВЫБОР,",
            "ЛАЙК - НАЗАД.",
        },
        ok = "ПОНЯТНО",
    },
    en = {
        main = { "NEW GAME", "OPTIONS", "CUSTOM WAD", "MODS", "MULTIPLAYER", "READ THIS!", "QUIT" },
        pause = { "RESUME", "NEW GAME", "OPTIONS", "CUSTOM WAD", "MODS",
                  "SAVE GAME", "LOAD GAME", "READ THIS!", "QUIT" },
        levels = { "FREEDOOM E1M1", "TEST MAP" },
        levelsTitle = "CHOOSE A MAP",
        pauseTitle = "PAUSED",
        options = "OPTIONS",
        save = "SAVE GAME",
        load = "LOAD GAME",
        wads = "WAD FILES",
        maps = "MAPS",
        mods = "MODS",
        modsTitle = "MODS: A - ON/OFF",
        modOn = "[+] ",
        modOff = "[ ] ",
        noMods = "NO MOD FILES",
        noModsHint = "PUT WAD OR PK3 IN THE APP FOLDER",
        modsApplied = "LOADED MODS",
        noWadFiles = { "NO WAD FILES FOUND", "PUT THEM IN THE APP FOLDER" },
        cannotOpen = "CANNOT OPEN",
        cannotReadPk3 = "CANNOT READ THE PK3",
        noMapsPk3 = { "NO MAPS IN THIS PK3" },
        noMapsWad = { "NO MAPS IN THIS WAD" },
        noMapWad = "THE PK3 HAS NO MAP WAD",
        unpackFailed = "CANNOT UNPACK THE MAP",
        needsIwad = "NEEDS AN IWAD",
        noGraphics = { "THIS WAD HAS NO GRAPHICS", "ADD FREEDOOM1 OR DOOM" },
        loadFailed = "LOAD FAILED",
        died = "YOU DIED",
        killed = "KILLS %d%%", itemsPct = "ITEMS %d%%", time = "TIME %d:%02d", nextMap = "NEXT MAP",
        slot = "SLOT %d", slotEmpty = " - EMPTY", cancel = "CANCEL",
        anyKey = "PRESS ANY KEY",
        complete = "LEVEL COMPLETE",
        next = "NEXT",
        loading = "LOADING",
        about = "LDOOM - FREEDOOM1.WAD",
        music = "MUSIC ", sound = "SOUND ", on = "ON", off = "OFF",
        volume = "MUSIC VOLUME %d%%",
        turn = "TURN SPEED %d%%",
        move = "MOVE SPEED %d%%",
        language = "LANGUAGE: %s",
        quality = "GRAPHICS: %s",
        qualityAuto = "AUTO",
        qualityLow = "LOW",
        qualityMedium = "MEDIUM",
        qualityHigh = "HIGH",
        midiEngine = "MIDI: %s", midiFm = "FM", midiSoft = "SOFT",
        aim = "AIM: %s", aimHand = "HAND", aimHead = "HEAD",
        gestures = "GESTURES: %s", gestAll = "ALL", gestAim = "AIM ONLY", gestOff = "OFF",
        dmTitle = "DEATHMATCH", dmHost = "HOST GAME", dmJoin = "JOIN GAME",
        dmStart = "START", dmWait = "PLAYERS:", dmWaiting = "WAITING FOR HOST...",
        dmNoRooms = "NO ROOMS", dmErr = "MULTIPLAYER UNAVAILABLE",
        dmFrag = "FRAG!", dmDeath = "FRAGGED", dmJoined = "PLAYER JOINED",
        dmScore = "FRAGS %d:%d",
        nick = "NAME: %s",
        langName = "ENGLISH",
        back = "BACK",
        warnTitle = "CONTROLS",
        warning = {
            "GAMEPAD OR VR GESTURES:",
            "LEFT PALM - WALK/RUN;",
            "RIGHT FIST - FIRE;",
            "TWO FISTS - NEXT WEAPON;",
            "HOLD OK - NEXT WEAPON;",
            "OK - USE.",
            "IN MENUS: PALM/FIST MOVE,",
            "OK CONFIRMS, LIKE - BACK.",
        },
        ok = "OK",
    },
}

function TEXT.cur()
    return TEXT[SET.lang] or TEXT.ru
end

function SET.load()
    local version = 0
    pcall(function()
        local path = CS.System.IO.Path.Combine(
            CS.UnityEngine.Application.persistentDataPath, SET.file)
        if not CS.System.IO.File.Exists(path) then return end
        local text = CS.System.IO.File.ReadAllText(path)
        for key, value in text:gmatch("([%w_]+)=([^\r\n]+)") do
            if key == "version" then version = tonumber(value) or 0
            elseif key == "music" then SET.music = value == "1"
            elseif key == "sound" then SET.sound = value == "1"
            elseif key == "musicVolume" then SET.musicVolume = tonumber(value) or SET.musicVolume
            elseif key == "turn" then SET.turn = tonumber(value) or SET.turn
            elseif key == "move" then SET.move = tonumber(value) or SET.move
            elseif key == "lang" then SET.lang = value == "en" and "en" or "ru"
            elseif key == "gfx" then
                if value == "low" or value == "medium" or value == "high" then
                    SET.gfx = value
                else
                    SET.gfx = "auto"
                end
            elseif key == "midi" then SET.midi = value == "soft" and "soft" or "fm"
            elseif key == "aim" then SET.aim = value == "head" and "head" or "hand"
            elseif key == "gestures" then
                if value == "aim" or value == "off" then SET.gestures = value
                else SET.gestures = "all" end
            elseif key == "nick" then
                local n = tonumber(value)
                if n ~= nil and n >= 1 then SET.nick = math.floor(n) end
            elseif key == "mods" then
                SET.mods = {}
                for name in value:gmatch("[^|]+") do
                    SET.mods[#SET.mods + 1] = name
                end
            end
        end
    end)
    -- Files written before the version line could keep the game silent with no
    -- way for the player to know why (the old options page was easy to leave
    -- with effects off). Such a file is upgraded once: the game starts audible
    -- and the player can turn it off again, which then sticks.
    if version < SET.version then
        SET.sound = true
        SET.music = true
        SET.save()
    end
    SET.musicVolume = math.max(0.0, math.min(1.0, SET.musicVolume))
    SET.turn = math.max(0.5, math.min(2.0, SET.turn))
    SET.move = math.max(0.5, math.min(2.0, SET.move))
    if SET.midi ~= "soft" then SET.midi = "fm" end
    if SET.aim ~= "head" then SET.aim = "hand" end
    if SET.gestures ~= "aim" and SET.gestures ~= "off" then SET.gestures = "all" end
    if SET.nick == nil or SET.nick < 1 then SET.nick = 1 end
    if VR.NICKS ~= nil and SET.nick > #VR.NICKS then SET.nick = 1 end
end

function SET.save()
    pcall(function()
        local path = CS.System.IO.Path.Combine(
            CS.UnityEngine.Application.persistentDataPath, SET.file)
        CS.System.IO.File.WriteAllText(path, string.format(
            "version=%d\nmusic=%d\nsound=%d\nmusicVolume=%.2f\nturn=%.2f\nmove=%.2f\nlang=%s\ngfx=%s\nmidi=%s\naim=%s\ngestures=%s\nnick=%d\nmods=%s\n",
            SET.version,
            SET.music and 1 or 0, SET.sound and 1 or 0,
            SET.musicVolume, SET.turn, SET.move, SET.lang, SET.gfx, SET.midi,
            SET.aim, SET.gestures, SET.nick or 1, table.concat(SET.mods or {}, "|")))
    end)
end

-- What the options page prints; built from the values in force, so a change is
-- visible on the same frame.
function SET.labels()
    local t = TEXT.cur()
    local quality = ({ auto = t.qualityAuto, low = t.qualityLow,
                       medium = t.qualityMedium, high = t.qualityHigh })[SET.gfx]
    return {
        t.music .. (SET.music and t.on or t.off),
        t.sound .. (SET.sound and t.on or t.off),
        string.format(t.volume, math.floor(SET.musicVolume * 100.0 + 0.5)),
        string.format(t.turn, math.floor(SET.turn * 100.0 + 0.5)),
        string.format(t.move, math.floor(SET.move * 100.0 + 0.5)),
        string.format(t.language, SET.lang == "ru" and t.langName or "ENGLISH"),
        string.format(t.quality, quality or t.qualityAuto),
        string.format(t.midiEngine, SET.midi == "soft" and t.midiSoft or t.midiFm),
        string.format(t.aim, SET.aim == "head" and t.aimHead or t.aimHand),
        string.format(t.gestures, ({ all = t.gestAll, aim = t.gestAim, off = t.gestOff })[SET.gestures] or t.gestAll),
        t.back,
    }
end

function SET.cycle(list, value, dir)
    local at = 1
    for i = 1, #list do
        if math.abs(list[i] - value) < 0.001 then at = i end
    end
    at = at + (dir < 0 and -1 or 1)
    if at > #list then at = 1 elseif at < 1 then at = #list end
    return list[at]
end

-- One step of one row. BACK returns false and is handled by the menu.
function SET.step(row, dir)
    if row == 0 then SET.music = not SET.music
    elseif row == 1 then SET.sound = not SET.sound
    elseif row == 2 then
        SET.musicVolume = SET.musicVolume + (dir < 0 and -0.1 or 0.1)
        if SET.musicVolume < -0.001 then SET.musicVolume = 1.0
        elseif SET.musicVolume > 1.001 then SET.musicVolume = 0.0 end
        SET.musicVolume = math.floor(SET.musicVolume * 10.0 + 0.5) / 10.0
    elseif row == 3 then SET.turn = SET.cycle(SET.speeds, SET.turn, dir)
    elseif row == 4 then SET.move = SET.cycle(SET.speeds, SET.move, dir)
    elseif row == 5 then SET.lang = SET.lang == "ru" and "en" or "ru"
    elseif row == 6 then
        local order = { "auto", "low", "medium", "high" }
        local at = 1
        for i = 1, #order do if order[i] == SET.gfx then at = i end end
        at = at + (dir < 0 and -1 or 1)
        if at > #order then at = 1 elseif at < 1 then at = #order end
        SET.gfx = order[at]
    elseif row == 7 then
        -- The MIDI engine is a toggle: stop the current track so SET.apply's
        -- tickMusic restarts it through the other engine (from the top).
        SET.midi = SET.midi == "soft" and "fm" or "soft"
        SND.midiFailed = {}
        SND.stopMusic()
    elseif row == 8 then
        -- Hand aiming is the VR default; the head option is for a player
        -- without hand tracking or who prefers the classic look direction.
        SET.aim = SET.aim == "head" and "hand" or "head"
    elseif row == 9 then
        -- Split aiming from gestures: the right hand can stay the pointer
        -- while the pad does everything else (Joy-Con play: aim with the
        -- hand, shoot with the buttons), or the hands can be ignored
        -- entirely - not even hand aim.
        local order = { "all", "aim", "off" }
        local at = 1
        for i = 1, #order do if order[i] == SET.gestures then at = i end end
        at = at + (dir < 0 and -1 or 1)
        if at > #order then at = 1 elseif at < 1 then at = #order end
        SET.gestures = order[at]
    else return false end
    SET.apply()
    SET.save()
    return true
end

-- The options page has ten settings and BACK under them.
SET.rows = 10

function SET.apply()
    SND.enabled = SND.audio and SET.sound
    if SND.source ~= nil then
        pcall(function() SND.source.volume = SET.musicVolume end)
    end
    if not SET.music then SND.stopMusic()
    elseif SND.wantMusic then SND.tickMusic(0) end
    if VR.applyQuality ~= nil then VR.applyQuality() end
end

-- A sound that belongs to the player: shots, pickups, pain, the menu.
function SND.play(name)
    if not SND.enabled or name == nil then return end
    local custom = SND.override ~= nil and SND.override[name] or nil
    local ok, err
    if custom ~= nil then
        ok, err = pcall(function() EMRAPI.Audio:Play(custom) end)
    end
    if custom == nil or not ok then
        ok, err = pcall(function() EMRAPI.Audio:Play("sounds/" .. name .. ".wav") end)
    end
    -- Silence on the device with no trace in the log is impossible to chase;
    -- one line the first time a file will not play is enough to find it.
    if not ok and not SND.warned then
        SND.warned = true
        EMRAPI:LogWarning("[Doom] sound " .. name .. " failed: " .. tostring(err))
    end
end

-- A sound that belongs to a place: a door, a lift, a switch, a blast.
-- These used to go through the positional PlayAtPoint call, and on the device
-- they were silent while gunshots (the flat call) played fine: the positional
-- call is accepted but produces nothing on some builds, and in 2D screen mode
-- the world is parked far below the head, so the source sits kilometres from
-- the ear. A door you can hear without direction beats a door you cannot hear
-- at all, so place sounds take the flat call like everything else.
function SND.atPoint(name, p)
    if not SND.enabled or name == nil then return end
    SND.play(name)
end

function SND.at(name, tf)
    if not SND.enabled or tf == nil then return end
    pcall(function() SND.atPoint(name, tf.position) end)
end

-- The level's music. EMRAPI.Audio can only fire a file once, with no loop, no
-- stop and no volume, so each baked track is a prefab with an AudioSource
-- (MusicBaker.BuildPrefabs) and Lua owns it: one instance at a time, looping,
-- under the menu and through the pause screen, silent in the main menu.
function SND.startMusic(name)
    if not SND.audio or not SET.music or name == nil then return end
    if SND.track == name and SND.source ~= nil and SND.midiKey == nil then return end
    SND.stopMusic()
    pcall(function()
        -- The soft engine's prefabs travel beside the FM ones; a package
        -- baked before they existed falls back to FM rather than silence.
        local prefix = SET.midi == "soft" and "DoomMusicSoft_" or "DoomMusic_"
        local go = EMRAPI.Bundle:Instantiate(prefix .. name)
        if go == nil and prefix ~= "DoomMusic_" then go = EMRAPI.Bundle:Instantiate("DoomMusic_" .. name) end
        if go == nil then return end
        local source = go:GetComponent("AudioSource")
        if source == nil or source:Equals(nil) then
            VR.discard(go)
            return
        end
        source.loop = true
        source.volume = SET.musicVolume
        source:Play()
        SND.musicGo, SND.source, SND.track = go, source, name
    end)
end

-- The AudioSource behind the music: a stopped or destroyed one reads as null
-- only through Equals(nil) in xLua.
function SND.alive()
    return SND.source ~= nil and not SND.source:Equals(nil)
end

-- A track that only the player's own WAD carries (a MIDI or MUS lump): there
-- is no prefab for it, so C# renders it into an AudioClip and loops it the
-- same way. `gen` is the other WAD of the pair, where GENMIDI may live.
-- Returns false when the WAD's own track cannot be rendered, so the caller can
-- fall back to a bundled prefab instead of leaving the map silent.
function SND.startMidi(path, lump, gen)
    if not SND.audio or not SET.music or path == nil or lump == nil then return false end
    -- The engine is part of the key: a track that failed under one engine
    -- must not stay blacklisted under the other.
    local key = lump .. "@" .. path .. "#" .. SET.midi
    if SND.midiKey == key and SND.alive() then return true end
    SND.stopMusic()
    SND.midiWait = 0

    local ok, source = pcall(function()
        return CS.DoomEtmr.Runtime.DoomMusicPlayer.Play(path, lump, gen, SET.musicVolume, SET.midi)
    end)
    if not ok then
        SND.midiKey = key                 -- remembered: no retry every tick
        EMRAPI:LogWarning("[Doom] cannot play " .. key .. ": " .. tostring(source))
        return false
    end
    if source == nil or source:Equals(nil) then
        SND.midiKey = key
        EMRAPI:LogWarning("[Doom] no clip for " .. key .. "; the bundled track will play")
        return false
    end

    SND.musicGo = source.gameObject
    SND.source, SND.track, SND.midiKey = source, lump, key
    return true
end

function SND.stopMusic()
    local go, source = SND.musicGo, SND.source
    SND.musicGo, SND.source, SND.track, SND.midiKey = nil, nil, nil, nil
    SND.midiWait = 0
    if source ~= nil then pcall(function() source:Stop() end) end
    if go ~= nil then VR.discard(go) end
end

-- Whether the renderer has attached its clip yet: the worker thread needs a
-- moment, and a clip that never arrives means the map would stay silent.
function SND.hasClip()
    if not SND.alive() then return false end
    local ok, clip = pcall(function() return SND.source.clip end)
    if not ok or clip == nil then return false end
    local okNull, isNull = pcall(function() return clip:Equals(nil) end)
    return okNull and not isNull
end

function SND.tickMusic(dt)
    if not SND.audio then return end
    if not (SET.music and SND.wantMusic) then
        SND.stopMusic()
        return
    end

    local midi = SND.wantMidi
    if midi ~= nil then
        local key = midi.lump .. "@" .. midi.path .. "#" .. SET.midi
        if SND.midiKey ~= key and not SND.midiFailed[key] then
            if not SND.startMidi(midi.path, midi.lump, midi.gen) then
                SND.midiFailed[key] = true
            end
        end
        if SND.midiKey == key then
            -- The track is rendered on a worker thread; if no clip arrives in
            -- a few seconds, fall back to a bundled one instead of silence.
            if not SND.hasClip() then
                SND.midiWait = SND.midiWait + (dt or 0)
                -- Rendering a long track on a phone takes longer than this
                -- used to allow, and giving up early pinned the map to the
                -- bundled fallback for the whole session (see loadWorld).
                if SND.midiWait > 12.0 then
                    SND.midiFailed[key] = true
                    EMRAPI:LogWarning("[Doom] no clip for " .. key .. "; the bundled track plays")
                    SND.stopMusic()
                end
            end
            if SND.midiKey ~= nil then return end
        end
    end

    local track = SND.wantTrack
    if track == nil and midi ~= nil then track = VR.bundledMusic(VR.curMap) end
    if track ~= nil then
        if SND.track ~= track or SND.midiKey ~= nil then SND.startMusic(track) end
    elseif SND.midiKey ~= nil then
        SND.stopMusic()
    end
end

----------------------------------------------------------------------
-- items, weapons and damage
----------------------------------------------------------------------

local function ammoMax(at)
    local m = AMMO_MAX[at] or 0
    if backpack then m = m * 2 end
    return m
end

-- Reflects the player's state on the status bar. The ammo well shows the ammo
-- the weapon in hand actually fires, as in the original, and the key boxes
-- follow what has been picked up.
local function pushHud()
    if hudRef == nil then return end
    -- The fists and the chainsaw fire no ammo, and the original leaves the
    -- ammo well blank for them; -1 tells the HUD to hide it.
    local at = WEAPON_AMMO[currentWeapon]
    hudRef:SetValues(health, at ~= nil and (ammo[at] or 0) or -1, armor, currentWeapon)
    hudRef:SetKeys(keys[1], keys[2], keys[3], skullKeys[1], skullKeys[2], skullKeys[3])
end

local function giveAmmo(at, amount)
    local m = ammoMax(at)
    if (ammo[at] or 0) >= m then return false end
    ammo[at] = math.min((ammo[at] or 0) + amount, m)
    return true
end

-- Applies one item. False means the original would leave it on the floor:
-- already full, weapon already held, and so on.
local function takeItem(def)
    local kind = def.kind

    -- The berserk orb: 60 seconds of tenfold fists. It adds 200 health (up to
    -- 200), gives the fists, locks the gun in hand to them and keeps the view
    -- red; when the minute runs out all of that lifts at once (the health
    -- stays), and the pack can be taken again.
    if def.name == "berserk" then
        if berserk then return false end
        berserk = true
        VR.berserkUntil = leveltime + 60.0 * TICRATE
        health = math.min(health + 200, 200)
        weapons[1] = true
        if currentWeapon ~= 1 then switchTo = 1 end
        SND.play("dsgetpow")
        say("picked up berserk")
        pushHud()
        return true
    end

    if kind == "ammo" then
        if not giveAmmo(def.ammo, def.amount) then return false end

    elseif kind == "health" then
        -- The +1 bottles stack past 100 and keep going to 200, which is what
        -- the original lets them do. Medikits and stimpacks only top the bar up
        -- to 100, and the sphere and berserk add from wherever it stands.
        local cap
        if def.amount >= 100 then cap = 200
        elseif def.amount <= 1 then cap = 200
        else cap = 100 end
        if health >= cap then return false end
        health = math.min(health + def.amount, cap)

    elseif kind == "armor" then
        -- Armour shards are the +1 pickup and stack to 200 as well; the green
        -- and blue vests set the bar to their own value instead of adding.
        if def.amount >= 100 then
            if armor >= def.amount then return false end
            armor = def.amount
        else
            if armor >= 200 then return false end
            armor = math.min(armor + def.amount, 200)
        end

    elseif kind == "weapon" then
        if weapons[def.weapon] then
            -- Already owned: the ammo bonus IS the pickup (P_GiveWeapon gives
            -- the ammo first and the weapon second). It is consumed iff the
            -- ammo was accepted; a full magazine, or the chainsaw (which has
            -- no ammo type), leaves the thing lying there.
            if not giveAmmo(def.ammo, def.amount) then return false end
        else
            weapons[def.weapon] = true
            -- Picking one up selects it the way the number keys do: the gun in hand
            -- goes down, the new one comes up. Deciding here would have the swap
            -- happen mid-air instead.
            -- While the berserk orb is active the gun is locked to the fists.
            if not berserk and def.weapon ~= currentWeapon and def.weapon ~= switchTo then switchTo = def.weapon end
            giveAmmo(def.ammo, def.amount)
        end

    elseif kind == "key" then
        keys[def.key + 1] = true
        if string.find(def.name, "skull") ~= nil then skullKeys[def.key + 1] = true end

    elseif kind == "backpack" then
        if backpack then return false end
        backpack = true
        for at in pairs(AMMO_MAX) do giveAmmo(at, 10) end

    end

    -- Pickups flash the edges of the view, as the original's palette does: gold
    -- for most things, the key's own colour for a key.
    if kind == "key" then
        local c = KEY_TINTS[def.key + 1]
        if c ~= nil then flashTint(c[1], c[2], c[3], TINT_KEY) end
    else
        flashTint(1.0, 0.85, 0.25, TINT_PICKUP)
    end

    if kind == "weapon" then SND.play("dswpnup")
    elseif kind == "powerup" then SND.play("dsgetpow")
    else SND.play("dsitemup") end

    say("picked up " .. def.name)
    pushHud()
    return true
end

local function takeDamage(amount)
    if amount <= 0 or respawnTic > 0 then return end
    if VR.death ~= nil and VR.death.active then return end

    -- Armour soaks a third of the hit, the way green armour does.
    local hurt = amount
    if armor > 0 then
        local absorbed = math.floor(amount / 3)
        if absorbed > armor then absorbed = armor end
        armor = armor - absorbed
        hurt = amount - absorbed
    end

    health = health - hurt
    if health < 0 then health = 0 end
    pushHud()

    -- Red edges, deepening with the hit, exactly what the original's damage
    -- palette does. Follows what got through the armour rather than the
    -- nominal damage, so a hit the armour ate does not scream.
    flashTint(1.0, 0.06, 0.04, math.min(0.6, 0.28 + hurt * 0.006))

    if health <= 0 then
        health = 0
        if playerTf ~= nil then
            local lp = playerTf.localPosition
            EMRAPI:Log(string.format("[Doom] died: %d damage at (%.1f, %.1f)",
                amount, lp.x / SCALE, lp.z / SCALE))
        end
        say("you died")
        SND.play("dspldeth")
        -- The original drops the eye to the floor as the body falls. The
        -- platform camera cannot be lowered by moving the body in VR (the
        -- world is placed round the head every frame), so the drop and the
        -- roll are offsets the placement code applies instead.
        if VR.death == nil or not VR.death.active then
            VR.beginDeath(ccHalfHeight + eyeBase - 0.08, 28.0)
        end
    else
        SND.play("dsplpain")
    end
end

local function respawn()
    health = 100
    armor = 0
    if spawnPoint ~= nil and playerTf ~= nil then
        -- The body carries a CharacterController and that keeps its own copy of
        -- where it stands: move the transform behind its back and the first
        -- Move drags it back to the death spot, so the player's health came
        -- back while the corpse stayed in the acid. The controller is off for
        -- the jump, the physics scene is told, and only then does it walk.
        if controller ~= nil then pcall(function() controller.enabled = false end) end
        playerTf.localPosition = spawnPoint
        yaw = spawnYaw
        playerTf.localRotation = Quaternion.Euler(0.0, yaw, 0.0)
        momX, momZ, momY = 0.0, 0.0, 0.0
        pcall(function() Physics.SyncTransforms() end)
        if controller ~= nil then pcall(function() controller.enabled = true end) end
        if vr and not VR.screen and not VR.flat then VR.place() end
        VR.billboards()
    end
    pushHud()
end

-- Convex test against a flat {x1,y1,x2,y2,...} polygon: every edge has to
-- keep the point on its left.
local function insidePoly(poly, x, y)
    local n = #poly
    local i = 1
    while i <= n do
        local px, py = poly[i], poly[i + 1]
        local j = i + 2
        if j > n then j = 1 end
        local qx, qy = poly[j], poly[j + 1]
        if (qx - px) * (y - py) - (qy - py) * (x - px) < -0.05 then return false end
        i = i + 2
    end
    return true
end

----------------------------------------------------------------------
-- shots
----------------------------------------------------------------------

-- How far a shot reaches: Doom's own 2048 units, which is 64 m.
local HITSCAN_RANGE = 2048.0 * SCALE

-- Doom's projectiles: the speed each travels at, in units a tic, and the kind
-- the effect component knows it by. The launcher, the plasma gun and the BFG
-- throw one; the other three are hitscans that leave a puff where they land.
local MISSILE_SPEED = { [5] = 20.0, [6] = 25.0, [7] = 25.0 }
local MISSILE_KIND  = { [5] = 0, [6] = 1, [7] = 2 }

-- Long enough to cross the biggest map and then some: a shell that has met
-- nothing by then goes, rather than flying forever.
local MISSILE_TICS = 200

-- Where a shell leaves the eye, in map units. The original spawns its missiles
-- a little ahead of the player; this also clears the capsule, so the first
-- thing a shell can meet is a wall rather than its owner.
local MISSILE_LEAD = 20.0

-- The shotgun's spread is the original's seven pellets, the chaingun is one
-- shot with the same wobble holding the trigger down gives it.
local SHOTGUN_PELLETS = 7
local SHOTGUN_SPREAD = 11.2      -- degrees across the whole pattern
local CHAINGUN_SPREAD = 5.6

-- A direction turned `degrees` to one side of `fwd`, about the vertical axis.
local function spreadDir(fwd, degrees)
    local a = degrees * 0.0174532925
    local c, s = math.cos(a), math.sin(a)
    return Vector3(fwd.x * c + fwd.z * s, fwd.y, -fwd.x * s + fwd.z * c)
end

-- Where the line a shot travels meets the level, or nil when it runs the whole
-- way without meeting anything. The player's own capsule is skipped: a shot
-- leaves the eye, which sits inside it.
local function shotHit(from, to)
    local delta = to - from
    local dist = delta.magnitude
    if dist < 0.0001 then return nil end

    local hits = Physics.RaycastAll(from, delta / dist, dist)
    local point, best = nil, dist
    for i = 0, hits.Length - 1 do
        local hit = hits[i]
        -- The player's own capsule is skipped. It is compared by reference
        -- rather than looked up by name: a component the object does not have
        -- comes back as a wrapper, not as nil, so `== nil` would never be true
        -- and the shot would pass through the wall behind the player instead.
        if hit.distance < best and hit.collider ~= controller then
            best = hit.distance
            point = hit.point
        end
    end
    return point
end

-- Monsters: animated billboards baked from the WAD (POSS/SPOS/TROO/CPOS).
-- The baker and rtlevel write the same fields into LEVEL.things: frames, the
-- 1-based state lists, radius and height. Here they get a small state machine:
-- wake on sight, walk at the map's speed, fire a hitscan (an imp bites when it
-- is close), flinch, and fall through the death frames once.
local MON = { list = {} }

-- Distances are metres: `sight` is how far it notices the player, `stand` is
-- where it stops to shoot, `reach` is the longest shot (an imp bites instead).
-- `speed` stays in map units, as in Doom, where it is spent once per walk
-- STATE, not once per tic: the walk divides it by `walkTics` (the tics of one
-- state in the original's table), and a frame is two states long. Troops run
-- 8 states x 4 tics (frame 8, 2 u/tic), shotgun/chaingunners 8 x 3 (frame 6,
-- 2.67 u/tic), the demon 8 x 2 (frame 4, 5 u/tic). One tempo for all types
-- made the shotgunner trot at +50% frame rate and -25% speed.
MON.stats = {
    -- Pain chances are the original's painchance out of 256 (info.c): a demon
    -- flinches on 180/256 of hits, which is what lets the saw hold it off; the
    -- old 0.35 let pinkies keep biting straight through it.
    POSS = { health = 20, speed = 8, walkTics = 4, reach = 14, stand = 6.5, sight = 20, hit = 5,  cooldown = 34, pain = 0.78 },
    SPOS = { health = 30, speed = 8, walkTics = 3, reach = 12, stand = 6.5, sight = 20, hit = 9,  cooldown = 54, pain = 0.66 },
    CPOS = { health = 70, speed = 8, walkTics = 3, reach = 16, stand = 9.0, sight = 22, hit = 4,  cooldown = 30, pain = 0.78 },
    TROO = { health = 60, speed = 8, walkTics = 4, reach = 16, stand = 9.0, sight = 20, hit = 9,  cooldown = 46, pain = 0.78,
             melee = 2.5, missile = 3, missileSpeed = 10, missileHit = 12 },
    -- The demon (Pinky) bites and nothing else: it closes to arm's length and
    -- the hit lands whenever the player is still there, as A_SargAttack does.
    SARG = { health = 150, speed = 10, walkTics = 2, reach = 2.0, stand = 1.7, sight = 20, hit = 12, cooldown = 26, pain = 0.70,
             meleeOnly = true },
    -- The explosive barrel is a monster only so the shot tests can see it:
    -- 20 health, no walk, no attack, no pain. When the death frame ends the
    -- blast runs (MON.explode) and can set off the barrels around it.
    BAR1 = { health = 20, speed = 0, reach = 0, stand = 0, sight = 0, hit = 0, cooldown = 0, pain = 0,
             barrel = true },
}

-- Doom's A_BarrelExplode: 128 points at the centre, 128 map units across,
-- falling off linearly to nothing at the edge. The radius is in metres here.
MON.BARREL_DAMAGE = 128
MON.BARREL_RADIUS = 128 * SCALE

MON.WALK_TICS = 4 -- default walk-state tics for a type that does not name its own
MON.MIN_RANGE = 4.0

-- Doom's monsters step off nothing: a drop ahead may be at most 24 map units,
-- or they stay put. `FALL_STEP` is how far a body that did end up in the air
-- comes down per tic; `FLOOR_REACH` is how deep a pit the ground ray follows.
MON.MAXDROP = 24.0 * SCALE
MON.FALL_STEP = 0.35
MON.FLOOR_REACH = 8.0

-- How far off the crosshair a monster may be for a bullet to be pulled onto it:
-- the horizontal cone is cos 6°, and the vertical allowance is a slope of 0.50
-- (about 27°), wide enough for a body well above or below a level view. A
-- single 3D cone would reject those before the vertical check ever sees them.
MON.AIM_CONE = 0.9945
MON.AIM_SLOPE = 0.50

-- The imp's ranged attack. The fireball leaves the eye, wobbles a few degrees
-- in yaw (Doom aims exactly, but a little spread keeps it dodgeable) and runs
-- at 10 map units a tic, the original's MT_TROOPSHOT speed. The player's body
-- is a 0.5 m-radius cylinder round the eye height; a hit costs 12, Doom's
-- 3..24 fireball damage rounded.
MON.MISSILE_SPREAD = 5.0
MON.MELEE_RANGE = 1.8      -- how far a fist reaches, about Doom's MELEERANGE
MON.PLAYER_HIT_RADIUS = 0.5

MON.damage = 8          -- one player bullet or pellet
MON.missileDamage = 110 -- a rocket or a plasma bolt

-- Stands a thing on the floor physics actually has under it, not on the floor
-- the map data promised. The baked geometry and the colliders agree in the
-- editor, but a device build can disagree by a plane; a body in the air or
-- sunk into the floor is then a snap away. The thing's own capsule and the
-- player's are skipped; the first hit below the starting point wins.
-- Is this collider a monster/barrel capsule? XLua hands back a null-object
-- WRAPPER for a missing component, never real nil, so the obvious
-- `GetComponent(...) == nil` test is forever false - that one-liner against
-- MeshCollider hits is how monsters came to see and shoot through every
-- wall in step 48 (the same trap shotHit's comment warns about). Ask the
-- type by name instead: level geometry is never a CapsuleCollider.
function MON.isBodyCapsule(c)
    return c ~= nil and tostring(c:GetType().Name) == "CapsuleCollider"
end

function MON.snapToFloor(tf, skip)
    local p = tf.localPosition
    local from = world.transform:TransformPoint(Vector3(p.x, p.y + 1.8, p.z))
    local hits = Physics.RaycastAll(from, Vector3(0.0, -1.0, 0.0), 4.0)
    local best = nil
    for i = 0, hits.Length - 1 do
        local hit = hits[i]
        local c = hit.collider
        if c ~= skip and c ~= controller and (best == nil or hit.distance < best) then
            best = hit.distance
        end
    end
    if best == nil then return false end
    local at = world.transform:InverseTransformPoint(from - Vector3(0.0, best, 0.0))
    tf.localPosition = Vector3(p.x, at.y, p.z)
    return true
end

-- Pushes a spawned body out of whatever it was placed overlapping: a thing
-- can sit exactly on a sector boundary (a stair edge, a vine line) with its
-- capsule through the neighbouring wall. A fan of short rays at two heights
-- (low, for step faces; mid-body) finds the nearest surface closer than the
-- radius and steps the body back out of it, a few passes joined by a floor
-- snap. Only the level's own geometry pushes; other monsters do not, so a
-- crowded spawn is left where the map put it.
function MON.depenetrate(tf, radius, height)
    if tf == nil or radius == nil then return end
    local own = tf:GetComponent("CapsuleCollider")
    for _ = 1, 3 do
        local pushed = false
        for _, hy in ipairs({ 0.15, (height or radius * 2) * 0.5, (height or radius * 2) * 0.85 }) do
            for k = 0, 31 do
                local p = tf.position
                local a = k * math.pi / 16
                local dir = Vector3(math.cos(a), 0.0, math.sin(a))
                local hits = Physics.RaycastAll(
                    Vector3(p.x, p.y + hy, p.z), dir, radius + 0.1)
                for i = 0, hits.Length - 1 do
                    local hit = hits[i]
                    local c = hit.collider
                    if c ~= own and c ~= controller and not MON.isBodyCapsule(c) then
                        local depth = (radius + 0.05) - hit.distance
                        if depth > 0.005 then
                            local now = tf.position
                            tf.position = Vector3(now.x - dir.x * depth, now.y,
                                                  now.z - dir.z * depth)
                            pushed = true
                        end
                        break
                    end
                end
            end
        end
        MON.snapToFloor(tf, own)
        if not pushed then break end
    end
end

function MON.setup()
    MON.list = {}
    if level == nil or level.things == nil or world == nil then return end

    local root = world.transform
    for _, def in ipairs(level.things) do
        if def.kind == "monster" then
            local tf = root:Find(def.obj)
            if tf ~= nil then
                MON.snapToFloor(tf, tf:GetComponent("CapsuleCollider"))
                -- Out of the wall it may have spawned into, then re-stand on
                -- the floor there; the def follows so placement checks and
                -- drops stay where the body actually is.
                MON.depenetrate(tf, (def.radius or 20) * SCALE, (def.height or 56) * SCALE)
                def.x, def.y = tf.localPosition.x / SCALE, tf.localPosition.z / SCALE
                local frames = {}
                local first = nil
                for _, name in ipairs(def.frames or {}) do
                    local child = tf:Find(name)
                    if child ~= nil then
                        frames[name] = child
                        if first == nil then first = name end
                    end
                end
                if first ~= nil then
                    -- The builder lights the first frame; if it is missing,
                    -- hide everything and show the first one that exists.
                    for name, child in pairs(frames) do
                        child.gameObject:SetActive(name == first)
                    end

                    local names = function(list)
                        local out = {}
                        for i, idx in ipairs(list or {}) do
                            out[i] = (def.frames and def.frames[idx]) or first
                        end
                        return out
                    end

                    MON.list[#MON.list + 1] = {
                        tf = tf, frames = frames, def = def,
                        stats = MON.stats[def.sprite] or MON.stats.POSS,
                        health = (MON.stats[def.sprite] or MON.stats.POSS).health,
                        radius = (def.radius or 20) * SCALE,
                        height = (def.height or 56) * SCALE,
                        walk = names(def.walk), attack = names(def.attack),
                        pain = names(def.pain), death = names(def.death),
                        collider = tf:GetComponent("CapsuleCollider"),
                        go = tf.gameObject,
                        -- The way the map placed it. Doom's idle monster only
                        -- notices a player in front of it, so this angle is what
                        -- keeps a room behind its back asleep.
                        angle = (def.angle or 0) % 360,
                        shown = first, anim = nil, mode = "idle",
                        awake = false, dying = false, dead = false,
                        cooldown = 0, losTic = -100, los = false, fallTic = -100,
                        reaction = 0,
                        -- Even/odd tic offset for the sleeping sight scan.
                        off = #MON.list % 2,
                    }
                end
            end
        end
    end
    EMRAPI:Log("[Doom] " .. #MON.list .. " monsters in the level")
end

function MON.show(mon, name)
    if name == nil or mon.shown == name then return end
    -- A frame the WAD does not carry must not blank the monster: check the
    -- new one exists before hiding the one on screen.
    local new = mon.frames[name]
    if new == nil then return end
    local old = mon.shown and mon.frames[mon.shown]
    if old ~= nil then old.gameObject:SetActive(false) end
    new.gameObject:SetActive(true)
    mon.shown = name
end

-- Steps a non-looping frame list; `done` runs on its last frame. Walking lists
-- loop and are restarted by MON.walk, so they never reach `done`.
function MON.step(mon)
    local anim = mon.anim
    if anim == nil then return end
    anim.tic = anim.tic + 1
    if anim.tic < anim.dur then return end
    anim.tic = 0
    anim.i = anim.i + 1
    if anim.i <= #anim.list then
        MON.show(mon, anim.list[anim.i])
        return
    end
    if anim.loop then
        anim.i = 1
        MON.show(mon, anim.list[1])
        return
    end
    mon.anim = nil
    if anim.done ~= nil then anim.done(mon) end
end

function MON.play(mon, list, dur, loop, done)
    if list == nil or #list == 0 then return end
    mon.anim = { list = list, dur = dur, loop = loop or false, done = done, i = 1, tic = 0 }
    MON.show(mon, list[1])
end

function MON.startWalk(mon)
    if mon.anim ~= nil and mon.anim.loop then return end
    mon.mode = "walk"
    -- One frame is two walk states in the original's table.
    MON.play(mon, mon.walk, (mon.stats.walkTics or MON.WALK_TICS) * 2, true)
end

-- Standing still must look like standing still: a looped walk left running
-- while the body cannot move (a wall, a drop, the stand-off distance) reads
-- as running on the spot.
function MON.stopWalk(mon)
    if mon.walk == nil or #mon.walk == 0 then return end
    if mon.anim ~= nil and mon.anim.loop then
        mon.anim = nil
        MON.show(mon, mon.walk[1])
    elseif mon.anim == nil and mon.shown ~= mon.walk[1] then
        -- An attack or pain list has just ended: the body is still alive and
        -- standing, so show the walk pose rather than freezing on the last
        -- attack/pain frame.
        MON.show(mon, mon.walk[1])
    end
end

function MON.startAttack(mon)
    mon.mode = "attack"
    -- Hitscan monsters fire on ENTERING the attack state, as A_PosAttack does
    -- on S_POSATTK1: the shot is already out before a chainsaw swing landing
    -- mid-animation can flinch it. Holding the shot to the end of the
    -- animation read as "the saw stuns it, attack and all" - the gun went up
    -- and down forever and nothing ever came out of it.
    local hitscan = not mon.stats.meleeOnly and mon.stats.missile == nil
    if hitscan then MON.strike(mon) end
    MON.play(mon, mon.attack, 5, false, function(m)
        m.mode = "chase"
        m.cooldown = m.stats.cooldown
        -- The demon only bites; the imp bites when the player is on top of it
        -- and throws a fireball otherwise; hitscans already fired above.
        if m.stats.meleeOnly then
            MON.bite(m)
        elseif m.stats.missile ~= nil and playerTf ~= nil then
            local d = (playerTf.position - m.tf.position).magnitude
            if m.stats.melee ~= nil and d <= m.stats.melee then
                MON.strike(m)
            else
                MON.fireball(m)
            end
        end
    end)
end

function MON.startPain(mon)
    -- A body with no pain frame must not enter the pain state: MON.play would
    -- leave the mode set forever (the old stuck-in-pain bug).
    if mon.pain == nil or #mon.pain == 0 then return end
    mon.mode = "pain"
    -- Two tics, as every vanilla pain state is two tics; three made the
    -- chainsaw's flinch chain noticeably heavier than the original's.
    MON.play(mon, mon.pain, 2, false, function(m)
        m.mode = "chase"
        if m.walk ~= nil and #m.walk > 0 then MON.show(m, m.walk[1]) end
    end)
end

function MON.startDeath(mon)
    mon.dying = true
    mon.mode = "dead"
    -- What the body was carrying falls where it stood, as in the original:
    -- a clip, a shotgun or a chaingun, depending on who it was. A barrel
    -- carries nothing.
    if not mon.stats.barrel and MON.dropFromMonster ~= nil then MON.dropFromMonster(mon) end
    MON.play(mon, mon.death, 6, false, function(m)
        m.dead = true
        local cap = m.tf:GetComponent("CapsuleCollider")
        if cap ~= nil then cap.enabled = false end
        if m.stats.barrel then
            MON.explode(m)
            -- The barrel's death frame in Freedoom is pixel-near-identical
            -- to its idle frame, so without an effect and hiding the body
            -- an exploded barrel looks intact and stands there forever
            -- (bullets passing through it). Burst a rocket boom where it
            -- stood, then take the sprite away.
            if fxRef ~= nil then
                local at = m.tf.position + Vector3(0.0, m.height * 0.5, 0.0)
                local id = fxRef:Launch(0, at)
                if id ~= 0 then fxRef:BurstShell(id, at) end
            end
            m.go:SetActive(false)
        end
    end)
end

-- Doom's A_BarrelExplode. Everything within 128 map units takes damage that
-- falls off with distance - the player, the monsters, and the other barrels,
-- which start their own death animation and so set the row off one after
-- another. Walls do not shield the blast in the original, so neither do they
-- here.
function MON.explode(mon)
    if mon == nil or mon.tf == nil then return end
    local at = mon.tf.position
    local radius = MON.BARREL_RADIUS
    SND.atPoint("dsbarexp", at)

    local function damageAt(dist)
        if dist < 0.0 then dist = 0.0 end
        if dist >= radius then return 0 end
        return math.floor(MON.BARREL_DAMAGE * (1.0 - dist / radius) + 0.5)
    end

    if playerTf ~= nil then
        local d = (playerTf.position - at).magnitude - MON.PLAYER_HIT_RADIUS
        local dmg = damageAt(d)
        if dmg > 0 then takeDamage(dmg) end
    end

    for _, other in ipairs(MON.list) do
        if other ~= mon and not (other.dead or other.dying) then
            local d = (other.tf.position - at).magnitude - other.radius
            local dmg = damageAt(d)
            if dmg > 0 then MON.hurt(other, dmg) end
        end
    end
end

-- Doom gives a monster a short reaction time once it spots the player: it
-- turns (here: just stands) before it starts to chase. Six tics is the
-- original's `reactiontime` on the lower skills.
MON.REACTION_TICS = 6
-- How far a shot is heard. Doom's noise travels through connected sectors
-- rather than a radius; a radius is close enough and cannot wake a map away.
MON.NOISE_RADIUS = 40.0

function MON.wake(mon)
    if mon.awake or mon.dead or mon.dying or mon.stats.barrel then return end
    mon.awake = true
    mon.mode = "chase"
    mon.reaction = MON.REACTION_TICS
end

-- Wakes every idle monster that can hear a shot. Doom's P_NoiseAlert does not
-- ask for line of sight: a shot in one room brings the neighbours.
function MON.noise(x, z, radius)
    for _, mon in ipairs(MON.list) do
        if not (mon.awake or mon.dead or mon.dying) then
            local p = mon.tf.position
            local dx, dz = p.x - x, p.z - z
            if dx * dx + dz * dz <= radius * radius then
                MON.wake(mon)
            end
        end
    end
end

-- Doom's P_LookForPlayers, single player: an idle monster only notices the
-- player inside a 90-degree cone in front of the way it was placed. Without
-- this every monster with a clear ray woke up, even the ones facing a wall.
function MON.facing(mon, half)
    if playerTf == nil or world == nil then return false end
    -- The map angle is relative to the level axes, and the whole level is
    -- turned round the pinned head every tic, so compare in level-local space:
    -- a world-space bearing would be rotated and every cone would be wrong.
    local pp = world.transform:InverseTransformPoint(playerTf.position)
    local mp = mon.tf.localPosition
    local dx, dz = pp.x - mp.x, pp.z - mp.z
    if dx * dx + dz * dz < 1e-6 then return true end
    local bearing = (math.atan2 or math.atan)(dz, dx) * 57.2957795
    local diff = (bearing - mon.angle) % 360
    if diff > 180.0 then diff = diff - 360.0 end
    return math.abs(diff) <= (half or 45.0)
end

function MON.hurt(mon, amount)
    if mon.dead or mon.dying then return end
    mon.health = mon.health - amount
    -- A barrel has no brain: damage never wakes it and never makes it flinch.
    if not mon.stats.barrel then
        mon.awake = true
        mon.reaction = 0
        mon.losTic = -100
    end
    if mon.health <= 0 then
        MON.startDeath(mon)
    elseif not mon.stats.barrel and mon.mode ~= "pain" and math.random() < mon.stats.pain then
        MON.startPain(mon)
    end
end

-- One hitscan or bite against the player, aimed from the monster's eye.
-- Whether it lands falls off with distance, the way Doom's spread reads from
-- the player's side: common point blank, a coin toss around the middle of the
-- reach, mostly a miss at the edge, and nothing at all beyond it. The curve is
-- deliberately harsher than the old 95%-in-your-face one: a room of zombies
-- must not chip the player down while they line up a shot.
function MON.strike(mon)
    if not MON.sees(mon) then return end
    local reach = mon.stats.melee or mon.stats.reach
    local d = (playerTf.position - mon.tf.position).magnitude
    if d > reach then return end
    -- The shot exists even when the roll misses: A_PosAttack always sounds
    -- and puffs. A silent, invisible strike is what made a monster under the
    -- chainsaw look stunned rather than merely out-ranged - its gun went up,
    -- nothing came out, and the player took damage from nowhere on a hit.
    -- Gunfire only: an imp's bite (the other caller) stays silent.
    local gunSound = mon.def.sprite == "SPOS" and "dsshotgn"
        or (mon.def.sprite == "POSS" or mon.def.sprite == "CPOS") and "dspistol" or nil
    local eye = mon.tf.position + Vector3(0.0, mon.height * 0.85, 0.0)
    local chest = playerTf.position + Vector3(0.0, 0.9 - ccHalfHeight, 0.0)
    if gunSound ~= nil then SND.atPoint(gunSound, eye) end
    -- The shot itself checks the wall, not only the sight roll: with the
    -- old shortened sight ray a wall in the last metre before the player
    -- was never seen, and the abstracted damage landed through it.
    local wp = shotHit(eye, chest)
    local far = (d - MON.MIN_RANGE) / math.max(0.001, reach - MON.MIN_RANGE)
    far = math.min(1.0, math.max(0.0, far))
    if math.random() > 0.82 - 0.68 * far then
        if gunSound ~= nil and fxRef ~= nil then
            fxRef:SpawnPuff(wp ~= nil and wp or chest)
        end
        return
    end
    if wp ~= nil then
        if fxRef ~= nil then fxRef:SpawnPuff(wp) end
        return
    end
    takeDamage(mon.stats.hit)
end

-- The demon's bite: no spread and no distance falloff. If the player is still
-- inside the original's 64-unit melee range and in sight, the hit lands.
function MON.bite(mon)
    if playerTf == nil or not MON.sees(mon) then return end
    local reach = mon.stats.melee or mon.stats.reach
    if (playerTf.position - mon.tf.position).magnitude > reach then return end
    takeDamage(mon.stats.hit)
end

-- The imp's fireball. It is launched from the eye toward the player's chest,
-- with a small yaw wobble, and then lives on the same missile list as the
-- player's shells, so the tic clock moves it and `updateMissiles` decides what
-- it meets. `owner = "monster"` tells that code to test the player, not the
-- monsters. The ball starts ahead of the thrower's capsule, or the first wall
-- check would find the imp itself.
function MON.fireball(mon)
    if playerTf == nil or fxRef == nil then return end
    if not MON.sees(mon) then return end

    local eye = mon.tf.position + Vector3(0.0, mon.height * 0.75, 0.0)
    -- The player's root sits in the middle of the capsule, not at the feet, so
    -- "0.9 m above the floor" is 0.9 minus half the capsule. Without this the
    -- ball aimed at a point above the head and visibly climbed (W.H. 15.12).
    local target = playerTf.position + Vector3(0.0, 0.9 - ccHalfHeight, 0.0)
    local delta = target - eye
    local d = delta.magnitude
    if d < 0.001 then return end

    local dir = spreadDir(delta / d, (math.random() - 0.5) * MON.MISSILE_SPREAD)
    local from = eye + dir * (mon.radius + 0.15)

    local id = fxRef:Launch(mon.stats.missile, from)
    if id == 0 then return end
    SND.atPoint("dsfirsht", from)

    local pos, vel = from, dir
    if vr then
        pos = world.transform:InverseTransformPoint(from)
        vel = world.transform:InverseTransformDirection(dir)
    end

    missiles[#missiles + 1] = {
        id = id, kind = mon.stats.missile, speed = mon.stats.missileSpeed,
        dir = vel, pos = pos, tics = MISSILE_TICS, owner = "monster",
        damage = mon.stats.missileHit or 12,
    }
end

-- Nearest blocking hit along a ray, from ONE preallocated RaycastHit buffer.
-- RaycastAll paid for a fresh hit list on every sight check, every walking
-- monster's blocked/floor tests and every aim-assist candidate - dozens of
-- allocations a tic while the player (or the monsters) moved, which showed
-- up as GC hitches while walking with the hands and vanished on the pause
-- menu, where no tics run at all. RaycastNonAlloc into a reused buffer
-- allocates nothing. Modes: 1 = bodies never block (sight), 2 = ignore own
-- capsule + player (walking into walls), 3 = ignore player + a monster's own
-- game object (floor under a point, aim line to that monster).
function MON.nearestHit(origin, dir, dist, mode, mon)
    local buf = MON._rayBuf
    if buf == nil then
        buf = CS.System.Array.CreateInstance(typeof(CS.UnityEngine.RaycastHit), 32)
        MON._rayBuf = buf
    end
    local n = Physics.RaycastNonAlloc(origin, dir, buf, dist)
    local best, bestD = nil, nil
    for i = 0, n - 1 do
        local h = buf[i]
        local c = h.collider
        local ignore = false
        if mode == 1 then
            ignore = (c == controller) or MON.isBodyCapsule(c)
        elseif mode == 2 then
            ignore = (c == controller) or (mon ~= nil and c == mon.collider)
        else
            ignore = (c == controller) or (mon ~= nil and c.gameObject == mon.go)
        end
        if not ignore and (bestD == nil or h.distance < bestD) then
            best, bestD = h, h.distance
        end
    end
    return best
end

-- Bodies never block sight, as the original's P_CheckSight tests map lines
-- only. Returns true when the far end is reached without a level hit.
function MON.clearPath(from, dir, dist)
    return MON.nearestHit(from, dir, dist, 1, nil) == nil
end

-- Line of sight, cached for a few tics: bodies do not block it - in the
-- original P_CheckSight tests
-- map lines only, so a monster standing between two others did not make the
-- one behind it blind. Something MOVING (either end, 0.3 m) also busts the
-- cache, which a through-the-doorway player used to outrun by 3 tics.
function MON.sees(mon, maxDist)
    local mp, pp = mon.tf.position, playerTf.position
    local moved = mon.losPX == nil
        or (mp.x - mon.losMX) * (mp.x - mon.losMX) + (mp.z - mon.losMZ) * (mp.z - mon.losMZ) > 0.09
        or (pp.x - mon.losPX) * (pp.x - mon.losPX) + (pp.z - mon.losPZ) * (pp.z - mon.losPZ) > 0.09
    if leveltime - mon.losTic < 4 and not moved then return mon.los end
    local eye = mp + Vector3(0.0, mon.height * 0.85, 0.0)
    -- Same correction as MON.fireball: the chest, not a point over the head.
    local target = pp + Vector3(0.0, 0.9 - ccHalfHeight, 0.0)
    local delta = target - eye
    local dist = delta.magnitude
    local seen = false
    if dist > 0.2 and dist < (maxDist or mon.stats.sight) then
        -- Full length to the chest: the old dist-0.9 shortcut (to step over
        -- the player's capsule) never reached a wall standing in the last
        -- metre before the player, so a monster on the other side of a
        -- close wall "saw" and shot through it. The player's own capsule is
        -- stepped over in MON.clearPath, so the full ray is safe now.
        seen = MON.clearPath(eye, delta / dist, dist)
        if not seen then
            -- Over a low rail, a crate or a step the chest line crosses the
            -- mesh while the head line is open. The original reads eye-to-eye
            -- heights through the sector openings, so sight gets the same
            -- benefit: try the head before giving up.
            local head = pp + Vector3(0.0, 1.6 - ccHalfHeight, 0.0)
            local hd = head - eye
            local hlen = hd.magnitude
            if hlen > 0.2 then seen = MON.clearPath(eye, hd / hlen, hlen) end
        end
    end
    mon.losTic, mon.los = leveltime, seen
    mon.losMX, mon.losMZ, mon.losPX, mon.losPZ = mp.x, mp.z, pp.x, pp.z
    return seen
end

-- How far a SLEEPING monster scans for the player. The original's
-- P_LookForPlayers has no distance cap at all (the map is the limit); 20 m
-- here meant half of E1M1's big rooms slept until you were nearly in them,
-- which read as "the AI is blind".
MON.WAKE_SIGHT = 60.0

-- Ray against the monsters' vertical cylinders, nearest first. Used by the
-- player's shots and missiles; a dying monster no longer takes hits.
function MON.ray(from, dir, maxDist)
    local best, bestT = nil, nil
    for _, mon in ipairs(MON.list) do
        if not (mon.dead or mon.dying) then
            local c = mon.tf.position
            local ox, oz = from.x - c.x, from.z - c.z
            local a = dir.x * dir.x + dir.z * dir.z
            if a > 0.000001 then
                local b = 2.0 * (ox * dir.x + oz * dir.z)
                local q = ox * ox + oz * oz - mon.radius * mon.radius
                local disc = b * b - 4.0 * a * q
                if disc >= 0.0 then
                    local t = (-b - math.sqrt(disc)) / (2.0 * a)
                    if t < 0.0 then t = 0.0 end
                    if t <= maxDist then
                        local y = from.y + dir.y * t
                        if y >= c.y and y <= c.y + mon.height then
                            if bestT == nil or t < bestT then
                                best, bestT = mon, t
                            end
                        end
                    end
                end
            end
        end
    end
    if best == nil then return nil end
    return { mon = best, t = bestT, point = from + dir * bestT }
end

-- A shot that just missed is pulled onto a monster close to the crosshair:
-- inside a six-degree *horizontal* cone, within a vertical slope allowance,
-- with a clear line to it. The horizontal and vertical checks are separate on
-- purpose: a body above or below a level view is still inside the cone when
-- only the yaw is measured, which a single 3D angle would wrongly reject.
-- Walls still stop the bullet, and the view itself does not move.
function MON.aimAssist(from, dir)
    local best, bestDot = nil, nil
    local dh = math.sqrt(dir.x * dir.x + dir.z * dir.z)
    if dh < 0.0001 then return nil end
    local dx, dz = dir.x / dh, dir.z / dh

    for _, mon in ipairs(MON.list) do
        if not (mon.dead or mon.dying) then
            local c = mon.tf.position
            local aim = Vector3(c.x, c.y + mon.height * 0.5, c.z)
            local delta = aim - from
            local d = delta.magnitude
            if d > 0.3 and d < HITSCAN_RANGE then
                local u = delta / d
                local uh = math.sqrt(u.x * u.x + u.z * u.z)
                if uh > 0.0001 then
                    local dot = (u.x * dx + u.z * dz) / uh
                    if dot >= MON.AIM_CONE and math.abs(u.y - dir.y) <= MON.AIM_SLOPE then
                        local blocked = MON.nearestHit(from, u,
                            math.max(0.2, d - mon.radius - 0.05), 3, mon) ~= nil
                        if not blocked and (bestDot == nil or dot > bestDot) then
                            best, bestDot = mon, dot
                        end
                    end
                end
            end
        end
    end
    return best
end

-- Doom bodies are vertical cylinders: the player walking into a monster is
-- stopped, never lifted up the rounded top of its physics capsule (which made
-- the demon climbable). The test runs before the move on the destination
-- circle; moving AWAY from an overlap is always allowed so a monster that
-- walked into the player does not trap them.
MON.PLAYER_BODY_RADIUS = 16.0 * SCALE
function MON.playerBlocked(px, pz, dx, dz)
    if dx == 0.0 and dz == 0.0 then return false end
    for _, mon in ipairs(MON.list) do
        if not (mon.dead or mon.dying) then
            local p = mon.tf.position
            local ox, oz = px - p.x, pz - p.z
            local nx, nz = ox + dx, oz + dz
            local minD = mon.radius + MON.PLAYER_BODY_RADIUS + 0.05
            if nx * nx + nz * nz < minD * minD
                and nx * nx + nz * nz < ox * ox + oz * oz then
                return true
            end
        end
    end
    return false
end

function MON.blocked(mon, dx, dz)
    local base = mon.tf.position + Vector3(0.0, mon.height * 0.5, 0.0)
    local dist = math.sqrt(dx * dx + dz * dz)
    if dist < 0.0001 then return false end
    -- The step is a few centimetres a tic, so a ray of exactly that length
    -- walked the CENTRE up to the wall plane while the capsule (radius up to
    -- 0.94 m for the demon) was already deep inside it: monsters ended up
    -- standing in walls. Look a full radius ahead instead, and ignore hits
    -- on the body's own capsule and the player's.
    local dir = Vector3(dx, 0.0, dz) / dist
    return MON.nearestHit(base, dir, dist + mon.radius + 0.02, 2, mon) ~= nil
end

-- The floor under a point, or nil over a pit. The monster's own capsule and
-- the player are skipped, so the ray finds the level, not the body standing on
-- it.
function MON.floorAt(mon, x, z)
    local p = mon.tf.position
    local origin = Vector3(x, p.y + mon.height * 0.5 + 0.05, z)
    local hit = MON.nearestHit(origin, Vector3.down,
        mon.height * 0.5 + MON.FLOOR_REACH, 3, mon)
    if hit == nil then return nil end
    return hit.point.y
end

-- One horizontal step, but only where there is floor to land on: a monster
-- will not walk over a drop deeper than Doom's 24 units (and not into a pit at
-- all). The body is set on that floor, so stairs and lifts are followed
-- instead of leaving it hanging in the air.
function MON.tryMove(mon, ux, uz)
    if MON.blocked(mon, ux, uz) then return false end
    local p = mon.tf.position
    local nx, nz = p.x + ux, p.z + uz
    local floor = MON.floorAt(mon, nx, nz)
    if floor == nil or p.y - floor > MON.MAXDROP then return false end
    -- No climbing either: the drop limit caps falls, and the same 24 units
    -- caps the step up (a riser the centre ray missed past a corner used to
    -- let a body teleport up to ~0.9 m, ceiling be damned).
    if floor - p.y > MON.MAXDROP then return false end
    -- Fit test at the destination, over the body's whole height: a centre
    -- ray alone threads gaps narrower than the body (a partly open door,
    -- a slit by a wall end) and lets the capsule through the wall beside
    -- the path. Bodies of other monsters do not count, as in the original.
    -- Only on the SAME floor: crossing a step edge, the riser mesh the
    -- destination capsule grazes is geometry the original's line tests do
    -- not block on (there is no wall there), and testing it froze monsters
    -- at every stair edge. Step transitions keep the blocked ray and the
    -- 24-unit rise/drop limits above.
    if math.abs(floor - p.y) < 0.05 then
        -- Mid-body band only: a full-height capsule also grazes floor-level
        -- decoration (step treads, low ledges the original steps over) and
        -- froze monsters against scenery the line tests never blocked on.
        -- The segment is clamped inside the body: for the demon (height <
        -- diameter) an unclamped band's sphere dips under the floor and
        -- every destination "overlaps" the ground it stands on.
        local lo = math.max(floor + mon.height * 0.35, floor + mon.radius * 0.9 + 0.02)
        local hi = math.min(floor + mon.height * 0.85, floor + mon.height - mon.radius * 0.9)
        if hi < lo then hi = lo end
        local hits = Physics.OverlapCapsule(
            Vector3(nx, lo, nz), Vector3(nx, hi, nz), mon.radius * 0.9)
        for i = 0, hits.Length - 1 do
            local c = hits[i]
            if c ~= mon.collider and c ~= controller and not MON.isBodyCapsule(c) then
                return false
            end
        end
    end
    mon.tf.position = Vector3(nx, floor, nz)
    return true
end

-- A body that somehow is off the ground settles down a step a tic, so nothing
-- ends up walking through the air.
function MON.fall(mon)
    local p = mon.tf.position
    local floor = MON.floorAt(mon, p.x, p.z)
    if floor == nil then return end
    if p.y - floor > 0.02 then
        mon.tf.position = Vector3(p.x, math.max(floor, p.y - MON.FALL_STEP), p.z)
    elseif floor - p.y > 0.02 and floor - p.y <= MON.FALL_STEP then
        -- A lift rising under the body carries it: the original takes the
        -- monster's floor from the sector under it every think, so it rides
        -- instead of sinking through the platform to the shaft bottom.
        mon.tf.position = Vector3(p.x, floor, p.z)
    end
end

-- Moves toward the player in world space; a wall makes it try a shoulder
-- first, then the other one, so it slides along corridors instead of grinding
-- into a corner. Doom spends the thing's speed once per walk state, so the
-- step is speed/walkTics per tic - otherwise a zombie walks as fast as the
-- player runs.
function MON.walk(mon, dx, dz, dist)
    local step = mon.stats.speed * SCALE / (mon.stats.walkTics or MON.WALK_TICS)
    local len = math.sqrt(dx * dx + dz * dz)
    if len < 0.0001 then return end
    local ux, uz = dx / len * step, dz / len * step

    local moved = false
    if MON.tryMove(mon, ux, uz) then
        moved = true
    else
        local c, s = math.cos(1.05), math.sin(1.05)
        local ax, az = ux * c + uz * s, -ux * s + uz * c
        if MON.tryMove(mon, ax, az) then
            moved = true
        else
            local bx, bz = ux * c - uz * s, ux * s + uz * c
            if MON.tryMove(mon, bx, bz) then
                moved = true
            end
        end
    end
    if moved then MON.startWalk(mon) else MON.stopWalk(mon) end
end

function MON.think()
    if level == nil or world == nil or playerTf == nil then return end
    local pl = playerTf.position

    for _, mon in ipairs(MON.list) do
        MON.step(mon)
        -- Even an idle body settles onto the floor: a spawn whose raycast missed
        -- the level at load time used to hang in the air until the player woke
        -- it, and only then drop.
        if not mon.dead and leveltime - mon.fallTic >= 4 then
            mon.fallTic = leveltime
            MON.fall(mon)
        end
        if mon.cooldown > 0 then mon.cooldown = mon.cooldown - 1 end

        if not mon.stats.barrel and not (mon.dead or mon.dying) and mon.mode ~= "attack" and mon.mode ~= "pain" then
            local mp = mon.tf.position
            local dx, dz = pl.x - mp.x, pl.z - mp.z
            local dist = math.sqrt(dx * dx + dz * dz)

            if not mon.awake then
                -- P_LookForPlayers as A_Look runs it: the sight ray has no
                -- distance cap (the old stats.sight cap is why a monster
                -- across a big hall slept until you nearly touched it), but a
                -- player BEHIND the monster is ignored past arm's length, and
                -- a player right next to it is noticed from any side. Sleeping
                -- monsters split over even and odd tics, so a hall full of
                -- sleepers casts half the rays per tic.
                if (leveltime % 2) == (mon.off or 0)
                   and (dist < MON.MELEE_RANGE
                        or (dist < MON.WAKE_SIGHT and MON.facing(mon, 90)))
                   and MON.sees(mon, MON.WAKE_SIGHT) then
                    MON.wake(mon)
                end
            end

            if mon.awake then
                -- The demon (the melee-only pinky) remembers where it last SAW
                -- the player, in the level's own axes: the world root is turned
                -- every frame, so a world point would go stale within a tic.
                -- When the player breaks sight - say, through a door that
                -- closes behind him - the demon hunts the remembered point
                -- and opens a closed door standing in the way instead of
                -- grinding against it forever.
                local seen = dist < mon.stats.sight and MON.sees(mon) or false
                if seen then
                    local lp = playerTf.localPosition
                    mon.lastX, mon.lastZ = lp.x, lp.z
                end
                if mon.reaction > 0 then
                    -- Spotted the player: stand for a moment before moving.
                    mon.reaction = mon.reaction - 1
                elseif mon.stats.meleeOnly and not seen and mon.lastX ~= nil then
                    local tp = world.transform:TransformPoint(
                        Vector3(mon.lastX, mon.tf.localPosition.y, mon.lastZ))
                    local mdx, mdz = tp.x - mp.x, tp.z - mp.z
                    local mdist = math.sqrt(mdx * mdx + mdz * mdz)
                    if mdist > 0.45 then
                        if MON.openDoor ~= nil and
                           MON.openDoor(mon, mon.lastX / SCALE, mon.lastZ / SCALE) then
                            MON.stopWalk(mon)   -- waiting on the door it opened
                        else
                            MON.walk(mon, mdx, mdz, mdist)
                        end
                    else
                        -- Reached the spot where the player was lost: forget
                        -- it and sleep until the player shows again.
                        mon.lastX, mon.lastZ = nil, nil
                        mon.awake = false
                        MON.stopWalk(mon)
                    end
                elseif dist > mon.stats.stand then
                    MON.walk(mon, dx, dz, dist)
                elseif dist <= mon.stats.reach and mon.cooldown <= 0 and seen then
                    MON.startAttack(mon)
                else
                    -- Inside stand distance but not firing (cooldown, no LOS):
                    -- it is standing, so the walk cycle must not keep playing.
                    MON.stopWalk(mon)
                end
            end
        end
    end
end

-- Fires `count` rays from the eye and knocks a puff off whatever each meets.
-- Aim comes from the camera, because the shot has to land where the view is
-- pointing, and the barrel is drawn well below it. A monster standing in
-- front of the wall takes the hit instead.
local function hitscan(count, spread)
    if fxRef == nil then return end

    local from = VR.aimPos()
    local fwd = VR.aimDir()
    if from == nil then return end
    for _ = 1, count do
        local dir = fwd
        if spread > 0.0 then dir = spreadDir(fwd, (math.random() - 0.5) * spread) end

        local point = shotHit(from, from + dir * HITSCAN_RANGE)
        local wall = HITSCAN_RANGE
        if point ~= nil then wall = (point - from).magnitude end

        local mon = MON.ray(from, dir, math.min(wall + 0.1, HITSCAN_RANGE))
        if mon == nil then
            local near = MON.aimAssist(from, dir)
            if near ~= nil then
                local c = near.tf.position
                local aim = Vector3(c.x, c.y + near.height * 0.5, c.z)
                local delta = aim - from
                local d = delta.magnitude
                if d > 0.001 then
                    dir = delta / d
                    mon = MON.ray(from, dir, d + 0.1)
                end
            end
        end
        local pawn = nil
        if VR.dmPawnRay ~= nil then pawn = VR.dmPawnRay(from, dir, math.min(wall + 0.1, HITSCAN_RANGE)) end
        if pawn ~= nil and (mon == nil or pawn.t <= mon.t) then
            if VR.dmHit ~= nil then VR.dmHit(pawn.actor, MON.damage, pawn.point) end
        elseif mon ~= nil then
            fxRef:SpawnPuff(mon.point)
            MON.hurt(mon.mon, MON.damage)
        elseif point ~= nil then
            fxRef:SpawnPuff(point)
        end
    end
end

-- Where a segment comes within the player's body, or nil. Monster fireballs are
-- checked this way rather than with `shotHit`, which skips the player's own
-- capsule (the player's shots start inside it). Returns the point and its
-- distance along the segment, so the wall in front can win.
local function missileHitsPlayer(from, to)
    if playerTf == nil then return nil end
    local centre = playerTf.position + Vector3(0.0, 0.9 - ccHalfHeight, 0.0)
    local seg = to - from
    local len2 = seg.x * seg.x + seg.y * seg.y + seg.z * seg.z
    local t = 0.0
    if len2 > 0.000001 then
        local rel = centre - from
        t = (rel.x * seg.x + rel.y * seg.y + rel.z * seg.z) / len2
        if t < 0.0 then t = 0.0 elseif t > 1.0 then t = 1.0 end
    end
    local at = from + seg * t
    if (centre - at).magnitude <= MON.PLAYER_HIT_RADIUS then
        return at, (to - from).magnitude * t
    end
    return nil
end

-- Throws a shell down the view and leaves it to the tic clock.
local function launchMissile(kind, speed)
    if fxRef == nil then return end

    local fwd = VR.aimDir()
    local from = VR.aimPos()
    if from == nil then return end
    from = from + fwd * (MISSILE_LEAD * SCALE)

    local id = fxRef:Launch(kind, from)
    if id == 0 then return end

    -- In VR the world root is moved round the head every frame, so a shell
    -- keeps its place in the level's own space and is taken out into the world
    -- only for the moment it is tested and drawn.
    if vr then
        from = world.transform:InverseTransformPoint(from)
        fwd = world.transform:InverseTransformDirection(fwd)
    end

    missiles[#missiles + 1] = {
        id = id, kind = kind, speed = speed, dir = fwd, pos = from, tics = MISSILE_TICS
    }
end

-- Moves every shell one tic along its line and bursts it where the line meets
-- the level. Missiles run on the same clock as the player, so their speed does
-- not change with the frame rate.
local function updateMissiles()
    for i = #missiles, 1, -1 do
        local m = missiles[i]
        m.tics = m.tics - 1

        local to = m.pos + m.dir * (m.speed * SCALE)
        local wFrom, wTo = m.pos, to
        if vr then
            wFrom = world.transform:TransformPoint(m.pos)
            wTo = world.transform:TransformPoint(to)
        end
        local point = shotHit(wFrom, wTo)
        local wallT = point and (point - wFrom).magnitude or math.huge

        if m.owner == "monster" then
            -- A fireball meets the player's body or the level, whichever is
            -- closer. The player's own capsule is skipped by `shotHit`, so the
            -- body test is a sphere round the eye height.
            local at, t = missileHitsPlayer(wFrom, wTo)
            if at ~= nil and t <= wallT then
                SND.atPoint("dsfirxpl", at)
                fxRef:BurstShell(m.id, at)
                takeDamage(m.damage or 12)
                table.remove(missiles, i)
            elseif point ~= nil then
                SND.atPoint("dsfirxpl", point)
                fxRef:BurstShell(m.id, point)
                table.remove(missiles, i)
            elseif m.tics <= 0 then
                fxRef:KillShell(m.id)
                table.remove(missiles, i)
            else
                m.pos = to
                fxRef:MoveShell(m.id, wTo)
            end
        else
            local delta = wTo - wFrom
            local dist = delta.magnitude
            local mon = nil
            if dist > 0.0001 then
                mon = MON.ray(wFrom, delta / dist, dist + 0.1)
            end

            -- A rocket burst hurts whatever stands near it, not only what it
            -- touches: a shell detonating beside a barrel sets the barrel
            -- off, as A_Explode does in the original. The direct-hit monster
            -- keeps its full 110 and is skipped here.
            local function splashAt(at, except, exceptPawn)
                if m.kind ~= 0 then return end
                for _, other in ipairs(MON.list) do
                    if other ~= except and not (other.dead or other.dying) then
                        local d = (other.tf.position - at).magnitude - other.radius
                        if d >= 0.0 and d < 2.0 then
                            MON.hurt(other, math.floor(110 * (1.0 - d / 2.0) + 0.5))
                        end
                    end
                end
                if playerTf ~= nil then
                    local d = (playerTf.position - at).magnitude - MON.PLAYER_HIT_RADIUS
                    if d >= 0.0 and d < 2.0 then
                        takeDamage(math.floor(110 * (1.0 - d / 2.0) + 0.5))
                    end
                end
                if VR.dmSplash ~= nil then VR.dmSplash(at, exceptPawn) end
            end

            local pawnHit = nil
            if VR.dmMissilePawn ~= nil then pawnHit = VR.dmMissilePawn(wFrom, wTo) end

            if pawnHit ~= nil and (point == nil or pawnHit.t <= wallT)
               and (mon == nil or pawnHit.t <= mon.t) then
                SND.atPoint(m.kind == 0 and "dsbarexp" or "dsfirxpl", pawnHit.point)
                fxRef:BurstShell(m.id, pawnHit.point)
                splashAt(pawnHit.point, nil, pawnHit.actor)
                if VR.dmHit ~= nil then VR.dmHit(pawnHit.actor, MON.missileDamage, pawnHit.point) end
                table.remove(missiles, i)
            elseif mon ~= nil and (point == nil or mon.t <= wallT) then
                SND.atPoint(m.kind == 0 and "dsbarexp" or "dsfirxpl", wFrom)
                fxRef:BurstShell(m.id, wFrom)
                splashAt(wFrom, mon.mon)
                MON.hurt(mon.mon, MON.missileDamage)
                table.remove(missiles, i)
            elseif point ~= nil then
                SND.atPoint(m.kind == 0 and "dsbarexp" or "dsfirxpl", point)
                fxRef:BurstShell(m.id, point)
                splashAt(point, nil)
                table.remove(missiles, i)
            elseif m.tics <= 0 then
                fxRef:KillShell(m.id)
                table.remove(missiles, i)
            else
                m.pos = to
                fxRef:MoveShell(m.id, wTo)
            end
        end
    end
end

local function fireWeapon()
    if respawnTic > 0 then return end
    -- The gun is being changed: it is not in the view to fire.
    if switchingWeapon() then return end
    -- Firing puts the weapon into its firing state, which has to finish before
    -- the next shot, exactly as the original's state table does.
    if leveltime < nextFireTic then return end

    -- The fists and the chainsaw: no ammo, no projectile, a short reach and a
    -- cone. Damage is the original's 2..20; the fists hit ten times harder
    -- while berserk, the saw does not.
    if currentWeapon == 1 or currentWeapon == 8 then
        nextFireTic = leveltime + (WEAPON_REFIRE[currentWeapon] or 8)
        weaponAnim.tic = leveltime
        weaponAnim.weapon = currentWeapon
        weaponAnim.shown = 0
        -- The saw's two firing frames alternate A, B shot by shot, while the
        -- frames table still holds each one for 4 tics.
        if currentWeapon == 8 then
            weaponAnim.pose = (weaponAnim.pose == 1) and 2 or 1
        end
        -- No muzzle flash on fists or the saw (the HUD's Flash1 is a copy of
        -- the fist frame, and showing it read as a second punch). The saw's
        -- sound is decided by the hit below, not played blind here.
        if currentWeapon ~= 8 then SND.play(SND.weapon[currentWeapon]) end
        local mon = nil
        local pawnActor, pawnDmg = nil, nil
        local mfrom = VR.aimPos()
        if mfrom ~= nil then
            local from = mfrom
            local fwd = VR.aimDir()
            local hit = MON.ray(from, fwd, MON.MELEE_RANGE)
            if hit ~= nil then
                mon = hit.mon
            else
                local near = MON.aimAssist(from, fwd)
                if near ~= nil then
                    local c = near.tf.position
                    local aim = Vector3(c.x, c.y + near.height * 0.5, c.z)
                    if (aim - from).magnitude <= MON.MELEE_RANGE + near.radius then
                        mon = near
                    end
                end
            end
            if mon == nil and VR.dmMeleePawn ~= nil then
                pawnActor, pawnDmg = VR.dmMeleePawn(from, fwd)
                if pawnActor ~= nil then mon = true end
            end
        end
        if mon ~= nil and pawnDmg == nil then
            local dmg = math.random(1, 10) * 2
            if berserk and currentWeapon == 1 then dmg = dmg * 10 end
            MON.hurt(mon, dmg)
        end
        if pawnDmg ~= nil and VR.dmHit ~= nil then VR.dmHit(pawnActor, pawnDmg, nil) end
        -- A_Saw: a miss is the saw working in the air (dssawful, a continuous
        -- roar sample), a hit is the bite (dssawhit). Playing only the hit
        -- sound, restarted every cycle even on a whiff, is what made the saw
        -- sound sped up.
        if currentWeapon == 8 then
            SND.play(mon ~= nil and "dssawhit" or "dssawful")
        end
        kickY = WEAPON_KICK_Y * 0.5
        pushWeaponMotion()
        pushHud()
        return
    end

    local at = WEAPON_AMMO[currentWeapon]
    if at == nil then return end

    local cost = WEAPON_COST[currentWeapon] or 1
    if (ammo[at] or 0) < cost then
        -- P_CheckAmmo: an empty gun puts itself away in the same tic instead
        -- of clicking forever. The ladder picks the first weapon that can
        -- actually fire (fists at the bottom), so this cannot loop.
        WEAPON_REFIRE.autoSwitch()
        say("out of ammo")
        return
    end

    ammo[at] = ammo[at] - cost
    nextFireTic = leveltime + (WEAPON_REFIRE[currentWeapon] or 10)
    weaponAnim.tic = leveltime
    weaponAnim.weapon = currentWeapon
    weaponAnim.shown = 0
    flashUntil = leveltime + (WEAPON_REFIRE.flash[currentWeapon] or 4)
    SND.play(SND.weapon[currentWeapon])
    -- A shot is heard, not only seen: Doom's P_NoiseAlert wakes the neighbours
    -- through the level's sound zones. This is why firing into a wall brings a
    -- room that never had a line on the player.
    local noiseAt = aimTf ~= nil and aimTf.position or nil
    if noiseAt == nil then noiseAt = VR.aimPos() end
    if noiseAt ~= nil then MON.noise(noiseAt.x, noiseAt.z, MON.NOISE_RADIUS) end

    -- What the weapon throws. The launcher, the plasma gun and the BFG send a
    -- shell down the view for the tic clock to carry; the three solid-shot
    -- weapons are hitscans that leave a puff where they land.
    local kind = MISSILE_KIND[currentWeapon]
    if kind ~= nil then
        launchMissile(kind, MISSILE_SPEED[currentWeapon])
    elseif currentWeapon == 3 then
        hitscan(SHOTGUN_PELLETS, SHOTGUN_SPREAD)
    elseif currentWeapon == 4 then
        hitscan(1, CHAINGUN_SPREAD)
    else
        hitscan(1, 0.0)
    end

    -- Shove the gun down and a little off-centre, then let the per-tic decay
    -- pull it back: a shot you can feel without the view being lost.
    kickY = WEAPON_KICK_Y
    kickX = (math.random() - 0.5) * 2.0
    pushWeaponMotion()
    pushHud()
end

local function selectWeapon(w)
    -- The berserk orb locks the weapon to the fists.
    if berserk then return end
    -- The gun in hand goes down first, so the swap only happens at the bottom.
    -- Asking for a weapon the change already heads for leaves it alone rather
    -- than restarting the drop.
    if weapons[w] and w ~= currentWeapon and w ~= switchTo then
        switchTo = w
    end
end

local function cycleWeapon()
    if berserk then return end
    -- Cycling counts on from the weapon being brought up, not the one going
    -- down, so a second press moves past the one already chosen.
    local cur = (switchTo ~= 0) and switchTo or currentWeapon
    local from = 1
    for i = 1, #WEAPON_ORDER do
        if WEAPON_ORDER[i] == cur then from = i end
    end
    for k = 1, #WEAPON_ORDER do
        local w = WEAPON_ORDER[(from - 1 + k) % #WEAPON_ORDER + 1]
        if weapons[w] then selectWeapon(w) return end
    end
end

-- Places the baked items in the world. Each keeps its GameObject so it can be
-- switched off the moment it is collected.
local function setupItems()
    items = { templates = {} }
    if level == nil or level.things == nil then return end

    local root = world.transform
    for i = 1, #level.things do
        local def = level.things[i]
        -- Monsters share the THINGS table but are not pickups.
        if def.kind ~= "monster" then
            local tf = root:Find(def.obj)
            if tf ~= nil then
                if def.dropOnly then
                    -- A hidden template the map had no copy of: never a
                    -- pickup, only cloned under a dead monster.
                    if def.name ~= nil then items.templates[def.name] = tf.gameObject end
                    tf.gameObject:SetActive(false)
                else
                    MON.snapToFloor(tf, nil)
                    items[#items + 1] = { tf = tf, def = def, taken = false }
                    -- One instance per kind is enough to copy when a monster dies;
                    -- the copy keeps the baked quad and material.
                    if def.name ~= nil and items.templates[def.name] == nil then
                        items.templates[def.name] = tf.gameObject
                    end
                end
            end
        end
    end
    EMRAPI:Log("[Doom] " .. #items .. " items in the level")
end

-- What a dead monster leaves behind. The original drops the weapon its sprite
-- carries, and the imp has nothing. E1M1 has no chaingun on the floor, so the
-- template may be missing: the drop then falls back to a clip, which is what a
-- player short of bullets needs from a chaingunner anyway. Both live on MON so
-- the main chunk does not run into its local limit.
-- Dropped amounts are half the placed ones in the original (a dropped weapon
-- gives one clip's worth, a dropped clip half a clip), which is what these
-- numbers are; placed pickups the map lays out keep the full amounts.
MON.drops = {
    POSS = { name = "clip", kind = "ammo", ammo = "bullets", amount = 5, key = -1 },
    SPOS = { name = "shotgun", kind = "weapon", weapon = 3, ammo = "shells", amount = 4, key = -1 },
    CPOS = { name = "chaingun", kind = "weapon", weapon = 4, ammo = "bullets", amount = 10, key = -1 },
}
MON.dropFallback = { name = "clip", kind = "ammo", ammo = "bullets", amount = 5, key = -1 }

-- Copies the baked pickup of that kind into the world where the body fell. The
-- copy is registered like any other item, so the same contact test takes it.
-- Nothing else is cloned: a template object is just a quad and its material.
function MON.dropFromMonster(mon)
    if mon.def == nil or mon.tf == nil then return end
    local def = MON.drops[mon.def.sprite]
    if def == nil then return end
    local template = items.templates[def.name]
    if template == nil then
        template, def = items.templates["clip"], MON.dropFallback
    end
    if template == nil then return end

    local parent = template.transform.parent
    local copy = CS.UnityEngine.Object.Instantiate(template, parent)
    copy.name = "Drop_" .. def.name
    copy.transform.localPosition = mon.tf.localPosition
    copy:SetActive(true)
    items[#items + 1] = { tf = copy.transform, def = def, taken = false, drop = true }
end

local function checkItems(px, py, feetY, height)
    for i = 1, #items do
        local it = items[i]
        if not it.taken then
            local tp = it.tf.localPosition
            local dx = tp.x / SCALE - px
            local dz = tp.z / SCALE - py
            -- Doom tests the two boxes, not a flat "same floor" height: a
            -- medikit on a step must still be taken from the floor below, while
            -- one on a ledge above the head must not.
            local dy = tp.y - feetY
            if dy <= height + 0.1 and dy >= -0.7 and dx * dx + dz * dz < 1600.0 then
                if takeItem(it.def) then
                    it.taken = true
                    it.tf.gameObject:SetActive(false)
                    if VR.dmItemTaken ~= nil then VR.dmItemTaken(it) end
                end
            end
        end
    end
end

----------------------------------------------------------------------
-- menus
----------------------------------------------------------------------

-- Returns the run to its opening state: full health, the pistol, and every
-- item back on the floor.
local function restartRun()
    health = 100
    armor = 0
    backpack = false
    keys = { false, false, false }
    skullKeys = { false, false, false }
    weapons = { [1] = true, [2] = true }
    currentWeapon = 2
    berserk = false
    VR.berserkUntil = 0
    switchTo = 0
    switchDrop = 0.0
    ammo = { bullets = 50, shells = 0, cells = 0, rockets = 0 }
    respawnTic = 0
    VR.death = nil
    VR.intro = nil
    VR.viewDrop, VR.viewRoll = 0.0, 0.0
    VR.setFade(0.0)

    -- Shells in flight belong to the run being replaced.
    if fxRef ~= nil then
        for i = 1, #missiles do fxRef:KillShell(missiles[i].id) end
    end
    missiles = {}

    -- The view effects belong to the run as much as the health does: a red
    -- flash left over from the last death would greet the new level.
    flashUntil = 0
    flashState = false
    kickX, kickY = 0.0, 0.0
    weaponBobX, weaponBobY = 0.0, 0.0
    tintA = 0.0
    if hudRef ~= nil then
        hudRef:SetFlash(false)
        hudRef:SetTint(tintR, tintG, tintB, 0.0)
        hudRef:SetWeaponMotion(0.0, 0.0)
    end

    if spawnPoint ~= nil and playerTf ~= nil then
        -- The controller holds its own copy of where the body stands, so it is
        -- switched off for the jump as in respawn(); otherwise the first Move
        -- puts the player back where the old run ended.
        if controller ~= nil then pcall(function() controller.enabled = false end) end
        playerTf.localPosition = spawnPoint
        yaw = spawnYaw
        playerTf.localRotation = Quaternion.Euler(0.0, yaw, 0.0)
        momX, momZ, momY = 0.0, 0.0, 0.0
        pcall(function() Physics.SyncTransforms() end)
        if controller ~= nil then pcall(function() controller.enabled = true end) end
    end
    if camTf ~= nil then
        camTf.localPosition = Vector3(0.0, eyeBase, 0.0)
        camTf.localRotation = Quaternion.Euler(0.0, 0.0, 0.0)
    end
    -- A restart revives the level's own items. What the dead dropped is the
    -- run's litter, not part of the level, so the copies are destroyed rather
    -- than re-enabled; otherwise each restart would add another clip per body.
    for i = #items, 1, -1 do
        local it = items[i]
        if it.drop then
            if it.tf ~= nil then
                pcall(function() CS.UnityEngine.Object.Destroy(it.tf.gameObject) end)
            end
            table.remove(items, i)
        else
            it.taken = false
            it.tf.gameObject:SetActive(true)
        end
    end
    pushHud()
end

local function openMenu(pauseMode)
    if menuRef == nil then return end
    if pauseMode then menuRef:OpenPause() else menuRef:OpenMain() end
    menuMode = pauseMode and "pause" or "main"
    paused = true
    VR.menuOpenFrame = VR.frameNo or 0
    -- Doom keeps the track through the pause list, but the title page is the
    -- front of the app and stays quiet.
    if not pauseMode then
        SND.wantMusic = false
        SND.stopMusic()
    end
    SND.play("dsswtchn")
end

-- The level list, reached from New Game on either menu. Which menu it was
-- opened from is remembered so backing out returns there.
local function openLevels(from)
    if menuRef == nil then return end
    levelFrom = from
    menuRef:OpenLevels()
    menuMode = "levels"
    paused = true
end

-- The settings page. It is built by the VR menu from the font quads, because
-- the values change while it is open; the window build has no page for it.
local function openOptions(from)
    if menuRef == nil then return end
    levelFrom = from
    menuRef:OpenOptions()
    menuMode = "options"
    paused = true
    SND.play("dsswtchn")
end

local function closeMenu()
    if menuRef ~= nil then menuRef:Close() end
    paused = false
    SND.play("dsswtchx")
end

local function menuIsOpen()
    return menuRef ~= nil and menuRef:IsOpen()
end

-- Acts on the selected item. The indices match the baked labels: the main menu
-- is New Game / Options / Read This! / Quit, the pause menu Resume / New Game /
-- Options / Read This! / Quit, and the level page is one entry per map.
local function menuSelect()
    local i = menuRef:Selected()

    if menuMode == "levels" then
        local index = i + 1
        VR.beginPick(function() startLevel(index) end)
        return
    end

    -- Settings: every row except BACK advances one step; BACK returns to the
    -- menu it was opened from.
    if menuMode == "options" then
        if i >= SET.rows then openMenu(levelFrom == "pause") return end
        SET.step(i, 1)
        menuRef:RefreshOptions()
        SND.play("dsswtchn")
        return
    end

    -- The gamepad notice that stands in front of the title page at start-up.
    if menuMode == "warning" then
        menuRef:Close()
        openMenu(false)
        return
    end

    -- Saving and loading: a slot page, CANCEL is the last row.
    if menuMode == "save" or menuMode == "load" then
        local slot = i + 1
        if slot > SAVE.slots then
            openMenu(true)
            return
        end
        if menuMode == "save" then
            if SAVE.write(slot) then
                closeMenu()
                say("saved to slot " .. slot)
            else
                SND.play("dsnoway")
                say("cannot save here")
            end
        else
            local d = SAVE.read(slot)
            if d == nil then
                SND.play("dsnoway")
                say("slot " .. slot .. " is empty")
                return
            end
            closeMenu()
            if not SAVE.restore(d) then
                say("cannot load this save")
                openMenu(true)
            end
        end
        return
    end

    -- The deathmatch pages (host / join list / waiting room).
    if menuMode == "dm" then VR.dmPick(i) return end
    if menuMode == "dmjoin" then VR.dmPickJoin(i) return end
    if menuMode == "dmwait" then VR.dmPickWait(i) return end

    -- The pages of the custom WAD list (VR).
    if menuMode == "wads" then VR.pickWad(i) return end
    if menuMode == "maps" then VR.pickMap(i) return end
    if menuMode == "mods" then VR.toggleMod(i) return end
    if menuMode == "message" then VR.openWadList() return end
    if menuMode == "complete" then VR.nextLevel() return end
    if menuMode == "loading" then return end

    if menuMode == "main" then
        -- New Game / Options / Custom WAD / Mods / Language / Read This! / Quit
        if vr then
            if i == 4 then
                SET.lang = SET.lang == "ru" and "en" or "ru"
                SET.save()
                SND.play("dsswtchn")
                menuRef:OpenMain(i)
                return
            elseif i == 5 then
                VR.openDmPage()
                return
            elseif i >= 6 then
                i = i - 2
            end
        end
        if i == 0 then openLevels("main")
        elseif i == 1 then
            if vr then openOptions("main") else say("options are not in this build") end
        elseif i == 2 then
            if vr then VR.openWadList("main") else say("custom WADs are not in this build") end
        elseif i == 3 then
            if vr then VR.openMods("main") else say("mods are not in this build") end
        elseif i == 4 then say(TEXT.cur().about)
        elseif vr then VR.quit()
        else say("close the app from the platform menu") end
    else
        -- The VR page has two rows the window build's page does not, so the
        -- indices below the WAD row shift by two: Resume, New Game, Options,
        -- Custom WAD, Mods, [Save, Load,] Read This!, Quit.
        local saves = vr and menuRef ~= nil and VR.listMenu == true
        if i == 0 then closeMenu()
        elseif i == 1 then openLevels("pause")
        elseif i == 2 then
            if vr then openOptions("pause") else say("options are not in this build") end
        elseif i == 3 then
            if vr then VR.openWadList("pause") else say("custom WADs are not in this build") end
        elseif i == 4 then
            if vr then VR.openMods("pause") else say("mods are not in this build") end
        elseif saves and i == 5 then
            menuMode = "save"
            menuRef:OpenList(TEXT.cur().save, SAVE.labels(), 0)
            SND.play("dsswtchn")
        elseif saves and i == 6 then
            menuMode = "load"
            menuRef:OpenList(TEXT.cur().load, SAVE.labels(), 0)
            SND.play("dsswtchn")
        elseif i == (saves and 7 or 5) then say(TEXT.cur().about)
        else restartRun() openMenu(false) end
    end
end

local function updateMenuInput()
    if menuRef == nil then return end

    -- Start opens and closes the pause menu. When that number is not the one
    -- the pad reports, any other unused button does the same job.
    local pressed = menuButton()
    if editorInput and Input.GetKeyDown(KeyCode.Escape) then startPending = true end
    if pressed ~= nil and not startPressed then
        startPending = true
        if pressed ~= lastMenuButton then
            lastMenuButton = pressed
            EMRAPI:Log("[Doom] menu button " .. pressed)
        end
    end
    startPressed = pressed ~= nil

    local openedNow = false
    if startPending then
        startPending = false
        if menuIsOpen() then
            if menuMode == "pause" then closeMenu() end
        else
            openMenu(true)
            openedNow = true
            -- The press that opened the menu must not confirm the row it just
            -- revealed: on a pad whose confirm is also its menu button that
            -- would run straight past the page.
            menuAPressed = true
        end
    end

    if not menuIsOpen() then navState = 0 return end

    -- Up and down walk the list; the sign flips because +Y is the first item.
    local vy = axisBest("Vertical", "JoyY2")
    local dir = 0
    if vy > 0.5 then dir = -1 elseif vy < -0.5 then dir = 1 end
    if dir ~= 0 and navState == 0 then
        menuRef:Move(dir)
        SND.play("dspstop")
    end
    navState = dir

    -- Left and right change a setting in place; on every other page they do
    -- nothing, so the stick cannot move the skull out of its list.
    local vx = axisBest("Horizontal", "JoyX2")
    local side = 0
    if vx > 0.5 then side = 1 elseif vx < -0.5 then side = -1 end
    if menuMode == "options" and side ~= 0 and navX == 0 then
        local row = menuRef:Selected()
        if row < SET.rows then
            SET.step(row, side)
            menuRef:RefreshOptions()
            SND.play("dspstop")
        end
    elseif menuMode == "dm" and side ~= 0 and navX == 0
       and menuRef:Selected() == 0 then
        -- Left/right on the name row cycles the deathmatch nickname in place.
        VR.dmCycleNick(side)
        VR.openDmPage()
    end
    navX = side

    -- Hand gestures are the menu's alternative to the stick: the LEFT palm
    -- walks the list up, the LEFT fist walks it down, a thumbs-up is Back,
    -- and OK confirms (that one is older). Only the left hand navigates -
    -- the right one stays the pointer, so aiming at a row while scrolling it
    -- stays possible. The classifier flickers between poses, so a gesture
    -- must hold a few frames before it acts, and holding it repeats every
    -- few frames like a held key.
    if vr and not VR.flat and VR.hs ~= nil then
        local hs = VR.hs
        local l = hs.left
        local gest = (l ~= nil and l.tracked) and l.gesture or ""
        local back = (l ~= nil and l.tracked and l.gesture == "Like")
            or (hs.right ~= nil and hs.right.tracked and hs.right.gesture == "Like")
        local mg = VR.mg
        if mg == nil then mg = { gest = "", hold = 0, cool = 0, back = 0 }; VR.mg = mg end
        if mg.cool > 0 then mg.cool = mg.cool - 1 end
        if gest == mg.gest then
            mg.hold = mg.hold + 1
        else
            mg.gest, mg.hold = gest, 1
        end
        local dirG = (gest == "Five" and -1) or (gest == "Fist" and 1) or 0
        if dirG ~= 0 and mg.hold >= 4 and mg.cool <= 0 then
            menuRef:Move(dirG)
            SND.play("dspstop")
            mg.cool = 12
        end
        if back then mg.back = (mg.back or 0) + 1 else mg.back = 0 end
    end

    local aHeld = button(BTN_A)
    -- The OK gesture is the hand's A button in menus too, once it has held
    -- steady and the menu has had a moment to settle (the classifier
    -- flickers, and an instant confirm pressed Resume and shut the menu).
    if vr and not VR.flat and VR.hs ~= nil and VR.hs.useStable
       and (VR.frameNo or 0) - (VR.menuOpenFrame or -1000) > 20 then aHeld = true end
    -- Not on the frame the menu just opened, and never for the button that
    -- is holding the menu open (or Start): the still-held pause button was
    -- learned as confirm, and since Resume is row 0 it shut the pause page
    -- the very next frame. A held Start also used to cost the menu its key.
    if not aHeld and not openedNow then
        -- A pad whose confirm button is not the number this layout expects
        -- can scroll this menu forever and never confirm a row (the reported
        -- "stick works, walking never starts" on cheap Joy-Con clones). Any
        -- button gameplay does not use, pressed here, IS the confirm button:
        -- learn its number for the rest of the run instead of guessing.
        for i = 0, 19 do
            local used = (i == BTN_B) or (i == BTN_LB) or (i == BTN_FIRE) or
                (i == BTN_NEXT) or (i == VR.k.recenterButton) or
                (i == BTN_START) or (i == pressed)
            if not used and button(i) then
                BTN_A = i
                VR.trace("confirm button learned: " .. i)
                aHeld = true
                break
            end
        end
    end
    if editorInput and Input.GetKeyDown(KeyCode.Return) then aHeld = true end
    if aHeld and not menuAPressed then
        SND.play("dspistol")
        menuSelect()
    end
    menuAPressed = aHeld

    local bHeld = button(BTN_B)
    -- A stable thumbs-up (6 frames, so a classifier flicker does not leave
    -- the page) is the same as the B button: one step back, once per hold.
    if vr and not VR.flat and VR.hs ~= nil and VR.mg ~= nil
       and (VR.mg.back or 0) >= 6 then
        bHeld = true
    end
    if bHeld and not menuBPressed then
        if menuMode == "dm" or menuMode == "dmjoin" or menuMode == "dmwait" then
            SND.play("dsswtchx")
            if VR.dmBack ~= nil then VR.dmBack() end
        elseif menuMode == "levels" then
            -- Back out of the level list to the menu it was opened from.
            SND.play("dsswtchx")
            openMenu(levelFrom == "pause")
        elseif menuMode == "options" then
            SND.play("dsswtchx")
            openMenu(levelFrom == "pause")
        elseif menuMode == "wads" or menuMode == "message" or menuMode == "mods" then
            SND.play("dsswtchx")
            openMenu(levelFrom == "pause")
        elseif menuMode == "maps" then
            SND.play("dsswtchx")
            VR.openWadList()
        elseif menuMode == "complete" then
            VR.nextLevel()
        elseif menuMode == "save" or menuMode == "load" then
            SND.play("dsswtchx")
            openMenu(true)
        elseif menuMode == "warning" then
            SND.play("dsswtchx")
            menuRef:Close()
            openMenu(false)
        elseif menuMode == "pause" then
            closeMenu()
        end
    end
    menuBPressed = bHeld
end

----------------------------------------------------------------------
-- movers
----------------------------------------------------------------------

local function setupMovers()
    if level == nil then return end
    local root = world.transform
    local missing = 0

    for i = 1, #level.movers do
        local m = level.movers[i]
        local tf = root:Find(m.obj)
        if tf == nil then
            missing = missing + 1
            EMRAPI:LogWarning("[Doom] mover object missing: " .. m.obj)
        else
            movers[m.obj] = {
                name = m.obj,
                tf = tf,
                start = m.start,     -- height the mesh was baked at
                height = m.start,    -- height right now
                busy = false,
                -- Only floors can carry the player.
                isFloor = (string.sub(m.obj, 1, 1) == "F"),
                x1 = m.x1, y1 = m.y1, x2 = m.x2, y2 = m.y2
            }
        end
    end

    if missing > 0 then
        EMRAPI:LogWarning("[Doom] " .. missing .. " mover objects were not found")
    end
end

-- The mesh sits at its baked height, so only the difference is applied.
local function applyMover(mv)
    mv.tf.localPosition = Vector3(0.0, (mv.height - mv.start) * SCALE, 0.0)
end

-- Queues one plane movement. Phases run in order: travel, hold, return.
local function startTask(objName, dest, ret, speed, wait, reverses)
    local mv = movers[objName]
    if mv == nil then return false end

    -- A plane already in motion is left alone, except that a door being used
    -- again mid-travel reverses, which is what the original does.
    if mv.busy then
        if reverses then
            for i = 1, #tasks do
                local t = tasks[i]
                if t.obj == objName then
                    local up = t.target ~= t.dest
                    t.target = up and t.dest or t.ret
                    t.phase = "move"
                    t.holdUntil = 0
                    if mv.isFloor then SND.at("dspstart", mv.tf)
                    elseif up then SND.at("dsdoropn", mv.tf)
                    else SND.at("dsdorcls", mv.tf) end
                    return true
                end
            end
        end
        return false
    end

    -- Nothing to do when the plane already sits where it was asked to go.
    -- Queuing anyway would hold the mover busy for the whole wait period
    -- while visibly doing nothing.
    if math.abs(mv.height - dest) < 0.5 then
        if wait <= 0 or math.abs(mv.height - ret) < 0.5 then return false end
    end

    mv.busy = true
    if mv.isFloor then SND.at("dspstart", mv.tf)
    elseif dest > mv.height then SND.at("dsdoropn", mv.tf)
    else SND.at("dsdorcls", mv.tf) end
    tasks[#tasks + 1] = {
        obj = objName,
        dest = dest,
        ret = ret,
        target = dest,
        speed = speed,
        wait = wait,
        reverses = reverses,
        phase = "move",
        holdUntil = 0
    }
    return true
end

-- Whether a ceiling coming down to `height` would land on the player. The
-- plane heights and the sector bounds are in map units, so the capsule is
-- converted back to them; the head is what the slab's bottom edge reaches.
local function playerHitsPlane(mv, height)
    if playerTf == nil then return false end
    local lp = playerTf.localPosition
    local px, py = lp.x / SCALE, lp.z / SCALE

    -- Doom's player is 32 units wide, but the controller is what actually
    -- collides, so its radius decides how far the body reaches past the
    -- sector box. The extra unit covers the skin.
    local r = 16.0
    if controller ~= nil then r = controller.radius / SCALE end
    r = r + 1.0
    if px < mv.x1 - r or px > mv.x2 + r or py < mv.y1 - r or py > mv.y2 + r then
        return false
    end

    local head = (lp.y + ccHalfHeight) / SCALE
    return height < head
end

-- Advances every active plane by one tic. Each mover records how far it moved
-- so the player standing on it can be carried the same distance.
local function updateTasks()
    for _, mv in pairs(movers) do mv.delta = 0.0 end

    local i = 1
    while i <= #tasks do
        local t = tasks[i]
        local mv = movers[t.obj]
        local finished = false

        if mv == nil then
            finished = true
        elseif t.phase == "move" then
            local before = mv.height
            local delta = t.target - mv.height

            if math.abs(delta) <= t.speed then
                mv.height = t.target
                if t.wait > 0 and t.target == t.dest then
                    t.phase = "hold"
                    t.holdUntil = leveltime + t.wait
                    if mv.isFloor then SND.at("dspstop", mv.tf) end
                else
                    finished = true
                end
            else
                mv.height = mv.height + (delta > 0 and t.speed or -t.speed)
            end

            -- A ceiling must not come down into the player. Doom reverses a
            -- door that meets a body; a one-way ceiling simply stops. Without
            -- this the slab pins the capsule in the doorway, and can shove it
            -- through the floor - the player cannot walk out of that.
            if not mv.isFloor and mv.height < before and playerHitsPlane(mv, mv.height) then
                mv.height = before
                if t.reverses and t.target == t.ret then
                    t.target = t.dest
                    t.holdUntil = 0
                    SND.at("dsdoropn", mv.tf)
                else
                    finished = true
                end
            end

            mv.delta = mv.height - before
            applyMover(mv)
        elseif t.phase == "hold" then
            if leveltime >= t.holdUntil then
                t.target = t.ret
                t.phase = "move"
                if mv.isFloor then SND.at("dspstart", mv.tf) else SND.at("dsdorcls", mv.tf) end
            end
        end

        if finished then
            if mv ~= nil then
                mv.busy = false
                if mv.isFloor then SND.at("dspstop", mv.tf) end
            end
            table.remove(tasks, i)
        else
            i = i + 1
        end
    end
end

-- Which moving floor the player is standing on, if any. A CharacterController
-- does not ride a moving collider by itself, so this has to be explicit.
local function findRideMover()
    local lp = playerTf.localPosition
    local px = lp.x / SCALE
    local py = lp.z / SCALE
    local feet = (lp.y - ccHalfHeight) / SCALE

    for _, mv in pairs(movers) do
        if mv.isFloor and mv.delta ~= nil and mv.delta ~= 0.0 then
            if px >= mv.x1 - RIDE_MARGIN and px <= mv.x2 + RIDE_MARGIN and
               py >= mv.y1 - RIDE_MARGIN and py <= mv.y2 + RIDE_MARGIN then
                -- Compare against where the plane was before this tic's move,
                -- because the player has not been carried yet.
                local was = mv.height - mv.delta
                if feet - was <= RIDE_TOLERANCE and feet - was >= -RIDE_TOLERANCE then
                    return mv
                end
            end
        end
    end
    return nil
end

----------------------------------------------------------------------
-- switch textures
----------------------------------------------------------------------

-- A fired switch keeps its "pressed" texture for about a
-- second, then reverts, which is what the original does. The
-- on-material rides on an empty second submesh of the same
-- renderer, so a plain property swap is enough.
local function animateSwitch(s)
    local tf = world.transform:Find(s.obj)
    -- The click belongs to the press, not to the wall: a switch line whose
    -- wall is missing (another WAD, a mod) still fired, so it still clicks.
    if tf == nil then SND.play("dsswtchn") return end
    SND.at("dsswtchn", tf)
    local rend = tf:GetComponent("MeshRenderer")
    if rend == nil then return end
    local off = rend.sharedMaterial
    local on = s.onMaterial or rend.sharedMaterials[s.sub]
    if off == nil or on == nil or off == on then return end
    rend.sharedMaterial = on
    swAnims[#swAnims + 1] = { rend = rend, off = off, revertAt = leveltime + 35 }
end

local function animateSwitches(lineIndex)
    if level.switches == nil then return end
    for i = 1, #level.switches do
        local s = level.switches[i]
        if s.line == lineIndex then animateSwitch(s) end
    end
end

local function updateSwitches()
    local i = 1
    while i <= #swAnims do
        if leveltime >= swAnims[i].revertAt then
            swAnims[i].rend.sharedMaterial = swAnims[i].off
            swAnims[i] = swAnims[#swAnims]
            swAnims[#swAnims] = nil
        else
            i = i + 1
        end
    end
end

----------------------------------------------------------------------
-- triggering
----------------------------------------------------------------------

local KEY_NAMES = { "blue", "yellow", "red" }

local function fireLine(index)
    local L = level.lines[index]
    if L == nil then return false end

    if lineState[index] and not L.rep then return false end

    -- A locked line only refuses when the key it wants is not in hand. Carrying
    -- it opens the line like any other, which is what the original does: the
    -- lock is a check, not a permanent bar.
    if L.key ~= 0 and not keys[L.key] then
        say("need the " .. (KEY_NAMES[L.key] or "?") .. " key")
        SND.play("dsnoway")
        return false
    end

    if L.kind == "exit" then
        lineState[index] = true
        animateSwitches(L.line)
        VR.finishLevel()
        return true
    end

    -- A raise-and-close door is the only thing that reverses on re-use.
    local reverses = (L.kind == "doorRaise")
    local any = false

    for j = 1, #L.t do
        local tgt = L.t[j]
        if startTask(tgt.obj, tgt.dest, tgt.ret, L.speed, L.wait, reverses) then
            any = true
        end
    end

    if any then
        lineState[index] = true
        lastAction = L.kind .. " (" .. #L.t .. " targets)"
        animateSwitches(L.line)
    end
    return any
end

-- Distance from a point to a segment.
local function pointSegDistance(px, py, x1, y1, x2, y2)
    local dx, dy = x2 - x1, y2 - y1
    local len2 = dx * dx + dy * dy
    if len2 < 0.0001 then
        local ex, ey = px - x1, py - y1
        return math.sqrt(ex * ex + ey * ey)
    end
    local t = ((px - x1) * dx + (py - y1) * dy) / len2
    if t < 0.0 then t = 0.0 elseif t > 1.0 then t = 1.0 end
    local cx, cy = x1 + dx * t, y1 + dy * t
    local ex, ey = px - cx, py - cy
    return math.sqrt(ex * ex + ey * ey)
end

-- Whether segments p->p2 and q->q2 properly cross.
local function segmentsCross(px, py, px2, py2, qx, qy, qx2, qy2)
    local function side(ax, ay, bx, by, cx, cy)
        return (bx - ax) * (cy - ay) - (by - ay) * (cx - ax)
    end
    local d1 = side(px, py, px2, py2, qx, qy)
    local d2 = side(px, py, px2, py2, qx2, qy2)
    local d3 = side(qx, qy, qx2, qy2, px, py)
    local d4 = side(qx, qy, qx2, qy2, px2, py2)
    return ((d1 > 0) ~= (d2 > 0)) and ((d3 > 0) ~= (d4 > 0))
end

-- Where a ray from the player along their view direction crosses a
-- segment, as a distance in map units, or nil when it misses.
local function raySegDist(px, py, dx, dy, x1, y1, x2, y2)
    local sx, sy = x2 - x1, y2 - y1
    local denom = dx * sy - dy * sx
    if denom > -1e-9 and denom < 1e-9 then return nil end
    local t = ((x1 - px) * sy - (y1 - py) * sx) / denom
    local u = ((x1 - px) * dy - (y1 - py) * dx) / denom
    if t < 0.0 or t > USE_RANGE or u < 0.0 or u > 1.0 then return nil end
    return t
end

-- The use key traces forward from the player and fires the first
-- usable line the ray touches, which is what the original does. A
-- nearest-line-within-a-radius check only approximates it, and badly:
-- the edge of a 128-unit platform sits exactly at the 64-unit reach
-- from its centre, so pressing use there does nothing at all.
local function tryUse(px, py, fwdX, fwdY)
    local bestIndex, bestDist = nil, USE_RANGE

    for i = 1, #level.lines do
        local L = level.lines[i]
        if L.trig == "use" then
            local t = raySegDist(px, py, fwdX, fwdY, L.x1, L.y1, L.x2, L.y2)
            if t ~= nil and t < bestDist then
                bestIndex, bestDist = i, t
            end
        end
    end

    if bestIndex == nil then return false end

    if not fireLine(bestIndex) then
        local L = level.lines[bestIndex]
        -- fireLine has already explained a missing key, so only speak up when
        -- the lock was not the reason.
        if L.key == 0 or keys[L.key] then
            if lineState[bestIndex] and not L.rep then
                say("already used")
            else
                say("nothing happens")
                SND.play("dsnoway")
            end
        end
    end
    return true
end

-- Opens a closed, unlocked door that stands between a monster and the point
-- it is hunting (map units, the level's own axes). It is hung on MON because
-- the triggering helpers below are not in scope where MON.think is defined.
-- Only a door the monster is already close to is opened, the way a player
-- uses one at arm's reach; a door further along the hunt is the next tic's
-- business. Returns true when a door was set moving: the caller waits.
function MON.openDoor(mon, tx, tz)
    if level == nil or level.lines == nil then return false end
    local lp = mon.tf.localPosition
    local mx, mz = lp.x / SCALE, lp.z / SCALE

    local best, bestDist = nil, nil
    for i = 1, #level.lines do
        local L = level.lines[i]
        if (L.kind == "doorRaise" or L.kind == "doorOpen") and (L.key or 0) == 0
           and segmentsCross(mx, mz, tx, tz, L.x1, L.y1, L.x2, L.y2) then
            -- Closed means a target plane sitting at its baked height and not
            -- already travelling: an opening door (busy, or lifted) is left
            -- to finish, and a door already up needs nothing.
            local closed = false
            for j = 1, #L.t do
                local mv = movers[L.t[j].obj]
                if mv ~= nil and not mv.busy and math.abs(mv.height - mv.start) < 0.5 then
                    closed = true
                    break
                end
            end
            if closed then
                local d = pointSegDistance(mx, mz, L.x1, L.y1, L.x2, L.y2)
                if bestDist == nil or d < bestDist then best, bestDist = i, d end
            end
        end
    end
    if best == nil then return false end
    -- A body at the door: the player's use reach plus the monster's own bulk,
    -- so the demon opens the door as it gets to it, not from across the room
    -- (a raise-and-close door would have shut again before it arrived).
    if bestDist > USE_RANGE + mon.radius / SCALE + 32.0 then return false end

    local L = level.lines[best]
    local any = false
    for j = 1, #L.t do
        local tgt = L.t[j]
        if startTask(tgt.obj, tgt.dest, tgt.ret, L.speed, L.wait,
                     L.kind == "doorRaise") then
            any = true
        end
    end
    return any
end

local function checkWalkTriggers(fromX, fromY, toX, toY)
    if math.abs(toX - fromX) < 0.01 and math.abs(toY - fromY) < 0.01 then return end

    for i = 1, #level.lines do
        local L = level.lines[i]
        if L.trig == "walk" and (L.rep or not lineState[i]) then
            if segmentsCross(fromX, fromY, toX, toY, L.x1, L.y1, L.x2, L.y2) then
                fireLine(i)
            end
        end
    end
end

----------------------------------------------------------------------
-- lifecycle
----------------------------------------------------------------------

-- The maps the app can start, in the order the level menu lists them. Only the
-- levels whose data was injected exist, so a build shipped with one map simply
-- has one entry and the list cannot offer a map that is not there.
local function buildLevelList()
    levels = {}
    if levelData ~= nil then
        levels[#levels + 1] = { world = "DoomWorld", data = levelData, music = "D_E1M1" }
    end
    if levelDataTest ~= nil then
        levels[#levels + 1] = { world = "DoomWorldTest", data = levelDataTest, music = "D_E1M2" }
    end
    if levelDataDm ~= nil then
        levels[#levels + 1] = { world = "DoomWorldDm", data = levelDataDm, music = "D_E1M1" }
    end

    if #levels == 0 then
        EMRAPI:LogError("[Doom] no level data was injected; nothing to start")
    else
        EMRAPI:Log("[Doom] " .. #levels .. " level(s) available")
    end
end

-- Reads one level's baked data: movers, item definitions, action lines. Every
-- table it fills is rebuilt, so a level switch cannot inherit the last map's.
local function loadLevelData(text)
    -- Text from the baker, or a table a runtime level already made.
    local res = text
    if type(text) ~= "table" then
        local chunk, err = load(text, "doomlevel")
        if chunk == nil then
            EMRAPI:LogError("[Doom] level data failed to parse: " .. tostring(err))
            return false
        end

        local ok
        ok, res = pcall(chunk)
        if not ok or type(res) ~= "table" then
            EMRAPI:LogError("[Doom] level data did not return a table: " .. tostring(res))
            return false
        end
    end

    level = res
    lineState = {}
    setupMovers()
    setupItems()
    -- The world was instantiated a moment ago; without a sync the monster
    -- floor raycast can miss the level and leave bodies hanging until they wake.
    pcall(function() Physics.SyncTransforms() end)
    MON.setup()
    EMRAPI:Log("[Doom] level data: " .. #level.movers .. " movers, " ..
               #level.lines .. " action lines, " ..
               ((level.switches and #level.switches) or 0) .. " switches, " ..
               ((level.things and #level.things) or 0) .. " item defs")
    return true
end

----------------------------------------------------------------------
-- VR: the level is drawn around the head
----------------------------------------------------------------------

-- In display "scene" the camera belongs to the platform, so the level is the
-- thing that moves: every frame the world root is put where the player's eye
-- lands on a fixed anchor, and the body faces wherever the head does. Walking
-- slides the level past the anchor. The eye is pinned to the anchor and not to
-- the head: in 3DoF the head rides a small circle round the neck, and pinning
-- the eye to it would cancel that motion, so a nod would show no parallax.
VR.startDown = false
local worldYaw = 0.0           -- how far the world root is turned
local levelYaw0 = 0.0          -- the heading the level starts the player on
-- Kept in one table: a Lua chunk holds at most 200 locals, and this script is
-- close enough to the limit that each constant of its own would break it.
VR.k = {
    anchorX = 0.0, anchorY = 0.0, anchorZ = 0.0,   -- where the eye is pinned
    rad2deg = 180.0 / math.pi, deg2rad = math.pi / 180.0,
    hudDistance = 1.0,                             -- metres in front of the eyes
    screenDistance = 2.0,                          -- the 2D screen: a fixed panel in the hub
    screenWidth = 1.9,                             -- the 2D screen, in metres
    hudPx = 1.0 / 320.0,                           -- metres per Doom screen unit
    menuDistance = 0.8,                            -- the menu is held a little closer
    recenterButton = 5,                            -- RB on the Android layout
    handScale = 0.55,                              -- the gun in the hand, relative to the HUD
    palmRunDist = 0.42,                            -- open palm this far ahead of the head is a run
}

-- A short file beside the app, for the device: there is no console on the
-- headset, so start-up writes every step to doom_log.txt. The file is
-- truncated at the start of a run and appended to within it.
function VR.trace(text)
    if not VR.traceOn then return end
    pcall(function()
        local dir = CS.UnityEngine.Application.persistentDataPath
        local path = CS.System.IO.Path.Combine(dir, "doom_log.txt")
        local line = tostring(text) .. "\n"
        if VR.traceFirst then
            VR.traceFirst = false
            CS.System.IO.File.WriteAllText(path, line)
        else
            CS.System.IO.File.AppendAllText(path, line)
        end
    end)
end

-- One start-up step. A failure is written down and the game carries on with
-- what it has instead of dying halfway and leaving an empty scene.
function VR.try(name, fn)
    local ok, value = pcall(fn)
    if not ok then
        VR.trace("FAIL " .. name .. ": " .. tostring(value))
        EMRAPI:LogError("[Doom] " .. name .. " failed: " .. tostring(value))
        return false, nil
    end
    VR.trace("ok " .. name)
    return true, value
end

-- Hangs an object in front of the eyes. The platform call is the way it should
-- work; if it refuses, the platform camera is the next best parent, because a
-- menu bolted to the head is worth more than an empty scene.
function VR.attachHead(go, x, y, z, what)
    local ok, err = pcall(function() EMRAPI.Scene:AttachToHeadAt(go, x, y, z) end)
    if ok then
        pcall(function()
            local parent = go.transform.parent
            local holder = "none"
            if parent ~= nil and not parent:Equals(nil) then holder = parent.name end
            VR.trace("attached " .. what .. " parent=" .. holder ..
                     " at " .. tostring(go.transform.position))
        end)
        return true
    end
    VR.trace("FAIL attach " .. what .. ": " .. tostring(err))
    local cam = nil
    pcall(function() cam = CS.UnityEngine.Camera.main end)
    if cam ~= nil and not cam:Equals(nil) then
        pcall(function()
            go.transform:SetParent(cam.transform, false)
            go.transform.localPosition = Vector3(x, y, z)
        end)
        VR.trace("fallback attach " .. what .. " to Camera.main")
        return false
    end
    pcall(function() go.transform.localPosition = Vector3(x, y, z) end)
    return false
end

-- How much detail the device can afford. The setting is SET.gfx; "auto" reads
-- what Unity reports about the phone: 4 GB and a mid-range GPU mean the low
-- preset, which is what a Realme Note 50 class device gets. The levers are the
-- cap on a runtime texture's larger side, the far plane of the camera that
-- draws the world, and the size of the 2D screen's picture. A baked level's
-- own textures are not touched: they are already small Doom pictures.
VR.maxTex = 0
VR.farClip = 0.0
VR.screenMax = 0

function VR.autoQuality()
    local ram, cores, gpu = 0, 0, 0
    pcall(function()
        ram = CS.UnityEngine.SystemInfo.systemMemorySize       -- MB
        cores = CS.UnityEngine.SystemInfo.processorCount
        gpu = CS.UnityEngine.SystemInfo.graphicsMemorySize     -- MB, 0 when unknown
    end)
    if (ram > 0 and ram <= 4000) or (cores > 0 and cores <= 4) then return "low" end
    if (ram > 0 and ram <= 6144) or (gpu > 0 and gpu <= 2048) then return "medium" end
    return "high"
end

function VR.applyQuality()
    local level = SET.gfx
    if level ~= "low" and level ~= "medium" and level ~= "high" then
        level = VR.autoQuality()
    end
    VR.detail = level
    if level == "low" then
        VR.maxTex, VR.farClip, VR.screenMax = 64, 40.0, 480
    elseif level == "medium" then
        VR.maxTex, VR.farClip, VR.screenMax = 128, 70.0, 640
    else
        VR.maxTex, VR.farClip, VR.screenMax = 0, 0.0, 0
    end

    -- The platform camera draws the VR world. Shortening its far plane is the
    -- one lever that removes distant geometry without changing the map; the
    -- original value is put back when the setting goes up again.
    pcall(function()
        local cam = CS.UnityEngine.Camera.main
        if cam == nil or cam:Equals(nil) then return end
        if VR.farClip0 == nil then VR.farClip0 = cam.farClipPlane end
        if VR.farClip > 0 and not VR.flat then
            cam.farClipPlane = VR.farClip
        elseif VR.farClip0 ~= nil then
            cam.farClipPlane = VR.farClip0
        end
    end)
    EMRAPI:Log("[Doom] graphics: " .. level .. " (max texture " .. VR.maxTex ..
               ", far " .. VR.farClip .. ", screen " .. VR.screenMax .. ")")
end

-- Heading of the gaze in the platform's tracking space, from the forward
-- vector of the head quaternion.
function VR.headYaw()
    local i = EMRAPI.Input
    local qx, qy, qz, qw = i:GetHeadRotationX(), i:GetHeadRotationY(),
                           i:GetHeadRotationZ(), i:GetHeadRotationW()
    local fx = 2.0 * (qx * qz + qw * qy)
    local fz = 1.0 - 2.0 * (qx * qx + qy * qy)
    return (math.atan2 or math.atan)(fx, fz) * VR.k.rad2deg
end

-- Rotates a vector by a quaternion, the same product Unity's operator does.
-- The quaternion is passed as four numbers because Lua has no structs and the
-- HUD code deliberately stays clear of operator overloads.
function VR.qrotate(qx, qy, qz, qw, vx, vy, vz)
    local tx = 2.0 * (qy * vz - qz * vy)
    local ty = 2.0 * (qz * vx - qx * vz)
    local tz = 2.0 * (qx * vy - qy * vx)
    return vx + qw * tx + (qy * tz - qz * ty),
           vy + qw * ty + (qz * tx - qx * tz),
           vz + qw * tz + (qx * ty - qy * tx)
end

-- A tracking-space offset turned into the head's own frame, where the bar, the
-- gun and the crosshair live (their root rides on the head). The platform's
-- head pose is the reference; without one the offset is taken as it stands.
function VR.headLocal(vx, vy, vz)
    local hs = VR.hs
    if hs == nil or hs.qx == nil then return vx, vy, vz end
    return VR.qrotate(-hs.qx, -hs.qy, -hs.qz, hs.qw, vx, vy, vz)
end

-- Reads the tracked head and both hands once a frame. Every platform call is
-- guarded: the editor host and older builds have no hand API, and a hand that
-- is not seen simply stays untracked so the gun falls back to the view.
-- Gestures drive the game in VR (only fist / palm / OK are reliable):
-- right fist fires, OK uses, the left palm held ahead walks and stretched
-- out runs, and both fists together cycle the weapon.
function VR.readHands()
    local hs = VR.hs
    if hs == nil then
        hs = {
            right = { tracked = false, x = 0.0, y = 0.0, z = 0.0, gesture = "", pinch = 0.0 },
            left = { tracked = false, x = 0.0, y = 0.0, z = 0.0, gesture = "", pinch = 0.0 },
        }
        VR.hs = hs
    end
    local r, l = hs.right, hs.left
    r.tracked, l.tracked = false, false
    r.gesture, l.gesture = "", ""
    r.pinch, l.pinch = 0.0, 0.0
    hs.fire, hs.use, hs.next, hs.walk, hs.run = false, false, false, 0.0, false
    if not (vr and not VR.flat and playerTf ~= nil) then return end
    -- "off" ignores the hands everywhere - not even hand aim, so the game
    -- never asks the platform for them and the pointer falls back to the
    -- head or the stick, as on a build without hand tracking at all.
    if SET.gestures == "off" then return end
    local i = EMRAPI.Input
    if i == nil then return end
    local okH, hx, hy, hz, qx, qy, qz, qw = pcall(function()
        return i:GetHeadPositionX(), i:GetHeadPositionY(), i:GetHeadPositionZ(),
               i:GetHeadRotationX(), i:GetHeadRotationY(), i:GetHeadRotationZ(), i:GetHeadRotationW()
    end)
    if not okH or type(hx) ~= "number" then return end
    hs.hx, hs.hy, hs.hz = hx, hy, hz
    hs.qx, hs.qy, hs.qz, hs.qw = tonumber(qx) or 0.0, tonumber(qy) or 0.0,
                                  tonumber(qz) or 0.0, tonumber(qw) or 1.0

    local function readSide(name, h)
        local okT, tracked = pcall(function() return i:IsHandTracked(name) end)
        if not okT or tracked ~= true then return end
        local okP, px, py, pz = pcall(function() return i:GetHandPosition(name, "PalmCenter") end)
        if not okP or type(px) ~= "number" or type(py) ~= "number" or type(pz) ~= "number" then
            return
        end
        h.tracked, h.x, h.y, h.z = true, px, py, pz
        local okG, g = pcall(function() return i:GetHandGesture(name) end)
        h.gesture = (okG and type(g) == "string") and g or ""
        local okS, s = pcall(function() return i:GetPinchStrength(name) end)
        h.pinch = (okS and type(s) == "number") and s or 0.0
    end
    readSide("right", r)
    readSide("left", l)

    -- SET.gestures = "aim" keeps the hands read (the hand is still the
    -- pointer: aim, weapon and crosshair follow it) but no gesture output is
    -- produced in play - they were cleared at the top of the frame and the
    -- block below never runs. The Joy-Con player aims with the hand and fires
    -- with the pad's buttons. Menus keep the gestures even in "aim": there
    -- they only navigate rows, and a menu is not where they could interfere.
    if SET.gestures == "aim" and not paused
       and not (VR.death ~= nil and VR.death.active) then
        return
    end

    local function pinching(h)
        return h.tracked and (h.gesture == "Pinch" or h.gesture == "Fist" or h.pinch > 0.6)
    end
    -- The platform reliably tells apart only a fist, an open palm and OK, so
    -- the hands have separate jobs: the RIGHT fist fires (it is the aiming
    -- hand - a palm showing there must never walk the player), the LEFT palm
    -- walks, OK anywhere uses, and BOTH fists together cycle the weapon.
    local bothFist = r.tracked and l.tracked and r.gesture == "Fist" and l.gesture == "Fist"
    hs.fire = pinching(r) and not bothFist
    hs.use = (r.tracked and r.gesture == "OK") or (l.tracked and l.gesture == "OK")
    hs.next = (r.tracked and r.gesture == "Like") or (l.tracked and l.gesture == "Like")
    if bothFist and not hs.bothFistPrev then hs.next = true end
    hs.bothFistPrev = bothFist
    -- OK confirms a menu row only once it has held steady for a few frames:
    -- the classifier flickers between gestures, and a flicker used to press
    -- Resume the frame after the menu opened, slamming it shut again.
    if hs.use then hs.useCount = (hs.useCount or 0) + 1 else hs.useCount = 0 end
    hs.useStable = hs.useCount >= 4
    -- Holding OK (about 0.7 s) cycles the weapon: the one-handed player's
    -- switch, since both fists need two tracked hands. A tap is still use.
    if hs.useCount == 50 then hs.next = true end

    -- The walking hand is the LEFT palm: held ahead of the chest it walks,
    -- and stretched out in front of the head it runs. With only the right
    -- hand tracked (one-handed play), a right palm dropped below the head
    -- walks instead; up at aiming height it still means nothing.
    local mover = nil
    if l.tracked and l.gesture == "Five" then
        mover = l
    elseif r.tracked and r.gesture == "Five" and not l.tracked and (hy - r.y) > 0.25 then
        mover = r
    end
    if mover ~= nil then
        local ffx = 2.0 * (hs.qx * hs.qz + hs.qw * hs.qy)
        local ffy = 2.0 * (hs.qy * hs.qz - hs.qw * hs.qx)
        local ffz = 1.0 - 2.0 * (hs.qx * hs.qx + hs.qy * hs.qy)
        local ahead = (mover.x - hx) * ffx + (mover.y - hy) * ffy + (mover.z - hz) * ffz
        hs.walk = 1.0
        hs.run = ahead >= VR.k.palmRunDist
    end
end

-- True when the right hand is tracked and the aim setting asks for it. The
-- left hand never aims: it is the free hand that walks and uses.
function VR.handAim()
    if not (vr and not VR.flat and SET.aim ~= "head") then return false end
    local hs = VR.hs
    if hs == nil or hs.right == nil or not hs.right.tracked then return false end
    local dx, dy, dz = hs.right.x - hs.hx, hs.right.y - hs.hy, hs.right.z - hs.hz
    return (dx * dx + dy * dy + dz * dz) > 0.0025
end

-- Where a shot starts and which way it goes. With hand aim the line runs from
-- the eye through the right palm, in the same tracking axes the level's world
-- is pinned to; otherwise it is the view direction as before, so the head aim
-- mode and the editor harness keep their old camera-driven behaviour.
function VR.aimDir()
    if VR.handAim() then
        local hs, h = VR.hs, VR.hs.right
        local dx, dy, dz = h.x - hs.hx, h.y - hs.hy, h.z - hs.hz
        local len = math.sqrt(dx * dx + dy * dy + dz * dz)
        if len > 0.001 then return Vector3(dx / len, dy / len, dz / len) end
    end
    if aimTf ~= nil then return aimTf.forward end
    local hs = VR.hs
    if hs ~= nil and hs.qx ~= nil then
        local fx = 2.0 * (hs.qx * hs.qz + hs.qw * hs.qy)
        local fy = 2.0 * (hs.qy * hs.qz - hs.qw * hs.qx)
        local fz = 1.0 - 2.0 * (hs.qx * hs.qx + hs.qy * hs.qy)
        local len = math.sqrt(fx * fx + fy * fy + fz * fz)
        if len > 0.001 then return Vector3(fx / len, fy / len, fz / len) end
    end
    return Vector3(0.0, 0.0, 1.0)
end

function VR.aimPos()
    if vr and not VR.flat and VR.handAim() then
        return Vector3(VR.k.anchorX, VR.k.anchorY, VR.k.anchorZ)
    end
    if aimTf ~= nil then return aimTf.position end
    return Vector3(VR.k.anchorX, VR.k.anchorY, VR.k.anchorZ)
end

-- The gun follows the right palm in VR when hand tracking is on, held as a
-- billboard so the sprite still reads, and scaled down to hand size. Without
-- the hand it lies where the view puts it, exactly as the head-locked gun did;
-- the bob and recoil are folded in either way, so a shot kicks both.
function VR.placeWeapon()
    local tf = VR.weaponsTf
    if tf == nil then return end
    local m = VR.weaponMotion
    if m == nil then m = { x = 0.0, y = 0.0 }; VR.weaponMotion = m end
    local px = VR.k.hudPx
    local dead = VR.death ~= nil and VR.death.active
    if not VR.handAim() or dead or VR.flat then
        tf.localPosition = Vector3(m.x * px, -m.y * px, 0.0)
        if VR.handWeapon then
            tf.localRotation = Quaternion.Euler(0.0, 0.0, 0.0)
            tf.localScale = Vector3(1.0, 1.0, 1.0)
            VR.handWeapon = false
        end
        return
    end
    local hs, hand = VR.hs, VR.hs.right
    local lx, ly, lz = VR.headLocal(hand.x - hs.hx, hand.y - hs.hy, hand.z - hs.hz)
    local len = math.sqrt(lx * lx + ly * ly + lz * lz)
    if len < 0.02 then
        if VR.handWeapon then
            tf.localRotation = Quaternion.Euler(0.0, 0.0, 0.0)
            tf.localScale = Vector3(1.0, 1.0, 1.0)
            VR.handWeapon = false
        end
        tf.localPosition = Vector3(m.x * px, -m.y * px, 0.0)
        return
    end
    local dirx, diry, dirz = lx / len, ly / len, lz / len
    local s = VR.k.handScale
    local c = VR.weaponCenter
    local cx = (c ~= nil) and c.x or 0.0
    local cy = (c ~= nil) and c.y or 0.0
    local rot = Quaternion.LookRotation(Vector3(dirx, diry, dirz), Vector3(0.0, 1.0, 0.0))
    local ox, oy, oz = VR.qrotate(rot.x, rot.y, rot.z, rot.w, cx * s, cy * s, 0.0)
    -- The HUD root sits hudDistance ahead of the eye; the sprite centre is
    -- moved from the layer's own layout origin onto the tracked palm.
    tf.localPosition = Vector3(lx - ox + m.x * px,
                               ly - oy - m.y * px,
                               lz - VR.k.hudDistance - oz)
    tf.localRotation = rot
    tf.localScale = Vector3(s, s, 1.0)
    VR.handWeapon = true
end

-- The crosshair is a child of the VR HUD root (a quad on the virtual screen)
-- so it faces the eyes already; it is slid to wherever the aim line meets that
-- screen, which keeps it on the gun's aim rather than the head's.
function VR.placeCrosshair()
    local go = VR.crossGo
    if go == nil then return end
    local show = vr and not VR.flat and not paused and VR.closing == nil
        and not (VR.death ~= nil and VR.death.active)
    if not show then
        if go.activeSelf then go:SetActive(false) end
        return
    end
    if not go.activeSelf then go:SetActive(true) end
    local ax, ay, az = 0.0, 0.0, 1.0
    if VR.handAim() then
        local hs, hand = VR.hs, VR.hs.right
        local lx, ly, lz = VR.headLocal(hand.x - hs.hx, hand.y - hs.hy, hand.z - hs.hz)
        local len = math.sqrt(lx * lx + ly * ly + lz * lz)
        if len > 0.001 then ax, ay, az = lx / len, ly / len, lz / len end
    end
    local d = VR.k.hudDistance
    go.transform.localPosition = Vector3(ax * d, ay * d, az * d - d)
end

-- Turns the world so that the way the head points now is the way the level
-- starts the player facing.
function VR.calibrate()
    worldYaw = VR.headYaw() - levelYaw0
end

-- The body takes the head's heading (local to the world, which is turned).
function VR.face()
    yaw = VR.headYaw() - worldYaw
    playerTf.localRotation = Quaternion.Euler(0.0, yaw, 0.0)
end

function VR.place()
    local lp = playerTf.localPosition
    local ex, ey, ez = lp.x, lp.y + eyeBase - (VR.viewDrop or 0.0), lp.z
    local a = worldYaw * VR.k.deg2rad
    local c, s = math.cos(a), math.sin(a)
    local t = world.transform
    -- The death roll is applied to the world, not the tracked head: a platform
    -- camera cannot be told to roll, and turning the level round the pinned eye
    -- is the same picture.
    t.rotation = Quaternion.Euler(0.0, worldYaw, VR.viewRoll or 0.0)
    t.position = Vector3(VR.k.anchorX - (ex * c + ez * s),
                         VR.k.anchorY - ey,
                         VR.k.anchorZ - (-ex * s + ez * c))
    -- The colliders moved with the root; the physics scene has to hear of it
    -- before the next move.
    Physics.SyncTransforms()
end

-- Doom sprites are billboards: pickups and monsters always turn their front
-- toward the eye, whatever way the player looks at them. Only the yaw turns,
-- as in the original; the crossed quad behind the front is then edge-on and
-- drops out of sight. Runs after VR.place, because that is what moves the
-- world round the head.
function VR.billboards()
    local eye = aimTf and aimTf.position
    if eye == nil then return end

    local function face(tf)
        local p = tf.position
        local dx, dz = eye.x - p.x, eye.z - p.z
        if dx * dx + dz * dz > 0.0001 then
            tf.rotation = Quaternion.LookRotation(Vector3(dx, 0.0, dz), Vector3(0.0, 1.0, 0.0))
        end
    end

    for i = 1, #items do
        local it = items[i]
        if not it.taken then face(it.tf) end
    end
    for i = 1, #MON.list do
        face(MON.list[i].tf)
    end
end

----------------------------------------------------------------------
-- screen fades: level entry, death and the restart between them
----------------------------------------------------------------------

-- The black screen is a clone of the menu's dim quad: it already blends, and
-- it lives beside the head, not inside a level, so rebuilding the world does
-- not take it away with the old one.
function VR.setFade(a)
    local go = VR.fadeGo
    if go == nil then return end
    if a <= 0.002 then
        if VR.fadeOn then
            local mat = VR.fadeMat
            if mat ~= nil then
                pcall(function() mat.color = CS.UnityEngine.Color(0.0, 0.0, 0.0, 0.0) end)
            end
            go:SetActive(false)
            VR.fadeOn = false
        end
        return
    end
    if not VR.fadeOn then
        go:SetActive(true)
        VR.fadeOn = true
    end
    if a > 1.0 then a = 1.0 end
    -- The cloned material is an instance, so its own colour can be written
    -- directly: the platform's SetColor helper is kept for the case where the
    -- clone failed, but it is not relied on (it needs a material property the
    -- target build may not expose).
    local mat = VR.fadeMat
    if mat ~= nil then
        pcall(function() mat.color = CS.UnityEngine.Color(0.0, 0.0, 0.0, a) end)
    end
    EMRAPI.Scene:SetColor(go, 0.0, 0.0, 0.0, a)
end

-- The menu closes as a map is chosen: the page shrinks toward its centre while
-- the screen goes to black, and only then is the level built — behind the black,
-- so the new map is never seen half-assembled. `action` is what starts it.
function VR.beginPick(action)
    if VR.closing ~= nil or action == nil then return end
    VR.closing = { t = 0.0, dur = 0.30, action = action, base = nil }
    local go = VR.menuGo
    if go ~= nil then
        local ok, s = pcall(function() return go.transform.localScale end)
        if ok and s ~= nil then VR.closing.base = Vector3(s.x, s.y, s.z) end
    end
    SND.play("dsswtchx")
end

function VR.stepPick(dt)
    local c = VR.closing
    if c == nil then return false end
    c.t = c.t + dt
    local p = c.t / c.dur
    if p > 1.0 then p = 1.0 end
    local go = VR.menuGo
    if go ~= nil and c.base ~= nil then
        local k = 1.0 - 0.18 * p
        pcall(function()
            go.transform.localScale = Vector3(c.base.x * k, c.base.y * k, c.base.z)
        end)
    end
    VR.setFade(p)
    if p >= 1.0 then
        VR.closing = nil
        if go ~= nil and c.base ~= nil then
            pcall(function() go.transform.localScale = c.base end)
        end
        c.action()
    end
    return true
end

-- A new level opens from black: a short hold, then the picture fades up.
function VR.beginIntro()
    VR.setFade(1.0)
    VR.intro = 0.0
end

function VR.updateIntro(dt)
    if VR.intro == nil then return end
    VR.intro = VR.intro + dt
    local a = 1.0
    if VR.intro > 0.20 then a = 1.0 - (VR.intro - 0.20) / 0.80 end
    if a < 0.0 then a = 0.0 end
    VR.setFade(a)
    if a <= 0.0 then VR.intro = nil end
end

-- The body falls: the view drops to the floor and rolls, while the weapon goes
-- down out of sight. The input is frozen for the fall; the script waits for a
-- fresh button after it, so the shot that killed the player cannot skip it.
function VR.beginDeath(drop, roll)
    VR.death = {
        active = true, phase = "fall", tic = 0, dur = 44,
        drop = drop, roll = roll, prevHeld = true,
    }
    VR.viewDrop, VR.viewRoll = 0.0, 0.0
    if hudRef ~= nil then
        hudRef:SetFlash(false)
        -- The original floods the screen red as the body goes down, and it
        -- stays red behind the death screen.
        hudRef:SetTint(0.62, 0.02, 0.02, 0.62)
        hudRef:SetWeaponMotion(0.0, WEAPON_SWITCH_DEPTH)
    end
end

function VR.stepDeath()
    local d = VR.death
    if d == nil or not d.active or d.phase ~= "fall" then return end

    d.tic = d.tic + 1
    local p = d.tic / (d.dur or 44)
    if p > 1.0 then p = 1.0 end
    -- Gravity rather than a smoothstep: the eye hangs for a moment, then the
    -- floor comes up fast, with a few centimetres of rebound as the body
    -- settles.
    local fall = p * p
    if p > 0.92 then
        fall = 1.0 - 0.015 * math.sin(((p - 0.92) / 0.08) * math.pi)
    end
    VR.viewDrop = d.drop * fall
    VR.viewRoll = (d.roll or 0.0) * fall

    -- The world camera in the window build (and on the 2D panel) is the one
    -- that has to be lowered; in VR VR.place reads the offsets instead.
    if camTf ~= nil and (not vr or VR.flat) then
        camTf.localPosition = Vector3(0.0, eyeBase - VR.viewDrop, 0.0)
        camTf.localRotation = Quaternion.Euler(0.0, 0.0, VR.viewRoll)
    end

    if d.tic >= (d.dur or 44) then
        d.phase = "wait"
        d.prevHeld = true
        -- A dimmed list over the corpse: the original's "press use" screen.
        -- Only the VR menu can write a list; the window menu has fixed pages,
        -- so there the lowered view itself waits for the key.
        if menuRef ~= nil and VR.listMenu then
            menuMode = "dead"
            menuRef:OpenList(TEXT.cur().died, { TEXT.cur().anyKey }, 0)
            paused = true
        end
    end
end

-- Returns true when the level has just been rebuilt around the player.
function VR.updateDeath(dt)
    local d = VR.death
    if d == nil or not d.active then return false end

    if d.phase == "wait" then
        local held = false
        for i = 0, 19 do
            if button(i) then held = true break end
        end
        if VR.hs ~= nil and (VR.hs.fire or VR.hs.use) then held = true end
        if editorInput and Input.anyKeyDown then held = true end
        if not held then d.prevHeld = false end
        if held and not d.prevHeld then
            d.phase = "restart"
            d.restartT = 0.0
            VR.setFade(1.0)
            if menuRef ~= nil then menuRef:Close() end
            paused = false
            menuMode = "main"
        end
    elseif d.phase == "restart" then
        d.restartT = (d.restartT or 0.0) + dt
        if d.restartT >= 0.28 then
            local index = levelIndex
            VR.death = nil
            VR.viewDrop, VR.viewRoll = 0.0, 0.0
            startLevel(index)               -- a full rebuild, not a teleport
            return true
        end
    end
    return false
end


-- The 2D screen. The level's own camera was given a render texture when the
-- world was baked (the window build showed it through a RawImage); here a quad
-- standing in the room shows the same picture, which turns the old windowed
-- view into a flat panel in a scene app. The world is then parked far below the
-- platform's scene, so only that camera ever sees it.
--
-- The panel is put down once, a couple of metres ahead of where the player
-- stands in the hub, and is not attached to the head: the hub stays around the
-- player and the picture is a window into the level they can walk up to, not a
-- HUD that follows the gaze.
--
-- A world built on the device from a user's WAD has no Camera component at all
-- (VR always drew from the head, so the "Camera" child is an empty transform),
-- so one is made here with its own render texture — otherwise a CUSTOM WAD
-- could not be played in 2D.
--
-- Every step is guarded: if the prefab or the camera cannot be had, the screen
-- stays down and the game falls back to the level pinned to the head — the body
-- stops following the head, so turning your head no longer swings the picture.
-- The bar and the menu are laid out for a one-metre panel, so in 2D they are
-- scaled up to the screen's width: hung at the screen's distance they then
-- cover exactly the same angle as the picture does.
function VR.fitPanel(go)
    if go == nil or not VR.flat then return end
    local w = VR.k.screenWidth * VR.k.hudDistance / VR.k.screenDistance
    go.transform.localScale = Vector3(w, w, 1.0)
end

function VR.attachScreen(camTf)
    local ok, screen = pcall(function()
        if camTf == nil then return nil end

        local cam, rt = nil, nil
        local found = camTf:GetComponent("Camera")
        if found ~= nil and not found:Equals(nil) then
            cam = found
            rt = cam.targetTexture
        end
        if cam == nil or rt == nil then
            -- Same picture the baked camera makes: 640 x 400, 64 degrees.
            cam = camTf.gameObject:AddComponent(typeof(CS.UnityEngine.Camera))
            rt = CS.UnityEngine.RenderTexture(640, 400, 24)
            cam.targetTexture = rt
            cam.fieldOfView = 64.0
            cam.nearClipPlane = 0.05
            cam.farClipPlane = (VR.farClip > 0) and VR.farClip or 400.0
            cam.clearFlags = CS.UnityEngine.CameraClearFlags.SolidColor
            cam.backgroundColor = CS.UnityEngine.Color(0, 0, 0, 1)
            VR.screenRt = rt
        end

        -- A weak GPU does not need a 640 x 400 picture for a panel two metres
        -- away: the low preset halves each side and costs a quarter of the
        -- pixels, which is indistinguishable at that distance.
        if VR.screenMax > 0 and rt ~= nil and rt.width > VR.screenMax then
            local w = VR.screenMax
            local h = math.floor(w * 0.625 + 0.5)
            local small = CS.UnityEngine.RenderTexture(w, h, 24)
            cam.targetTexture = small
            rt = small
            VR.screenRt = small
        end
        if VR.farClip > 0 then
            pcall(function() cam.farClipPlane = VR.farClip end)
        end

        -- An XR camera draws both eyes, and into a render texture that comes out
        -- as a stereo pair side by side: on the device the screen then showed the
        -- level twice, one copy per eye, and could not be fused. This camera is a
        -- plain viewfinder, so it renders a single mono picture.
        pcall(function()
            cam.stereoTargetEye = CS.UnityEngine.StereoTargetEyeMask.None
        end)

        local go = EMRAPI.Bundle:Instantiate("DoomFlatScreen")
        if go == nil then return nil end

        local renderer = go:GetComponent("MeshRenderer")
        if renderer == nil then return nil end
        -- Point the quad at the very texture the camera writes to, whatever the
        -- baked material happened to carry.
        renderer.material.mainTexture = rt

        -- A fixed panel in the hub at eye height, a couple of metres ahead in
        -- the direction the body faces. Only the heading counts: looking down
        -- must not plant the screen in the floor, and the panel does not tilt
        -- with the head. It is not parented to the head, so turning away leaves
        -- it where it was put.
        local placed = false
        pcall(function()
            local cam = CS.UnityEngine.Camera.main
            if cam ~= nil and not cam:Equals(nil) then
                local ht = cam.transform
                local yawDeg = ht.eulerAngles.y
                local a = yawDeg * VR.k.deg2rad
                local p = ht.position
                go.transform.position = Vector3(
                    p.x + math.sin(a) * VR.k.screenDistance,
                    p.y,
                    p.z + math.cos(a) * VR.k.screenDistance)
                go.transform.rotation = Quaternion.Euler(0.0, yawDeg, 0.0)
                placed = true
            end
        end)
        if not placed then
            -- No platform camera to measure from: the reported head pose still
            -- says where the eyes are and which way they point.
            pcall(function()
                local i = EMRAPI.Input
                local hy = VR.headYaw() * VR.k.deg2rad
                go.transform.position = Vector3(
                    i:GetHeadPositionX() + math.sin(hy) * VR.k.screenDistance,
                    i:GetHeadPositionY(),
                    i:GetHeadPositionZ() + math.cos(hy) * VR.k.screenDistance)
                go.transform.rotation = Quaternion.Euler(0.0, hy * VR.k.rad2deg, 0.0)
            end)
        end
        -- 320 x 200 is 8:5, so the panel is 0.625 as tall as it is wide. The
        -- width comes from the layout: in 2D it is metres, chosen with the
        -- distance so the picture spans a sane angle.
        local w = VR.k.screenWidth
        go.transform.localScale = Vector3(w, w * 0.625, 1.0)

        -- The bar, the gun and the menus belong on the panel, not in front of
        -- the eyes: same place and heading, a centimetre or two nearer so they
        -- draw over the picture. Their prefabs are one metre wide, so they take
        -- the panel's width and cover exactly the same angle.
        --
        -- They are detached from the head first: the bar and the menu are hung
        -- with AttachToHeadAt, and a child of the head keeps following it — the
        -- panel stayed put while the menu rode along with the camera. Their own
        -- parent is the world, so they are hidden until they are put down.
        local function hang(target, toward)
            if target == nil then return end
            pcall(function()
                target.transform.parent = nil
                target.transform.position =
                    go.transform.position - go.transform.forward * toward
                target.transform.rotation = go.transform.rotation
                target.transform.localScale = Vector3(w, w, 1.0)
                target:SetActive(true)
            end)
        end
        hang(VR.hudGo, 0.01)
        hang(VR.menuGo, 0.02)

        -- The screen flash is a frame around the picture; on the panel it is
        -- one screen big instead of covering the room.
        if VR.hudGo ~= nil then
            local tint = VR.hudGo.transform:Find("Tint")
            if tint ~= nil then tint.localScale = Vector3(1.0, 0.625, 1.0) end
        end

        camTf.gameObject:SetActive(true)
        return go
    end)

    VR.screen = ok and screen ~= nil
    if VR.screen then
        VR.screenGo = screen
    else
        EMRAPI:LogWarning("[Doom] no 2D screen (" .. tostring(screen) ..
                          "); the level is pinned to the head instead")
        -- The bar was hung close for the screen; without one it goes back to
        -- the VR distance, or it would fill half the view.
        if VR.hudGo ~= nil then
            pcall(function()
                EMRAPI.Scene:AttachToHeadAt(VR.hudGo, 0.0, 0.0, 1.0)
                VR.hudGo.transform.localScale = Vector3(1.0, 1.0, 1.0)
                VR.hudGo:SetActive(true)
            end)
        end
        if VR.menuGo ~= nil then
            pcall(function()
                EMRAPI.Scene:AttachToHeadAt(VR.menuGo, 0.0, 0.0, VR.k.menuDistance)
                VR.menuGo.transform.localScale = Vector3(1.0, 1.0, 1.0)
                VR.menuGo:SetActive(true)
            end)
        end
    end
    return VR.screen
end


-- The gun and its muzzle flash are cut off at the status bar's top edge, the
-- way Doom's 3D view ends there; a quad has no edge of its own. The plane is a
-- single shader property rebuilt from the bar's own transform, so it follows
-- the head in VR and the panel in 2D. The bar's top is row 168 of 200, which is
-- -0.2125 m in the prefab's local space.
function VR.updateClip()
    local go = VR.hudGo
    if go == nil then return end
    -- A gun in the hand hangs below the bar, where the head-locked gun would
    -- be cut off; the plane is pushed far below the level so nothing clips.
    if VR.handWeapon and vr and not VR.flat then
        pcall(function()
            CS.UnityEngine.Shader.SetGlobalVector("_HudClipPlane",
                CS.UnityEngine.Vector4(0.0, 1.0, 0.0, 1000.0))
        end)
        return
    end
    pcall(function()
        local tf = go.transform
        local up = tf.up
        local p = tf.position + up * (-0.2125 * tf.localScale.y)
        local d = -(up.x * p.x + up.y * p.y + up.z * p.z)
        CS.UnityEngine.Shader.SetGlobalVector("_HudClipPlane",
            CS.UnityEngine.Vector4(up.x, up.y, up.z, d))
    end)
end

-- Leaving the game. The launcher left a callback in the shared globals: it
-- destroys this prefab (running onDestroy below, which takes the world, the bar,
-- the menu and the screen down) and brings its own room and panel back. That
-- keeps the bundle loaded. Asking the platform to exit from inside the game is
-- what used to leave the launcher's objects standing with unloaded shaders —
-- the pink window and room after Quit.
function VR.quit()
    if VR.dmLeaveRoom ~= nil then VR.dmLeaveRoom() end
    local ok, back = pcall(function() return _G.DOOM_RETURN_TO_LOBBY end)
    if ok and type(back) == "function" then
        pcall(back)
        return
    end
    -- A build without the launcher (the VR probe package): exit as before.
    pcall(function() EMRAPI.App:RequestExit() end)
end

-- The status bar and the weapon in hand, for VR. The window build drives a C#
-- component (DoomHud) that does not run on the device, so here the same calls
-- land on a table that switches pre-built quads on and off. Everything it
-- shows was baked by VrHudBuilder: one quad per digit, face, key and weapon.
function VR.makeHud(go)
    local root = go.transform
    local hud = {}

    local function child(path)
        return root:Find(path).gameObject
    end

    -- Shows one quad in a slot and hides the one it replaces.
    local shown = {}
    local function show(slot, quad)
        local old = shown[slot]
        if old == quad then return end
        if old ~= nil then old:SetActive(false) end
        if quad ~= nil then quad:SetActive(true) end
        shown[slot] = quad
    end

    local digits = {}
    for _, well in ipairs({ "Ammo", "Health", "Armor" }) do
        for slot = 1, 3 do
            for d = 0, 9 do
                digits[well .. slot .. d] = child(well .. slot .. "/d" .. d)
            end
        end
    end

    -- Three slots, leading zeros left blank as in the original: 50 reads " 50".
    local function setNumber(well, value)
        value = math.floor(value)       -- a float would build the key "Ammo30.0"
        if value < 0 then
            -- The fists and the chainsaw show no ammo, as in the original.
            show(well .. 1, nil) show(well .. 2, nil) show(well .. 3, nil)
            return
        end
        if value > 999 then value = 999 end
        local hundreds = math.floor(value / 100)
        local tens = math.floor(value / 10) % 10
        show(well .. 1, value >= 100 and digits[well .. 1 .. hundreds] or nil)
        show(well .. 2, value >= 10 and digits[well .. 2 .. tens] or nil)
        show(well .. 3, digits[well .. 3 .. (value % 10)])
    end

    local faces = {}
    for i = 0, 14 do faces[i] = child("Face/f" .. i) end
    local faceDead = child("Face/dead")
    local faceVariant, faceClock = 0, 0.0
    local curHealth, curWeapon, flashOn = 100, 2, false

    local function setFace()
        if curHealth <= 0 then
            show("face", faceDead)
            return
        end
        -- Expression changes every 20 health and looks alarmed below 40; inside
        -- a tier it steps through three idle frames.
        local tier = curHealth > 80 and 0 or curHealth > 60 and 1 or
                     curHealth > 40 and 2 or curHealth > 20 and 3 or 4
        show("face", faces[tier * 3 + faceVariant])
    end

    local weaponIdle, weaponFlash, weaponNumber, weaponFrames = {}, {}, {}, {}
    local function childOrNil(path)
        local tf = root:Find(path)
        return tf ~= nil and tf.gameObject or nil
    end
    for w = 1, 8 do
        weaponIdle[w] = child("Weapons/Weapon" .. w)
        -- Not every weapon has a muzzle flash: the chainsaw and the fists do
        -- not, so their quad is simply absent.
        weaponFlash[w] = childOrNil("Weapons/Flash" .. w)
        -- The arms panel numbers only slots 2..7, as the original's does; the
        -- fists and the chainsaw have no number and leave the panel dim.
        if w >= 2 and w <= 7 then weaponNumber[w] = child("W" .. w) end
        -- Frame 0 is the idle gun; the firing frames are Weapon<w>_<f> in the
        -- same numbering the schedule uses, and a lump the WAD lacked is
        -- simply absent.
        local frames = { [0] = weaponIdle[w] }
        for f = 1, 8 do frames[f] = childOrNil("Weapons/Weapon" .. w .. "_" .. f) end
        weaponFrames[w] = frames
    end

    local function setWeapon()
        show("weapon", weaponIdle[curWeapon])
        weaponAnim.shown = 0
        show("flash", flashOn and weaponFlash[curWeapon] or nil)
        -- Where the middle of this weapon's picture sits on the virtual
        -- screen: the hand-held gun is moved by that much so its centre lands
        -- on the palm instead of the sprite's quilt corner.
        local idle = weaponIdle[curWeapon]
        if idle ~= nil then VR.weaponCenter = idle.transform.localPosition end
        -- The weapon in hand is drawn at full strength, the rest dimmed.
        for w = 2, 7 do
            EMRAPI.Scene:SetColor(weaponNumber[w], 1.0, 1.0, 1.0, w == curWeapon and 1.0 or 0.45)
        end
        if VR.placeWeapon ~= nil then VR.placeWeapon() end
    end

    local weaponsTf = root:Find("Weapons")
    VR.weaponsTf = weaponsTf
    VR.handWeapon = false
    if VR.weaponMotion == nil then VR.weaponMotion = { x = 0.0, y = 0.0 } end
    local crossTf = root:Find("Crosshair")
    if crossTf ~= nil then
        VR.crossGo = crossTf.gameObject
        VR.crossGo:SetActive(false)
    end
    local tintGo = child("Tint")
    local tintOn = false

    local cards, skulls = {}, {}
    for i = 0, 2 do
        cards[i] = child("KeyCard" .. i)
        skulls[i] = child("KeySkull" .. i)
    end

    function hud:SetValues(health, ammoCount, armorCount, weapon)
        setNumber("Health", health)
        if ammoCount < 0 then
            -- The fists and the chainsaw show no ammo, as in the original.
            show("Ammo1", nil) show("Ammo2", nil) show("Ammo3", nil)
        else
            setNumber("Ammo", ammoCount)
        end
        setNumber("Armor", armorCount)
        local weaponChanged = weapon ~= curWeapon
        curHealth, curWeapon = health, weapon
        setFace()
        if weaponChanged or shown.weapon == nil then setWeapon() end
    end

    function hud:SetKeys(blue, yellow, red, blueSkull, yellowSkull, redSkull)
        local have = { [0] = blue, yellow, red }
        local skull = { [0] = blueSkull, yellowSkull, redSkull }
        for i = 0, 2 do
            show("card" .. i, (have[i] and not skull[i]) and cards[i] or nil)
            show("skull" .. i, (have[i] and skull[i]) and skulls[i] or nil)
        end
    end

    function hud:SetFlash(on)
        if flashOn == on then return end
        flashOn = on
        show("flash", on and weaponFlash[curWeapon] or nil)
    end

    -- Where the gun sits against its resting place, in Doom's screen units with
    -- +y downwards.
    function hud:SetWeaponMotion(x, y)
        if VR.weaponMotion == nil then VR.weaponMotion = { x = 0.0, y = 0.0 } end
        VR.weaponMotion.x, VR.weaponMotion.y = x, y
        if VR.placeWeapon ~= nil then VR.placeWeapon() end
    end

    -- One frame of the firing state: 0 the idle gun, then the flash/recoil
    -- frames. A gap in what the WAD had falls back to the nearest earlier
    -- frame, and the idle one beyond that.
    function hud:SetWeaponFrame(frame)
        local frames = weaponFrames[curWeapon]
        if frames == nil then return end
        local quad = frames[frame]
        local fallback = frame - 1
        while quad == nil and fallback > 0 do
            quad = frames[fallback]
            fallback = fallback - 1
        end
        show("weapon", quad or frames[0])
    end

    function hud:SetTint(r, g, b, a)
        local on = a > 0.002
        local alpha = a > 1.0 and 1.0 or a
        if on then
            EMRAPI.Scene:SetColor(tintGo, r, g, b, alpha)
            VR.tintR, VR.tintG, VR.tintB, VR.tintA = r, g, b, alpha
        else
            VR.tintA = 0.0
        end
        if on ~= tintOn then
            tintOn = on
            tintGo:SetActive(on)
        end
    end

    -- The face idles on its own clock: a new frame about once a second.
    function hud:Tick(dt)
        faceClock = faceClock + dt
        if faceClock >= 1.0 then
            faceClock = 0.0
            faceVariant = math.random(0, 2)
            if curHealth > 0 then setFace() end
        end
    end

    function hud:Destroy()
        -- EMRAPI's Destroy leaves objects standing on iOS, and here they stand
        -- in front of the eyes: the pink bar stayed on screen after Quit.
        VR.discard(go)
        if VR.weaponsTf == weaponsTf then VR.weaponsTf = nil end
        VR.crossGo = nil
        VR.handWeapon = false
    end

    return hud
end

-- The menus, for VR: the same calls the script makes on the C# DoomMenu, landing
-- on a table that shows pre-built quads (VrHudBuilder). Pages: 0 title, 1 pause
-- list, 2 level list, and 3, a list the script writes at runtime (the WAD files
-- in the app's folder, the maps of one) out of Doom's font, one quad a letter.
-- The chosen item is drawn at full strength, the rest dimmed, and only the
-- chosen item has its skull beside it.
function VR.makeMenu(go)
    local root = go.transform
    local menu = {}
    local px = VR.k.hudPx

    local function exists(tf)
        return tf ~= nil and not tf:Equals(nil)
    end

    local pageNames = { [0] = "Main", [1] = "Pause", [2] = "Levels" }
    local pages, items, cursors = {}, {}, {}
    for page = 0, 2 do
        local path = "Panel/" .. pageNames[page]
        pages[page] = root:Find(path).gameObject
        items[page], cursors[page] = {}, {}
        -- Items and their cursors are numbered from 0 and stop at the first gap.
        local i = 0
        while exists(root:Find(path .. "/Item" .. i)) do
            items[page][i + 1] = root:Find(path .. "/Item" .. i).gameObject
            cursors[page][i + 1] = root:Find(path .. "/Cursor" .. i).gameObject
            i = i + 1
        end
    end

    local panel = root:Find("Panel").gameObject
    local noticeTf = root:Find("Panel/Notice")
    local open, selected = false, 0

    -- The black screen is hung beside the eye, not kept inside the prefab, so a
    -- menu built again would leave the old one standing in front of the player
    -- for ever, dimming everything drawn under it. Sweep the leftovers first:
    -- they are scene roots named DoomFade and nothing else owns them.
    do
        local ok, roots = pcall(function()
            return CS.UnityEngine.SceneManagement.SceneManager.GetActiveScene():GetRootGameObjects()
        end)
        if ok and roots ~= nil then
            for i = 0, roots.Length - 1 do
                local old = roots[i]
                if old ~= nil and old.name == "DoomFade" then VR.discard(old) end
            end
        end
    end
    VR.fadeGo, VR.fadeOn, VR.fadeMat = nil, nil, nil

    -- The black screen that hides a level change. It is a copy of the menu dim
    -- (already alpha blended) and hangs 12 cm in front of the eye, wide enough
    -- to cover the field of view. Cloning its material keeps the menu's own dim
    -- at its baked level while the fade moves.
    local dim = root:Find("Panel/Dim")
    if exists(dim) then
        local fade = VR.clone(dim.gameObject)
        if fade ~= nil then
            fade.name = "DoomFade"
            fade.transform:SetParent(nil, false)
            local rend = fade:GetComponent("MeshRenderer")
            if rend ~= nil and not rend:Equals(nil) then
                local okMat, mat = pcall(function()
                    return CS.UnityEngine.Material(rend.sharedMaterial)
                end)
                if okMat and mat ~= nil then
                    -- Drawn from both sides and over everything: the screen is
                    -- held 12 cm from the eye, and which way its normal ends up
                    -- after the attach is not worth guessing.
                    pcall(function() mat:SetFloat("_Cull", 0.0) end)
                    pcall(function() mat.renderQueue = 4020 end)
                    rend.sharedMaterial = mat
                    VR.fadeMat = mat
                end
            end
            if vr then
                EMRAPI.Scene:AttachToHeadAt(fade, 0.0, 0.0, 0.12)
            elseif camTf ~= nil then
                fade.transform:SetParent(camTf, false)
                fade.transform.localPosition = Vector3(0.0, 0.0, 0.12)
            end
            -- The quad's front is +Z, the same way the eye looks; half a turn
            -- puts its face toward the player.
            fade.transform.localRotation = Quaternion.Euler(0.0, 180.0, 0.0)
            fade.transform.localScale = Vector3(0.70, 0.44, 1.0)
            fade:SetActive(false)
            VR.fadeGo = fade
            VR.fadeOn = false
        end
    end

    -- In 2D the menu sits on the panel instead of across the room. The dim and
    -- the title picture are four screens wide so they cover the view when the
    -- menu is held close; on the panel they shrink to exactly one screen.
    if VR.flat then
        local dim = root:Find("Panel/Dim")
        if exists(dim) then dim.localScale = Vector3(1.0, 0.625, 1.0) end
        local back = root:Find("Panel/Main/Backdrop")
        if exists(back) then back.localScale = Vector3(1.0, 0.625, 1.0) end
    end

    ----------------------------------------------------------------------
    -- every page is drawn from the glyph atlas
    ----------------------------------------------------------------------
    -- The font carries Latin and Cyrillic, so the language can change without
    -- baking another set of words. The pages the prefab still bakes (title art
    -- and level art) stay as backdrops; their baked English words are hidden.
    local ROWS, ROW_TOP, ROW_STEP, ITEM_LEFT = 8, 40, 16, 97
    local dyn = { labels = {}, header = {}, title = "", objects = {}, first = 0,
                  top = ROW_TOP, left = ITEM_LEFT, titleTop = 8, titleScale = 1.0,
                  headerTop = 34, headerStep = 14 }
    local dynGo = CS.UnityEngine.GameObject("Dyn")
    dynGo.transform:SetParent(root:Find("Panel"), false)
    pages[3] = dynGo
    local fontGo
    -- Two alphabets in one prefab: the typeface ("g"/"d") carries Cyrillic,
    -- Doom's own WAD font ("w"/"x") is the English page, as in the original.
    local glyph, wadGlyph, wadCount, interCount = {}, {}, 0, 0
    local skull = cursors[2][1]
    -- Which page is up: 0 title, 1 pause, 2 level list, 3 a list the script
    -- writes, 4 the gamepad notice.
    local kind = 0

    for p = 0, 2 do
        for i = 1, #items[p] do
            if exists(items[p][i]) then items[p][i]:SetActive(false) end
            if exists(cursors[p][i]) then cursors[p][i]:SetActive(false) end
        end
    end

    local function loadFont()
        if fontGo ~= nil then return end
        fontGo = EMRAPI.Bundle:Instantiate("DoomVrFont")
        if fontGo == nil then error("DoomVrFont is not in the bundle") end
        local ftf = fontGo.transform
        for i = 0, ftf.childCount - 1 do
            local g = ftf:GetChild(i)
            local name = g.name
            local code = tonumber(string.sub(name, 2))
            if code ~= nil then
                local prefix = string.sub(name, 1, 1)
                local set = (prefix == "w" or prefix == "x") and wadGlyph or glyph
                local rec = set[code]
                if rec == nil then
                    rec = { w = 0.0, h = 0.0, left = 0.0, dy = 0.0, adv = 0.0 }
                    set[code] = rec
                    if set == wadGlyph then wadCount = wadCount + 1
                    else interCount = interCount + 1 end
                end
                rec.w = g.localScale.x / px
                rec.h = g.localScale.y / px
                rec.adv = g.localScale.z / px
                rec.left = g.localPosition.x / px - rec.w / 2
                rec.dy = -g.localPosition.y / px - rec.h / 2
                if prefix == "g" or prefix == "w" then rec.bright = g.gameObject
                else rec.dim = g.gameObject end
            end
        end
        fontGo:SetActive(false)
    end

    -- The alphabet the pages are drawn in. Russian needs the typeface: the WAD
    -- pictures are capitals only and have no Cyrillic at all.
    local function activeSet()
        if SET.lang == "en" and wadCount > 0 then return wadGlyph end
        return glyph
    end

    -- UTF-8 to code points: a Russian letter is two bytes, so the old
    -- byte-per-character loop would split every word in half.
    local function codePoints(text)
        local out, i, n = {}, 1, #text
        while i <= n do
            local c = text:byte(i)
            local cp, len
            if c < 0x80 then cp, len = c, 1
            elseif c < 0xE0 then cp, len = c % 0x20, 2
            elseif c < 0xF0 then cp, len = c % 0x10, 3
            else cp, len = c % 0x08, 4 end
            for k = 1, len - 1 do cp = cp * 64 + (text:byte(i + k) or 0) % 64 end
            out[#out + 1] = cp
            i = i + len
        end
        return out
    end

    -- Doom's own capitals are wide: at the same cap height an English line runs
    -- wider than the typeface's and crowds the edges of the notice card. Drawing
    -- them a little smaller keeps both languages inside the same frame.
    local WAD_FIT = 0.88

    -- A line's width in screen units; a character the font lacks is a space.
    local function textWidth(text, scale)
        local set = activeSet()
        local k = (set == wadGlyph) and WAD_FIT or 1.0
        local width = 0
        for _, cp in ipairs(codePoints(text)) do
            local g = set[cp] or glyph[cp]
            width = width + (g ~= nil and g.adv or 4) * k
        end
        return width * (scale or 1.0)
    end

    -- One line as an object of glyph quads, its top-left corner at (x, top) on
    -- the 320 x 200 screen. The dim glyphs are baked darker, so a line that is
    -- not chosen costs no per-object colour. A scale above one makes a heading.
    local function makeLabel(text, x, top, bright, scale)
        scale = scale or 1.0
        local set = activeSet()
        local step = scale * ((set == wadGlyph) and WAD_FIT or 1.0)
        local label = CS.UnityEngine.GameObject("Label")
        label.transform:SetParent(dynGo.transform, false)
        local pen = 0
        for _, cp in ipairs(codePoints(text)) do
            local g = set[cp] or glyph[cp]
            if g == nil then
                pen = pen + 4 * step
            elseif g.w <= 0.0 then
                pen = pen + g.adv * step
            else
                local source = bright and g.bright or g.dim
                if source ~= nil then
                    local quad = VR.clone(source)
                    quad.transform:SetParent(label.transform, false)
                    quad.transform.localPosition =
                        Vector3((x + pen + (g.left + g.w / 2) * step - 160) * px,
                                (100 - (top + (g.dy + g.h / 2) * step)) * px, 0.0)
                    local size = quad.transform.localScale
                    quad.transform.localScale =
                        Vector3(size.x * step, size.y * step, size.z)
                    quad:SetActive(true)
                end
                pen = pen + g.adv * step
            end
        end
        return label
    end

    local function centred(text, top, bright, scale)
        local x = 160 - textWidth(text, scale) / 2
        if x < 8 then x = 8 end
        return makeLabel(text, x, top, bright, scale)
    end

    local function clearDyn()
        for i = 1, #dyn.objects do VR.discard(dyn.objects[i]) end
        dyn.objects = {}
    end

    local function drawDyn()
        loadFont()
        clearDyn()
        local n = #dyn.labels
        if selected < dyn.first then
            dyn.first = selected
        elseif selected >= dyn.first + ROWS then
            dyn.first = selected - ROWS + 1
        end
        if dyn.first < 0 then dyn.first = 0 end

        if dyn.title ~= "" then
            dyn.objects[#dyn.objects + 1] =
                centred(dyn.title, dyn.titleTop, true, dyn.titleScale)
        end
        -- The gamepad notice says its piece above the button.
        for i = 1, #dyn.header do
            dyn.objects[#dyn.objects + 1] =
                centred(dyn.header[i], dyn.headerTop + (i - 1) * dyn.headerStep, true)
        end

        for row = 0, ROWS - 1 do
            local index = dyn.first + row
            if index >= n then break end
            local top = dyn.top + row * ROW_STEP
            dyn.objects[#dyn.objects + 1] = makeLabel(dyn.labels[index + 1], dyn.left, top, index == selected)

            if index == selected and skull ~= nil then
                -- The skull sits left of the words, centred on a line 8 units tall.
                local clone = VR.clone(skull)
                clone.transform:SetParent(dynGo.transform, false)
                clone.transform.localPosition =
                    Vector3((dyn.left - 4 - 10 - 160) * px, (100 - (top + 4 - 2)) * px, 0.0)
                clone:SetActive(true)
                dyn.objects[#dyn.objects + 1] = clone
            end
        end
    end

    ----------------------------------------------------------------------

    -- Every page is a list of words now, so the count and the drawing are the
    -- same for the title, the pause list, the level list and the options.
    local function count()
        return #dyn.labels
    end

    local function apply()
        -- The prefab's pages keep their art: the title picture behind the main
        -- menu and the episode picture over the level list. Their baked English
        -- words were hidden at start, the font draws the rest.
        -- The title and level art in the prefab are English pictures, so a
        -- translation cannot reuse them; the words are all drawn from the atlas.
        pages[0]:SetActive(false)
        pages[1]:SetActive(false)
        pages[2]:SetActive(false)
        pages[3]:SetActive(true)
        -- The gamepad notice's card is a baked page of its own.
        if noticeTf ~= nil and not noticeTf:Equals(nil) then
            noticeTf.gameObject:SetActive(kind == 4)
        end
        drawDyn()
    end

    local function show(newKind, title, labels, top, header, start)
        kind = newKind
        selected, open = start or 0, true
        dyn.title = title or ""
        dyn.labels = labels or {}
        dyn.header = header or {}
        dyn.top, dyn.left, dyn.first = top or ROW_TOP, ITEM_LEFT, 0
        dyn.titleTop, dyn.titleScale = 8, 1.0
        dyn.headerTop, dyn.headerStep = 34, 14
        panel:SetActive(true)
        apply()
    end

    -- The language row is part of the main page itself, not only of the
    -- settings: a player who cannot read the current language has to find the
    -- switch on the first screen. The word is written in the language the page
    -- is in, so the row reads "ЯЗЫК: РУССКИЙ" or "LANGUAGE: ENGLISH".
    local function withLanguage(labels, at)
        local t = TEXT.cur()
        local word = string.format(t.language,
            SET.lang == "ru" and t.langName or "ENGLISH")
        local out = {}
        for i = 1, #labels + 1 do
            if i == at then out[i] = word
            elseif i < at then out[i] = labels[i]
            else out[i] = labels[i - 1] end
        end
        return out
    end

    function menu:OpenMain(start)
        show(0, "", withLanguage(TEXT.cur().main, 5), 64, nil, start)
    end

    function menu:OpenPause() show(1, TEXT.cur().pauseTitle, TEXT.cur().pause, 56) end
    function menu:OpenLevels() show(2, TEXT.cur().levelsTitle, TEXT.cur().levels, 56) end

    -- Shown once, before the title page: the platform's gestures cannot move
    -- or shoot, so the controller is not optional. The words sit on a framed
    -- card, the title above a rule, so the notice reads as one of the game's
    -- own pages rather than a line of text over the level.
    function menu:OpenWarning()
        local t = TEXT.cur()
        show(4, t.warnTitle, { t.ok }, 122, t.warning)
        dyn.titleTop, dyn.titleScale = 40, 1.4
        dyn.headerTop, dyn.headerStep = 72, 12
        apply()
        SND.play("dsswtchn")
    end

    -- The options page. It is the same runtime list as the WAD list, rebuilt
    -- from SET on every change so a value never lags the setting.
    function menu:OpenOptions()
        show(3, TEXT.cur().options, SET.labels(), ROW_TOP)
    end

    function menu:RefreshOptions()
        dyn.labels = SET.labels()
        apply()
    end

    -- A list written at runtime: a heading, the labels, and which one starts chosen.
    function menu:OpenList(title, labels, start)
        show(3, title, labels, ROW_TOP, nil, start)
    end

    function menu:Close()
        open = false
        panel:SetActive(false)
        clearDyn()
    end

    function menu:IsOpen() return open end
    function menu:IsLevels() return open and kind == 2 end
    function menu:IsWarning() return open and kind == 4 end
    function menu:Selected() return selected end
    function menu:Count() return count() end
    function menu:Label(i) return dyn.labels[i + 1] end

    -- Which alphabet is drawn, and how many pictures each set carries. The
    -- test harness prints it as proof that both fonts reached the bundle.
    function menu:FontInfo()
        return (activeSet() == wadGlyph and "wad" or "typeface") ..
               " " .. tostring(wadCount) .. "/" .. tostring(interCount)
    end

    -- Wraps at both ends, as the original does.
    function menu:Move(delta)
        local n = count()
        if n <= 0 then return end
        selected = ((selected + delta) % n + n) % n
        apply()
    end

    function menu:Destroy()
        clearDyn()
        if fontGo ~= nil then VR.discard(fontGo) end
        VR.discard(go)
    end

    -- Hidden until the script asks for a page.
    panel:SetActive(false)
    VR.listMenu = true
    return menu
end

----------------------------------------------------------------------
-- custom WADs (VR): files the user puts in the app's folder
----------------------------------------------------------------------

-- The runtime loader's modules, made from the Lua sources the package carries as
-- injections. They are run in this script's own environment, so they reach CS and
-- EMRAPI as it does.
function VR.rt()
    if VR.mods ~= nil then return VR.mods end
    local function mod(src, name)
        if src == nil then error("the runtime loader module " .. name .. " is not in the package") end
        local chunk, err = load(src.text, name, "t", _ENV)
        if chunk == nil then error(err) end
        return chunk()
    end
    VR.mods = {
        WAD = mod(rt_wad, "rtwad"), GFX = mod(rt_gfx, "rtgfx"),
        LVL = mod(rt_level, "rtlevel"), BLD = mod(rt_build, "rtbuild"),
    }
    return VR.mods
end

-- The .wad files in the app's folder, by name.
function VR.listWads()
    local dir = CS.UnityEngine.Application.persistentDataPath
    local found, seen = {}, {}
    for _, pattern in ipairs({ "*.wad", "*.WAD", "*.pk3", "*.PK3", "*.ipk3", "*.IPK3" }) do
        local ok, files = pcall(function() return CS.System.IO.Directory.GetFiles(dir, pattern) end)
        if ok and files ~= nil then
            for i = 0, files.Length - 1 do
                local path = files[i]
                if not seen[path] then
                    seen[path] = true
                    local file = path:match("([^/\\]+)$") or path
                    local lower = file:lower()
                    local pk3 = lower:match("%.pk3$") ~= nil or lower:match("%.ipk3$") ~= nil
                    local label = file:gsub("%.[Ww][Aa][Dd]$", ""):gsub("%.[Ii]?[Pp][Kk]3$", "")
                    found[#found + 1] = {
                        path = path, pk3 = pk3, file = file,
                        label = label:upper():sub(1, 26),
                    }
                end
            end
        end
    end
    table.sort(found, function(a, b) return a.label < b.label end)
    return found
end

----------------------------------------------------------------------
-- mods: other WADs and PK3s stacked under the map
----------------------------------------------------------------------

-- Which files the player switched on, in the order the folder lists them.
-- A later file wins where two of them carry the same lump, as in Doom.
function VR.enabledMods()
    local on = {}
    for _, name in ipairs(SET.mods or {}) do on[name] = true end
    local out = {}
    for _, e in ipairs(VR.listWads()) do
        if on[e.file] then out[#out + 1] = e end
    end
    return out
end

-- The MODS page: every file in the folder with a marker, the back row last.
function VR.modLabels()
    local on = {}
    for _, name in ipairs(SET.mods or {}) do on[name] = true end
    local list = VR.listWads()
    local t = TEXT.cur()
    local labels = {}
    for i, e in ipairs(list) do
        labels[i] = (on[e.file] and t.modOn or t.modOff) .. e.label
    end
    labels[#labels + 1] = t.back
    return labels, list
end

function VR.openMods(from)
    if from ~= nil then levelFrom = from end
    local labels, list = VR.modLabels()
    VR.modList = list
    paused = true
    menuMode = "mods"
    if #list == 0 then
        local t = TEXT.cur()
        menuRef:OpenList(t.modsTitle, { t.noModsHint, t.back }, 1)
        return
    end
    menuRef:OpenList(TEXT.cur().modsTitle, labels, 0)
end

-- A on the MODS page: switch one file on or off and keep it in the settings.
-- The last row is BACK.
function VR.toggleMod(i)
    local labels, list = VR.modLabels()
    VR.modList = list
    if i >= #labels - 1 then
        openMenu(levelFrom == "pause")
        return
    end
    local e = list[i + 1]
    if e == nil then return end
    local at
    for k, name in ipairs(SET.mods or {}) do
        if name == e.file then at = k end
    end
    if at ~= nil then table.remove(SET.mods, at) else SET.mods[#SET.mods + 1] = e.file end
    SET.save()
    SND.play("dsswtchn")
    local fresh = VR.modLabels()
    menuRef:OpenList(TEXT.cur().modsTitle, fresh, i)
end

-- The truecolor images a PK3 carries: sprites/, flats/, patches/ and textures/
-- PNGs. The name is the file's base name in capitals, which is what the WAD's
-- lumps are called. One table per archive, built once.
VR.pk3Gfx = {}
VR.pk3Images = {}

function VR.pk3Overrides(entry)
    local cached = VR.pk3Gfx[entry.path]
    if cached ~= nil then return cached or nil end
    local ok, names = pcall(function()
        return CS.DoomEtmr.Runtime.DoomPk3.Entries(entry.path)
    end)
    if not ok or names == nil then VR.pk3Gfx[entry.path] = false return nil end

    local over = { patches = {}, flats = {}, sprites = {}, textures = {}, sounds = {} }
    local found = 0
    for i = 0, names.Length - 1 do
        local name = tostring(names[i])
        local lower = name:lower()
        local folder = lower:match("^([^/]+)/")
        local image = lower:match("%.png$") ~= nil or lower:match("%.jpe?g$") ~= nil
        if image and (folder == "sprites" or folder == "flats" or folder == "patches"
                      or folder == "textures") then
            local base = (name:match("([^/\\]+)$") or name):gsub("%.[%w]+$", ""):upper()
            if base ~= "" then
                over[folder][base] = function() return VR.pk3Image(entry, name) end
                found = found + 1
            end
        elseif lower:match("^sounds/.+%.%w+$") then
            local base = lower:match("^sounds/(.+)%.%w+$")
            if base ~= nil then over.sounds[base] = name found = found + 1 end
        end
    end
    local result = found > 0 and over or nil
    VR.pk3Gfx[entry.path] = result or false
    return result
end

-- One image out of a zip, decoded once: the C# side hands back a header of
-- width, height, offsets and flags, then the RGBA pixels, bottom row first.
function VR.pk3Image(entry, member)
    local key = entry.path .. "|" .. member
    local cached = VR.pk3Images[key]
    if cached ~= nil then return cached or nil end
    local ok, data = pcall(function()
        return CS.DoomEtmr.Runtime.DoomMods.Image(entry.path, member)
    end)
    if not ok or data == nil or #data < 12 then
        if not ok then EMRAPI:LogWarning("[Doom] " .. member .. ": " .. tostring(data)) end
        VR.pk3Images[key] = false
        return nil
    end
    local w, h, left, top, flags = string.unpack("<i2i2i2i2i4", data)
    local tex = { w = w, h = h, left = left, top = top,
                  rgba = data:sub(13), holes = (flags & 1) == 1 }
    VR.pk3Images[key] = tex
    return tex
end

-- The images of every enabled PK3, later files winning.
function VR.modOverrides()
    local merged = nil
    for _, e in ipairs(VR.enabledMods()) do
        if e.pk3 then
            local over = VR.pk3Overrides(e)
            if over ~= nil then
                merged = merged or { patches = {}, flats = {}, sprites = {}, textures = {} }
                for _, kind in ipairs({ "patches", "flats", "sprites", "textures" }) do
                    for name, get in pairs(over[kind]) do merged[kind][name] = get end
                end
            end
        end
    end
    return merged
end

-- A mod's own effects, written beside the app once: the platform's audio module
-- plays files by path, and a WAD lump (DMX) or a PK3 entry (WAV/OGG) has to
-- become a file first. Sets SND.override: name -> absolute path.
function VR.prepareSounds()
    local mods = VR.enabledMods()
    if #mods == 0 then SND.override = nil return end
    local dir = CS.System.IO.Path.Combine(CS.UnityEngine.Application.persistentDataPath, "doom_mods")
    local rt = VR.rt()
    local out, n = {}, 0
    for _, e in ipairs(mods) do
        local size = 0
        pcall(function() size = CS.System.IO.FileInfo(e.path).Length end)
        local tag = e.file:gsub("[^%w_%-]", "_") .. "_" .. tostring(size)
        if e.pk3 then
            local over = VR.pk3Overrides(e)
            if over ~= nil then
                for name, member in pairs(over.sounds) do
                    local path = CS.System.IO.Path.Combine(dir, tag .. "_" .. name .. ".wav")
                    if not CS.System.IO.File.Exists(path) then
                        pcall(function()
                            CS.DoomEtmr.Runtime.DoomSound.ZipSound(e.path, member, path)
                        end)
                    end
                    if CS.System.IO.File.Exists(path) then out[name] = path end
                end
            end
        else
            local wad = e.wad or VR.readWad(e.path)
            e.wad = wad
            if wad ~= nil then
                for _, name in ipairs(SND.names) do
                    -- SND.names holds the lump names already ("dspistol"), not
                    -- the bare effect names, so no "DS" prefix here.
                    local lump = name:upper()
                    if rt.WAD.has(wad, lump) then
                        local path = CS.System.IO.Path.Combine(dir, tag .. "_" .. name .. ".wav")
                        if not CS.System.IO.File.Exists(path) then
                            pcall(function()
                                CS.DoomEtmr.Runtime.DoomSound.WadSound(e.path, lump, path)
                            end)
                        end
                        if CS.System.IO.File.Exists(path) then out[name] = path end
                    end
                end
            end
        end
    end
    for _ in pairs(out) do n = n + 1 end
    SND.override = out
    EMRAPI:Log("[Doom] mod sounds: " .. n)
end

-- A WAD file read whole into one Lua string and its directory parsed, or nil and
-- a short reason fit for the menu.
function VR.readWad(path)
    local ok, data = pcall(function() return CS.System.IO.File.ReadAllBytes(path) end)
    if not ok or type(data) ~= "string" then
        EMRAPI:LogWarning("[Doom] cannot read " .. tostring(path) .. ": " .. tostring(data))
        return nil, "CANNOT READ THE FILE"
    end
    local okRt, rt = pcall(VR.rt)
    if not okRt then
        EMRAPI:LogError("[Doom] " .. tostring(rt))
        return nil, "THE LOADER IS MISSING"
    end
    local okOpen, wad = pcall(rt.WAD.open, data)
    if not okOpen then
        EMRAPI:LogWarning("[Doom] " .. tostring(path) .. ": " .. tostring(wad))
        return nil, "NOT A WAD FILE"
    end
    return wad
end

-- The maps inside a PK3/IPK3: Doom-format maps live as maps/<NAME>.wad. A zip
-- cannot be unpacked in Lua, so C# reads the archive and write the inner WAD
-- out; from there it is parsed exactly like a loose WAD.
function VR.pk3Maps(entry)
    local ok, names = pcall(function()
        return CS.DoomEtmr.Runtime.DoomPk3.Entries(entry.path)
    end)
    if not ok or names == nil then return nil, nil, "CANNOT READ THE PK3" end
    local maps, members = {}, {}
    for i = 0, names.Length - 1 do
        local name = tostring(names[i])
        local member = name:match("^[Mm][Aa][Pp][Ss]/(.+)$")
        if member ~= nil and member:lower():match("%.wad$") then
            local base = member:match("([^/\\]+)$") or member
            local map = (base:sub(1, -5)):upper()
            if map ~= "" then
                maps[#maps + 1] = map
                members[map] = name
            end
        end
    end
    table.sort(maps)
    return maps, members
end

function VR.openPk3Map(entry, map, members)
    if members == nil then
        local _, m = VR.pk3Maps(entry)
        members = m
    end
    local member = members and members[map]
    if member == nil then return nil, nil, "THIS PK3 HAS NO MAP " .. tostring(map) end
    local dir = CS.System.IO.Path.Combine(CS.UnityEngine.Application.persistentDataPath, "doom_pk3")
    local safe = tostring(entry.label .. "_" .. map):gsub("[^%w_%-]", "_")
    local outPath = CS.System.IO.Path.Combine(dir, safe .. ".wad")
    local ok, path = pcall(function()
        return CS.DoomEtmr.Runtime.DoomPk3.Extract(entry.path, member, outPath)
    end)
    if not ok or path == nil then return nil, nil, TEXT.cur().unpackFailed end
    local wad, why = VR.readWad(path)
    if wad == nil then return nil, nil, why end
    return wad, path
end

-- A list that only tells the player something; any button goes back to the WADs.
function VR.showMessage(title, lines)
    menuMode = "message"
    paused = true
    menuRef:OpenList(title, lines, 0)
end

function VR.openWadList(from)
    if from ~= nil then levelFrom = from end
    local list = VR.listWads()
    VR.wadList = list
    paused = true
    if #list == 0 then
        VR.showMessage(TEXT.cur().wads, TEXT.cur().noWadFiles)
        return
    end
    local labels = {}
    for i, w in ipairs(list) do labels[i] = w.label end
    menuMode = "wads"
    menuRef:OpenList(TEXT.cur().wads, labels, 0)
end

function VR.pickWad(i)
    local entry = VR.wadList and VR.wadList[i + 1]
    if entry == nil then return end

    if entry.pk3 then
        local maps, members, why = VR.pk3Maps(entry)
        if maps == nil then
            VR.showMessage(TEXT.cur().cannotOpen, { why or TEXT.cur().cannotReadPk3 })
            return
        end
        if #maps == 0 then
            VR.showMessage(entry.label, TEXT.cur().noMapsPk3)
            return
        end
        VR.cur = { entry = entry, pk3 = true, maps = maps, members = members }
        menuMode = "maps"
        menuRef:OpenList(entry.label, maps, 0)
        return
    end

    local wad, why = VR.readWad(entry.path)
    if wad == nil then
        VR.showMessage(TEXT.cur().cannotOpen, { why })
        return
    end

    local maps = VR.rt().WAD.mapNames(wad)
    if #maps == 0 then
        VR.showMessage(entry.label, TEXT.cur().noMapsWad)
        return
    end

    VR.cur = { entry = entry, wad = wad, maps = maps }
    menuMode = "maps"
    menuRef:OpenList(entry.label, maps, 0)
end

-- A map is chosen: the list says so for a couple of frames before the work starts,
-- because building a level takes a moment and the screen would otherwise freeze on
-- the list.
function VR.pickMap(i)
    local cur = VR.cur
    if cur == nil or cur.maps[i + 1] == nil then return end
    local map = cur.maps[i + 1]
    VR.beginPick(function()
        VR.pending = { wad = cur.wad, map = map, entry = cur.entry,
                       pk3 = cur.pk3, members = cur.members, frames = 2 }
        menuMode = "loading"
        menuRef:OpenList(TEXT.cur().loading, { map }, 0)
    end)
end

-- The intermission: what the player killed, took and spent. Doom's own screen
-- has kills, items, secrets and time; the port does not track secrets, so the
-- list is the three it knows plus the way on.
function VR.levelStats()
    local kills, monsters = 0, 0
    for i = 1, #MON.list do
        local m = MON.list[i]
        if m ~= nil and m.health ~= nil then
            monsters = monsters + 1
            if m.dead then kills = kills + 1 end
        end
    end
    local taken, total = 0, 0
    for i = 1, #items do
        if items[i].def ~= nil then
            total = total + 1
            if items[i].taken then taken = taken + 1 end
        end
    end
    local pct = function(a, b)
        if b <= 0 then return 100 end
        return math.floor(a * 100.0 / b + 0.5)
    end
    local seconds = math.floor(leveltime / 35.0)
    return {
        string.format(TEXT.cur().killed, pct(kills, monsters)),
        string.format(TEXT.cur().itemsPct, pct(taken, total)),
        string.format(TEXT.cur().time, math.floor(seconds / 60), seconds % 60),
        TEXT.cur().nextMap,
    }
end

-- The exit line was crossed or used: freeze the run and show the intermission.
-- In a window build without the list menu there is nothing to show, so the
-- next map follows straight away.
function VR.finishLevel()
    if VR.finished then return end
    VR.finished = true
    paused = true
    SND.play("dsswtchx")
    if menuRef == nil or not VR.listMenu then
        VR.nextLevel()
        return
    end
    local labels = VR.levelStats()
    menuRef:OpenList(TEXT.cur().complete, labels, #labels - 1)
    menuMode = "complete"
end

-- The way on: the next map of the player's WAD, the next shipped level, or the
-- main menu when the run is over.
function VR.nextLevel()
    local def = levels[levelIndex]
    if def ~= nil and def.rt and VR.cur ~= nil and VR.curMap ~= nil then
        local maps = VR.cur.maps
        for i = 1, #maps do
            if maps[i] == VR.curMap then
                local nextMap = maps[i + 1]
                if nextMap ~= nil then
                    VR.beginPick(function()
                        VR.pending = { wad = VR.cur.wad, map = nextMap,
                                       entry = VR.cur.entry, pk3 = VR.cur.pk3,
                                       members = VR.cur.members, frames = 2 }
                        menuMode = "loading"
                        menuRef:OpenList(TEXT.cur().loading, { nextMap }, 0)
                    end)
                    return
                end
                break
            end
        end
        VR.beginPick(function() VR.setFade(0.0) openMenu(false) end)
        return
    end

    local nextIndex = levelIndex + 1
    if nextIndex <= #levels then
        VR.beginPick(function() startLevel(nextIndex) end)
    else
        VR.beginPick(function() VR.setFade(0.0) openMenu(false) end)
    end
end

-- Saving and loading. A slot file beside the app: where the player stands and
-- what they carry. The level is rebuilt from its own source (a WAD map through
-- the runtime loader, a shipped map from the bundle) and the state is put back
-- on top, so the save survives closing the app.
function SAVE.path(slot)
    return CS.System.IO.Path.Combine(CS.UnityEngine.Application.persistentDataPath,
                                     "doom_save" .. tostring(slot) .. ".txt")
end

function SAVE.exists(slot)
    local ok, yes = pcall(function() return CS.System.IO.File.Exists(SAVE.path(slot)) end)
    return ok and yes == true
end

-- The list the save and load pages show: one row per slot, empty slots marked,
-- and CANCEL last.
function SAVE.labels()
    local out = {}
    for i = 1, SAVE.slots do
        out[i] = string.format(TEXT.cur().slot, i) ..
                 (SAVE.exists(i) and "" or TEXT.cur().slotEmpty)
    end
    out[#out + 1] = TEXT.cur().cancel
    return out
end

function SAVE.write(slot)
    local def = levels[levelIndex]
    if def == nil or playerTf == nil then return false end
    local p = playerTf.localPosition
    local wstr, kstr = "", ""
    for w = 2, 8 do wstr = wstr .. (weapons[w] and "1" or "0") end
    for k = 1, 3 do kstr = kstr .. (keys[k] and "1" or "0") end
    for k = 1, 3 do kstr = kstr .. (skullKeys[k] and "1" or "0") end
    local text = string.format(
        "rt=%d\nindex=%d\nwad=%s\nmap=%s\n" ..
        "x=%.4f\ny=%.4f\nz=%.4f\nyaw=%.4f\n" ..
        "health=%d\narmor=%d\nbackpack=%d\nweapon=%d\n" ..
        "weapons=%s\nkeys=%s\nberserk=%d\n" ..
        "bullets=%d\nshells=%d\ncells=%d\nrockets=%d\n",
        def.rt and 1 or 0, levelIndex, def.wadPath or "-", def.map or "-",
        p.x, p.y, p.z, yaw,
        health, armor, backpack and 1 or 0, currentWeapon,
        wstr, kstr, berserk and 1 or 0,
        ammo.bullets or 0, ammo.shells or 0, ammo.cells or 0, ammo.rockets or 0)
    return (pcall(function() CS.System.IO.File.WriteAllText(SAVE.path(slot), text) end))
end

function SAVE.read(slot)
    local text
    local ok = pcall(function() text = CS.System.IO.File.ReadAllText(SAVE.path(slot)) end)
    if not ok or text == nil then return nil end
    local d = {}
    for key, value in text:gmatch("([%w_]+)=([^\r\n]*)") do d[key] = value end
    return d
end

-- Rebuilds the level the save was made on and puts the player back on it.
function SAVE.restore(d)
    if d == nil then return false end

    if d.rt == "1" then
        local entry = nil
        for _, e in ipairs(VR.listWads()) do
            if e.path == d.wad then entry = e break end
        end
        if entry == nil then return false end
        local wad = VR.readWad(entry.path)
        if wad == nil then return false end
        VR.cur = { entry = entry, wad = wad, maps = VR.rt().WAD.mapNames(wad) }
        VR.runPending({ wad = wad, map = d.map, entry = entry })
    else
        startLevel(tonumber(d.index) or 1)
    end
    if levels[levelIndex] == nil or not levels[levelIndex].loaded then return false end

    local x, y, z = tonumber(d.x), tonumber(d.y), tonumber(d.z)
    if playerTf ~= nil and x ~= nil and y ~= nil and z ~= nil then
        if controller ~= nil then pcall(function() controller.enabled = false end) end
        playerTf.localPosition = Vector3(x, y, z)
        yaw = tonumber(d.yaw) or yaw
        playerTf.localRotation = Quaternion.Euler(0.0, yaw, 0.0)
        momX, momZ, momY = 0.0, 0.0, 0.0
        pcall(function() Physics.SyncTransforms() end)
        if controller ~= nil then pcall(function() controller.enabled = true end) end
        spawnPoint = Vector3(x, y, z)
        spawnYaw = yaw
    end

    health = math.max(1, math.min(200, tonumber(d.health) or health))
    armor = math.max(0, math.min(200, tonumber(d.armor) or armor))
    backpack = d.backpack == "1"
    currentWeapon = math.max(1, math.min(8, tonumber(d.weapon) or currentWeapon))
    local wstr = d.weapons or ""
    for w = 2, 8 do weapons[w] = wstr:sub(w - 1, w - 1) == "1" end
    weapons[1] = true
    weapons[2] = true
    berserk = d.berserk == "1"
    local kstr = d.keys or ""
    for k = 1, 3 do
        keys[k] = kstr:sub(k, k) == "1"
        skullKeys[k] = kstr:sub(k + 3, k + 3) == "1"
    end
    ammo = {
        bullets = tonumber(d.bullets) or 0, shells = tonumber(d.shells) or 0,
        cells = tonumber(d.cells) or 0, rockets = tonumber(d.rockets) or 0,
    }
    switchTo, switchDrop = 0, 0.0
    pushHud()
    return true
end

-- The harness and the debug overlay read the slots through VR, like the rest of
-- the runtime state.
VR.save = SAVE

-- Graphics for a map whose own WAD has none (a PWAD of maps alone): the first
-- other WAD in the folder that carries a palette and patch names.
function VR.findBaseWad(excludePath)
    local rt = VR.rt()
    for _, entry in ipairs(VR.listWads()) do
        if entry.path ~= excludePath and not entry.pk3 then
            local wad = VR.readWad(entry.path)
            if wad ~= nil and rt.WAD.has(wad, "PLAYPAL") and rt.WAD.has(wad, "PNAMES") then
                return wad, entry.label, entry.path
            end
        end
    end
    return nil
end

-- The Doom 2 map slots get tracks with names of their own; ExMy is simply
-- D_ExMy. Only the names are listed: whether the WAD has the lump is checked
-- before anything is played.
VR.doom2Music = {
    MAP01 = "D_RUNNIN", MAP02 = "D_STALKS", MAP03 = "D_COUNTD", MAP04 = "D_BETWEE",
    MAP05 = "D_DOOM",   MAP06 = "D_THE_DA", MAP07 = "D_SHAWN",  MAP08 = "D_DDTBLU",
    MAP09 = "D_IN_CIT", MAP10 = "D_DEAD",   MAP11 = "D_STLKS2", MAP12 = "D_THEDA2",
    MAP13 = "D_DOOM2",  MAP14 = "D_DDTBL2", MAP15 = "D_RUNNI2", MAP16 = "D_DEAD2",
    MAP17 = "D_STLKS3", MAP18 = "D_ROMERO", MAP19 = "D_SHAWN2", MAP20 = "D_MESSAG",
    MAP21 = "D_COUNT2", MAP22 = "D_DDTBL3", MAP23 = "D_AMPIE",  MAP24 = "D_THEDA3",
    MAP25 = "D_ADRIAN", MAP26 = "D_MESSG2", MAP27 = "D_ROMER2", MAP28 = "D_TENSE",
    MAP29 = "D_SHAWN3", MAP30 = "D_OPENIN", MAP31 = "D_EVIL",   MAP32 = "D_ULTIMA",
}

-- The tracks shipped as prefabs. A custom map that carries no music of its own
-- takes one by its slot, so a folder of MAP01..MAP03 does not play the same
-- tune on every map (it used to be D_E1M3 everywhere).
VR.bundledTracks = { "D_E1M1", "D_E1M2", "D_E1M3", "D_E1M4", "D_E1M5",
                     "D_E1M6", "D_E1M7", "D_E1M8", "D_E1M9" }

function VR.bundledMusic(map)
    local name = tostring(map or ""):upper()
    local slot = tonumber(name:match("^MAP0*(%d+)$"))
    if slot == nil then
        local ex, my = name:match("^E(%d+)M(%d+)$")
        if ex ~= nil and tonumber(ex) == 1 then slot = tonumber(my) end
    end
    if slot == nil then return VR.bundledTracks[1] end
    if slot < 1 then slot = 1 end
    -- Past the last baked track there is no honest fallback: the old clamp
    -- played D_E1M3 on every later map, which reads as "the music restarted".
    -- Silence until the WAD's own track renders beats another map's tune.
    if slot > #VR.bundledTracks then return nil end
    return VR.bundledTracks[slot]
end

-- WADs opened while looking for a music lump, by path: a custom map may keep
-- its track in any WAD beside it, not only in the two the map itself uses.
VR.musicWads = {}

function VR.musicWad(path)
    local wad = VR.musicWads[path]
    if wad == nil then
        local ok, opened = pcall(VR.readWad, path)
        wad = ok and opened or false
        VR.musicWads[path] = wad
    end
    return wad or nil
end

-- The track a map asks for, from the map's own WAD or the WAD its graphics
-- came from, as a file C# can open. `gen` is the other WAD of the pair.
function VR.findMusic(def, map)
    local rt = VR.rt()
    local name = tostring(map):upper()
    local lump = VR.doom2Music[name] or ("D_" .. name)

    local function try(wad, path, gen)
        if wad ~= nil and path ~= nil and rt.WAD.has(wad, lump) then
            return { path = path, lump = lump, gen = gen }
        end
        return nil
    end

    local found = try(def.wad, def.wadPath, def.gfxPath)
    if found ~= nil then return found end
    if def.gfxWad ~= nil and def.gfxWad ~= def.wad then
        found = try(def.gfxWad, def.gfxPath, def.wadPath)
        if found ~= nil then return found end
    end

    -- A custom map often ships without music and expects the IWAD's slot track
    -- (MAP01 -> D_RUNNIN). That track may sit in a different WAD than the one
    -- the graphics came from, so look at every WAD in the folder.
    for _, entry in ipairs(VR.listWads()) do
        if entry.path ~= def.wadPath and entry.path ~= def.gfxPath and not entry.pk3 then
            -- C# reads the directory only; a whole WAD would be tens of MB.
            local ok, has = pcall(function()
                return CS.DoomEtmr.Runtime.DoomWadIndex.HasLump(entry.path, lump)
            end)
            if not ok then
                local wad = VR.musicWad(entry.path)   -- older player: full read
                has = wad ~= nil and rt.WAD.has(wad, lump)
            end
            if has then return { path = entry.path, lump = lump, gen = def.gfxPath } end
        end
    end
    return nil
end

function VR.runPending(p)
    local rt = VR.rt()

    -- A map inside a PK3: pull its inner WAD out first and use that from here
    -- on, so the parser and the graphics lookup stay the same as for a WAD.
    local wadPath = p.entry.path
    if p.pk3 then
        local wad, path, why = VR.openPk3Map(p.entry, p.map, p.members)
        if wad == nil then
            VR.showMessage(TEXT.cur().cannotOpen, { why or TEXT.cur().noMapWad })
            return
        end
        p.wad, wadPath = wad, path
    end

    local gfxWad, gfxLabel, gfxPath = p.wad, p.entry.label, wadPath
    if not rt.WAD.has(gfxWad, "PLAYPAL") or not rt.WAD.has(gfxWad, "PNAMES") then
        gfxWad, gfxLabel, gfxPath = VR.findBaseWad(p.entry.path)
        if gfxWad == nil then
            VR.showMessage(TEXT.cur().needsIwad, TEXT.cur().noGraphics)
            return
        end
    end

    -- The mods the player switched on go above the base graphics and above the
    -- map's own WAD, so their textures, flats and sprites replace both. A PK3
    -- mod contributes truecolor images (VR.modOverrides) instead of WAD lumps.
    local mods = VR.enabledMods()
    local layers = { gfxWad }
    if p.wad ~= gfxWad then layers[#layers + 1] = p.wad end
    for _, m in ipairs(mods) do
        local w = m.wad
        if w == nil and not m.pk3 and m.path ~= gfxPath and m.path ~= wadPath then
            w = VR.readWad(m.path)
            m.wad = w
        end
        if w ~= nil and w ~= gfxWad and w ~= p.wad then layers[#layers + 1] = w end
    end
    local gfxStack = rt.WAD.stack(layers)
    local over = VR.modOverrides()
    VR.prepareSounds()

    EMRAPI:Log("[Doom] custom map " .. p.map .. " of " .. p.entry.label ..
               ", graphics from " .. tostring(gfxLabel) ..
               ", mods " .. #mods .. " (" .. #layers .. " layers)")
    VR.curMap = p.map

    if VR.rtIndex == nil then VR.rtIndex = #levels + 1 end
    local def = { rt = true, world = "DoomWorldRt", wad = p.wad, wadPath = wadPath,
                  gfxWad = gfxStack, gfxPath = gfxPath, over = over, map = p.map }
    def.musicMidi = VR.findMusic(def, p.map)
    def.music = def.musicMidi == nil and VR.bundledMusic(p.map) or nil
    levels[VR.rtIndex] = def
    VR.lastError = nil

    local ok, err = pcall(startLevel, VR.rtIndex)
    if not ok or not def.loaded then
        EMRAPI:LogError("[Doom] custom map did not load: " .. tostring(err or VR.lastError))
        local why = tostring(VR.lastError or err or "UNKNOWN"):upper():gsub("[^%w ]", " "):sub(1, 30)
        VR.showMessage(TEXT.cur().loadFailed, { p.map, why })
    end
end

-- The two materials a level made at runtime is painted with, copied from the
-- templates in the bundle.
function VR.rtCtx()
    if VR.templates == nil then
        local go = EMRAPI.Bundle:Instantiate("DoomRtTemplates")
        if go == nil then error("DoomRtTemplates is not in the bundle") end
        local tf = go.transform
        VR.templates = {
            go = go,
            solid = tf:Find("Solid"):GetComponent("MeshRenderer").sharedMaterial,
            cutout = tf:Find("Cutout"):GetComponent("MeshRenderer").sharedMaterial,
        }
        go:SetActive(false)
    end
    return {
        solidTemplate = VR.templates.solid, cutoutTemplate = VR.templates.cutout,
        log = function(text) EMRAPI:Log("[Doom] " .. text) end,
    }
end

-- Gives back what the last runtime level made (its textures, materials, meshes).
function VR.rtRelease()
    if VR.buildCtx ~= nil then
        local n = VR.rt().BLD.release(VR.buildCtx)
        EMRAPI:Log("[Doom] released " .. n .. " runtime level objects")
        VR.buildCtx = nil
    end
    VR.levelTable = nil
end

-- A level out of a WAD, as a world object and a LEVEL table.
function VR.buildRuntimeWorld(def)
    local rt = VR.rt()
    local t0 = EMRAPI.System:GetTime()
    local gfx = rt.GFX.new(rt.WAD, def.gfxWad, def.over, VR.maxTex)
    local map = rt.WAD.loadMap(def.wad, def.map)
    local actions = rt.LVL.buildActions(map)
    local geo = rt.LVL.buildGeometry(map, gfx, rt.GFX, actions, rt.WAD)
    local lvl = rt.LVL.buildLevel(map, gfx, rt.GFX, actions, geo, rt.WAD)
    local t1 = EMRAPI.System:GetTime()

    local ctx = VR.rtCtx()
    VR.buildCtx = ctx
    local root, stats = rt.BLD.build(ctx, rt.GFX, gfx, map, geo, lvl, "DoomWorldRt")
    local t2 = EMRAPI.System:GetTime()

    EMRAPI:Log(string.format(
        "[Doom] %s built: %d objects, %d meshes, %d triangles, %d items; data %.2f s, objects %.2f s",
        def.map, stats.owners, stats.groups, stats.triangles, stats.items, t1 - t0, t2 - t1))
    VR.levelTable = lvl
    return root, lvl
end

-- A copy of an object: Object.Instantiate, or the platform's own Spawn if the
-- first is refused.
function VR.clone(go)
    local ok, copy = pcall(CS.UnityEngine.Object.Instantiate, go)
    if ok and copy ~= nil then return copy end
    return EMRAPI.Scene:Spawn(go)
end

-- Takes an object down. On the device CS.UnityEngine.Object.Destroy removes it
-- and EMRAPI.Scene:Destroy does not (it reports success and leaves the object
-- standing: measured with a bare and a level-parented clone of each). The object
-- is hidden first, so that even a failed removal leaves nothing on screen.
function VR.discard(go)
    if go == nil then return end
    pcall(function() go:SetActive(false) end)
    pcall(function() CS.UnityEngine.Object.Destroy(go) end)
end

-- The puffs and shells, for VR. The window build draws them with a C#
-- component (DoomEffects) that does not run on the device; here each animation
-- is a prefab whose children are its frames (VrFxBuilder), and this table
-- clones one, parents it to the level and walks the frames, with the same
-- method names the script already calls. Frame holds are in tics (35 a second).
--
-- A finished sprite is hidden and kept for the next shot instead of being
-- destroyed: EMRAPI.Scene:Destroy leaves a clone from Bundle:Instantiate on the
-- screen (see VR.discard), and a shotgun throws seven at a time, so reusing them
-- is also the cheaper way.

function VR.makeFx()
    local fx = {}
    local FX_TIC = 1.0 / 35.0
    local worldRoot
    local plays = {}       -- sprites on screen
    local idle = {}        -- prefab name -> sprites hidden and ready for reuse
    local shells = {}
    local nextId = 1

    -- Kinds match MISSILE_KIND: 0 rocket, 1 plasma, 2 BFG, 3 imp fireball.
    -- The BFG's blast is the plasma burst at twice the size.
    local SHELL = {
        [0] = { ball = "DoomFxRocket", boom = "DoomFxRocketBoom", boomHold = 8, boomScale = 1.0 },
        [1] = { ball = "DoomFxPlasma", boom = "DoomFxPlasmaBurst", boomHold = 4, boomScale = 1.0 },
        [2] = { ball = "DoomFxBfg", boom = "DoomFxPlasmaBurst", boomHold = 4, boomScale = 2.0 },
        [3] = { ball = "DoomFxImp", boom = "DoomFxImpBoom", boomHold = 4, boomScale = 1.0 },
    }

    local function spawn(prefabName, at, holdTics, oneShot, scale, kind)
        if worldRoot == nil then return nil end

        local play
        local spare = idle[prefabName]
        if spare ~= nil and #spare > 0 then
            play = table.remove(spare)
        else
            local go = EMRAPI.Bundle:Instantiate(prefabName)
            if go == nil then return nil end

            -- Parented to the level, so it goes when the level goes and rides
            -- with the world root as that is moved round the head.
            local tf = go.transform
            tf:SetParent(worldRoot, false)

            local frames = {}
            for i = 0, tf.childCount - 1 do frames[#frames + 1] = tf:GetChild(i).gameObject end
            play = { name = prefabName, go = go, tf = tf, frames = frames }
        end

        for i = 1, #play.frames do play.frames[i]:SetActive(i == 1) end
        play.frame = 1
        play.elapsed = 0.0
        play.hold = holdTics * FX_TIC
        play.oneShot = oneShot
        play.kind = kind
        play.tf.localScale = Vector3(scale, scale, scale)
        play.tf.position = at
        play.go:SetActive(true)

        plays[#plays + 1] = play
        return play
    end

    -- Takes a sprite off the screen and keeps it for the next one.
    local function release(play)
        for i = 1, #plays do
            if plays[i] == play then table.remove(plays, i) break end
        end
        play.go:SetActive(false)
        local spare = idle[play.name]
        if spare == nil then
            spare = {}
            idle[play.name] = spare
        end
        spare[#spare + 1] = play
    end

    -- Anything on screen or kept belonged to the level that has just gone and
    -- goes with it, so the lists are simply dropped.
    local function forget()
        for i = 1, #plays do plays[i].go:SetActive(false) end
        plays, idle, shells = {}, {}, {}
    end

    function fx:SetRoot(root)
        forget()
        worldRoot = root
    end

    function fx:Clear()
        forget()
        worldRoot = nil
    end

    function fx:SpawnPuff(at)
        spawn("DoomFxPuff", at, 4, true, 1.0, -1)
    end

    -- A shell on its way, and the handle the script moves it by. Zero means
    -- there was nothing to draw it with.
    function fx:Launch(kind, at)
        local def = SHELL[kind]
        if def == nil then return 0 end
        local play = spawn(def.ball, at, 4, false, 1.0, kind)
        if play == nil then return 0 end
        local id = nextId
        nextId = nextId + 1
        shells[id] = play
        return id
    end

    function fx:MoveShell(id, to)
        local play = shells[id]
        if play ~= nil then play.tf.position = to end
    end

    -- The shell met a wall: it goes, its blast takes over there.
    function fx:BurstShell(id, at)
        local play = shells[id]
        if play == nil then return end
        shells[id] = nil
        release(play)
        local def = SHELL[play.kind]
        spawn(def.boom, at, def.boomHold, true, def.boomScale, play.kind)
    end

    -- The shell ran out of range without meeting anything.
    function fx:KillShell(id)
        local play = shells[id]
        if play == nil then return end
        shells[id] = nil
        release(play)
    end

    function fx:Tick(dt)
        for i = #plays, 1, -1 do
            local play = plays[i]
            if #play.frames >= 2 then
                play.elapsed = play.elapsed + dt
                while play.elapsed >= play.hold do
                    play.elapsed = play.elapsed - play.hold
                    local nextFrame = play.frame + 1
                    if nextFrame > #play.frames then
                        if play.oneShot then
                            -- The last frame has had its hold: the sprite goes.
                            release(play)
                            break
                        end
                        nextFrame = 1
                    end
                    play.frames[play.frame]:SetActive(false)
                    play.frames[nextFrame]:SetActive(true)
                    play.frame = nextFrame
                end
            end
        end
    end

    return fx
end


-- Builds a level's world and points the script at it. Switching maps goes
-- through here again: the old world is thrown away first, because the player,
-- the camera and every mover object belong to that world.
local function loadWorld(index)
    local def = levels[index]
    if def == nil then return false end

    if world ~= nil then
        if vr then VR.discard(world) else EMRAPI.Scene:Destroy(world) end
        world = nil
    end
    movers, tasks, lineState, swAnims, items = {}, {}, {}, {}, {}

    -- What the last runtime level made goes back before the next is built.
    VR.rtRelease()

    -- The 2D screen belongs to the world it showed: it goes with it.
    if VR.screenGo ~= nil then
        VR.discard(VR.screenGo)
        VR.screenGo = nil
        VR.screen = false
    end
    if VR.screenRt ~= nil then
        pcall(function() VR.screenRt:Release() end)
        VR.screenRt = nil
    end

    if def.rt then
        local ok, root = pcall(VR.buildRuntimeWorld, def)
        if not ok or root == nil then
            VR.lastError = tostring(root)
            EMRAPI:LogError("[Doom] custom level failed: " .. VR.lastError)
            return false
        end
        world = root
    else
        world = EMRAPI.Bundle:Instantiate(def.world)
    end
    if world == nil then
        EMRAPI:LogError("[Doom] prefab missing from bundle: " .. def.world)
        return false
    end

    -- Parked far below the platform's own scene so its camera, whose far clip
    -- is much shorter than this, never picks the level up. In VR that camera is
    -- the one that draws it, so the world stays and VR.place puts it right. The
    -- 2D fallback also keeps the world round the head; the screen does not.
    local root = world.transform

    -- Shells left over from the last map went with the world that held them;
    -- the effect component is pointed at the new one so its billboards are
    -- parented there and die with it.
    missiles = {}
    if fxRef ~= nil then fxRef:SetRoot(root) end

    playerTf = root:Find("Player")
    if playerTf == nil then
        EMRAPI:LogError("[Doom] Player not found in " .. def.world)
        return false
    end

    controller = playerTf:GetComponent("CharacterController")
    if controller == nil then
        EMRAPI:LogError("[Doom] CharacterController missing on Player")
        return false
    end
    ccHalfHeight = controller.height * 0.5

    camTf = playerTf:Find("Camera")
    eyeBase = 0.0
    if camTf ~= nil then eyeBase = camTf.localPosition.y end

    -- The world's own camera draws into a render texture. In VR the platform's
    -- camera draws instead, so this one goes quiet and shots are aimed from the
    -- head. In 2D it is exactly this camera that paints the screen.
    aimTf = camTf
    if vr and VR.flat then
        VR.attachScreen(camTf)
        if not VR.screen and camTf ~= nil then camTf.gameObject:SetActive(false) end
    elseif vr then
        if camTf ~= nil then camTf.gameObject:SetActive(false) end
        local cam = CS.UnityEngine.Camera.main
        aimTf = (cam ~= nil) and cam.transform or nil
    end

    -- Only the level camera may see the level while a screen shows it, so the
    -- world goes where the window build parked it: below the platform's scene.
    if not vr or VR.screen then
        EMRAPI.Scene:SetPosition(world, 0, -10000, 0)
        -- The body has a CharacterController, and that keeps its own copy of
        -- where it stands: move the root behind its back and the first Move
        -- drags the transform back to the old spot (a local y of +10000 under
        -- a root at -10000), leaving the level camera up by the head and the
        -- screen black. Telling the physics scene about the move stops that.
        Physics.SyncTransforms()
    end

    -- The scripting data arrives as a TextAsset injection so it travels inside
    -- the bundle; require() would depend on the platform's script search path.
    if not loadLevelData(def.rt and VR.levelTable or def.data.text) then return false end

    yaw = playerTf.eulerAngles.y
    levelYaw0 = yaw
    if vr and not VR.screen then
        VR.calibrate()
        -- With a screen the head must not turn the body: the picture stays put
        -- and the stick is what turns, as it did in the window build.
        if not VR.flat then VR.face() end
        VR.place()
    end
    momX, momZ, momY = 0.0, 0.0, 0.0
    leveltime = 0
    accum = 0.0

    local lp = playerTf.localPosition
    prevX, prevY = lp.x / SCALE, lp.z / SCALE
    spawnPoint = Vector3(lp.x, lp.y, lp.z)
    spawnYaw = yaw

    EMRAPI:Log("[Doom] level " .. index .. " (" .. def.world .. ") loaded, player local " ..
               tostring(lp))
    -- Each map names its own track (D_E1M1, D_E1M2 for the test map, D_E1M3
    -- for a map from the player's WAD). `started` is false while the opening
    -- level is loaded behind the main menu, so that one stays silent; the track
    -- begins when a map is actually chosen.
    SND.wantTrack = def.music
    -- A track that failed to render on an earlier map (too slow that once)
    -- must not stay blacklisted for the session: try this map's own track.
    SND.midiFailed = {}
    SND.wantMidi = def.musicMidi
    SND.wantMusic = started and (def.music ~= nil or def.musicMidi ~= nil)
    def.loaded = true
    return true
end

-- Starts a map from scratch: a fresh world, full health, the pistol, every item
-- back on the floor.
startLevel = function(index)
    if index < 1 or index > #levels then index = 1 end
    if not loadWorld(index) then return end

    levelIndex = index
    VR.finished = nil
    VR.closing = nil
    restartRun()
    -- Doom raises the pistol from below the screen when a map starts; the
    -- switch channel already does exactly that, so start it fully lowered.
    switchDrop = WEAPON_SWITCH_DEPTH
    pushWeaponMotion()
    closeMenu()
    menuMode = "main"
    VR.beginIntro()
end

local function startGame()
    local platform = EMRAPI.System:GetPlatform()
    editorInput = (platform == "editor")
    applyButtonMap(platform)

    -- The pads the device reports, by name: a report from a headset rarely says
    -- which controller was in the hand.
    pcall(function()
        local names = CS.UnityEngine.Input.GetJoystickNames()
        local list = {}
        for i = 0, names.Length - 1 do list[#list + 1] = tostring(names[i]) end
        VR.trace("pads: " .. table.concat(list, ", "))
    end)

    -- display "scene" is the VR build: no window, no render target.
    local okMode, mode = pcall(function() return EMRAPI.App.displayMode end)
    vr = okMode and mode == "scene"
    VR.trace("display=" .. tostring(mode) .. " vr=" .. tostring(vr))
    if vr and EMRAPI.Camera ~= nil then
        local okBg, bgErr = pcall(function() EMRAPI.Camera:SetBackground("hide") end)
        if not okBg then VR.trace("FAIL background: " .. tostring(bgErr)) end
    end

    -- Which way to play. The launcher chose it and left the choice in the shared
    -- globals (`_G.DOOM_LAUNCH`) and in a file beside the app; without a
    -- launcher the game opens in VR, as it always did. "flat" is the 2D picture
    -- on a screen in front of the eyes, "vr" the level drawn around the head.
    VR.mode = "vr"
    local okLaunch, launch = pcall(function() return DOOM_LAUNCH end)
    if okLaunch and type(launch) == "table" and type(launch.mode) == "string" then
        VR.mode = launch.mode
        VR.confirm = launch.confirm
    else
        -- A build where the shared globals route did not survive: read the file.
        pcall(function()
            local dir = CS.UnityEngine.Application.persistentDataPath
            local path = CS.System.IO.Path.Combine(dir, "doom_launch.txt")
            if not CS.System.IO.File.Exists(path) then return end
            local text = CS.System.IO.File.ReadAllText(path)
            local found = false
            for key, value in text:gmatch("([%w_]+)=([^\r\n]+)") do
                found = true
                if key == "mode" then VR.mode = value
                elseif key == "confirm" then VR.confirm = tonumber(value) end
            end
            -- A file written by an older build holds nothing but the mode word.
            if not found then VR.mode = text:gsub("%s+", "") end
        end)
    end

    -- The lobby watched which button this pad really has and passes the number
    -- on. Cheap pads do not all call "A" button 0: without this the player can
    -- open the menu and scroll it, but never confirm a row — which reads as
    -- "the stick works, walking never starts".
    if type(VR.confirm) == "number" then BTN_A = VR.confirm end
    VR.trace("confirm button=" .. tostring(BTN_A))
    VR.flat = vr and VR.mode ~= "vr"
    if VR.flat then
        -- The panel hangs in the hub, two metres from the player, so it spans
        -- about the same angle as the old six-metre screen did. The bar and the
        -- menu are held at the panel's own distance and scaled by its width, so
        -- they still cover the picture instead of the room.
        VR.k.hudDistance = 2.0
        VR.k.screenDistance = 2.0
        VR.k.menuDistance = 1.0
        VR.k.screenWidth = 1.9
    end
    EMRAPI:Log("[Doom] mode: " .. (VR.flat and "2D screen" or "VR"))
    VR.trace("mode=" .. tostring(VR.mode) .. " flat=" .. tostring(VR.flat))

    -- Only the VR package ships the sound files. The probe is not the last
    -- word: on the device the module can be late or the property can throw
    -- once, and a false here silences the whole run (effects and the WAD's own
    -- music) while the baked tracks keep playing. Every call is guarded
    -- anyway, so when the game runs in VR, try the module regardless. The
    -- editor test host has its own Audio that reads the packed WAVs, so the
    -- flat editor run gets effects as well.
    local okAudio, audio = pcall(function() return EMRAPI.Audio end)
    SND.audio = (vr or platform == "editor") and okAudio and audio ~= nil
    if vr and not SND.audio then
        SND.audio = true
        EMRAPI:LogWarning("[Doom] audio probe failed (" .. tostring(audio) ..
                          "); playing through it anyway")
    end

    -- The player's settings live beside the app; read them before anything
    -- asks whether music or effects are on.
    SET.load()
    SET.apply()
    VR.trace("settings lang=" .. tostring(SET.lang) .. " gfx=" .. tostring(SET.gfx))

    -- The status bar and menus travel in the window prefab and are handed to
    -- the script by injection; without them the game still runs, it just
    -- cannot show either.
    if hud ~= nil then hudRef = hud end
    if menu ~= nil then menuRef = menu end
    if effects ~= nil then fxRef = effects end

    -- In VR the bar is built from quads and hung in front of the head.
    if vr then
        local okHud, hudGo = VR.try("hud instantiate",
            function() return EMRAPI.Bundle:Instantiate("DoomVrHud") end)
        if okHud and hudGo ~= nil then
            -- In 2D the bar is not hung from the head: it goes onto the panel
            -- (VR.attachScreen) and stays there while the head turns. Hidden
            -- until then, so it never flashes in front of the eyes.
            if VR.flat then
                hudGo:SetActive(false)
            else
                VR.attachHead(hudGo, 0.0, 0.0, VR.k.hudDistance, "hud")
                VR.try("hud fit", function() return VR.fitPanel(hudGo) end)
            end
            VR.hudGo = hudGo
            local okMake, hud = VR.try("hud build", function() return VR.makeHud(hudGo) end)
            if okMake and hud ~= nil then
                VR.hud = hud
                hudRef = VR.hud
            end
        else
            EMRAPI:LogWarning("[Doom] VR status bar not in the bundle: " .. tostring(hudGo))
        end
        local okFx, fx = VR.try("effects build", function() return VR.makeFx() end)
        if okFx and fx ~= nil then
            VR.fx = fx
            fxRef = VR.fx
        end

        local okMenu, menuGo = VR.try("menu instantiate",
            function() return EMRAPI.Bundle:Instantiate("DoomVrMenu") end)
        if okMenu and menuGo ~= nil then
            if VR.flat then
                menuGo:SetActive(false)
            else
                VR.attachHead(menuGo, 0.0, 0.0, VR.k.menuDistance, "menu")
                VR.try("menu fit", function() return VR.fitPanel(menuGo) end)
            end
            VR.menuGo = menuGo
            local okMake, menu = VR.try("menu build", function() return VR.makeMenu(menuGo) end)
            if okMake and menu ~= nil then
                VR.menu = menu
                menuRef = VR.menu
            end
        else
            EMRAPI:LogWarning("[Doom] VR menu not in the bundle: " .. tostring(menuGo))
        end
    end

    buildLevelList()
    VR.trace("levels=" .. tostring(#levels))
    if #levels == 0 then return end

    -- The opening level is the first one the app ships; New Game chooses from
    -- there.
    local loaded, okLoad = pcall(loadWorld, 1)
    if not loaded or not okLoad then
        VR.trace("FAIL load world 1: " .. tostring(okLoad))
        EMRAPI:LogError("[Doom] the opening level failed: " .. tostring(okLoad))
        return
    end
    levelIndex = 1
    restartRun()

    started = true
    VR.trace("started")
    pcall(function()
        local cam = CS.UnityEngine.Camera.main
        local camName = "none"
        if cam ~= nil and not cam:Equals(nil) then camName = cam.name end
        local worldAt, playerAt = "none", "none"
        if world ~= nil then worldAt = tostring(world.transform.position) end
        if playerTf ~= nil then playerAt = tostring(playerTf.position) end
        VR.trace("camera.main=" .. camName .. " world=" .. worldAt .. " player=" .. playerAt)
    end)

    if not SND.enabled then
        EMRAPI:Log("[Doom] effects are off (settings: sound=" .. tostring(SET.sound) ..
                   ", platform audio=" .. tostring(SND.audio) .. ")")
    end

    -- The gamepad card belongs to the lobby now (launcher.lua), so the game
    -- opens on its main menu instead of repeating it.
    if menuRef ~= nil then openMenu(false) end
end

----------------------------------------------------------------------
-- deathmatch: Photon rooms through EMRAPI.Multiplayer, pawns replicated in
-- the level's own axes. Every helper hangs on VR: the main chunk is out of
-- chunk locals, and the weapon code above reaches these through the table.
----------------------------------------------------------------------
VR.dm = { active = false, inRoom = false, isHost = false, myActor = -1,
          pawns = {}, frags = {}, roomName = "LDOOM_DM", poseAcc = 0.0 }

-- The deathmatch names a player can pick on the MULTIPLAYER page. Fixed
-- strings on purpose: the Photon nickname is a Latin-1 friendly field and
-- the VR font is a capital WAD/typeface set, so all of it stays ASCII.
VR.NICKS = { "DOOMER", "RIPPER", "CYBER", "BARON", "MANCUBUS", "IMP", "PINKY", "ARCHVILE" }

function VR.dmNick()
    local n = SET.nick or 1
    if n < 1 or n > #VR.NICKS then n = 1 end
    return VR.NICKS[n]
end

function VR.dmCycleNick(dir)
    local n = (SET.nick or 1) + (dir < 0 and -1 or 1)
    if n > #VR.NICKS then n = 1 elseif n < 1 then n = #VR.NICKS end
    SET.nick = n
    SET.save()
    local mp = EMRAPI.Multiplayer
    if mp ~= nil then pcall(function() mp:SetNickname(VR.dmNick()) end) end
    if VR.dm ~= nil and VR.dm.inRoom then
        VR.dmSend({ t = "nick", n = VR.dmNick() })
    end
    return VR.dmNick()
end

function VR.dmSend(data)
    local dm = VR.dm
    if dm == nil or not dm.inRoom then return end
    local mp = EMRAPI.Multiplayer
    if mp == nil or EMRAPI.Json == nil then return end
    pcall(function() mp:SendEvent("dm", EMRAPI.Json:Encode(data)) end)
end

function VR.dmReg()
    local dm = VR.dm
    if dm == nil or dm.regDone then return end
    dm.regDone = true
    local mp = EMRAPI.Multiplayer
    if mp == nil then return end
    pcall(function() mp:SetAvatarsEnabled(false) end)
    pcall(function()
        mp:OnEvent("dm", function(actor, json) VR.dmOnEvent(actor, json) end)
    end)
    pcall(function()
        mp:OnPlayerJoined(function(actor, nick)
            local p = VR.dmPawn(actor)
            if nick ~= nil and tostring(nick) ~= "" then p.nick = tostring(nick) end
            if VR.dm.active then
                say((p.nick or TEXT.cur().dmJoined))
            end
        end)
    end)
    pcall(function()
        mp:OnPlayerLeft(function(actor)
            local p = VR.dm.pawns[actor]
            if p ~= nil then
                p.dead = true
                if p.go ~= nil then p.go:SetActive(false) end
            end
        end)
    end)
end

function VR.dmConnect(done)
    local dm = VR.dm
    local mp = EMRAPI.Multiplayer
    if mp == nil then
        say(TEXT.cur().dmErr)
        SND.play("dsnoway")
        return false
    end
    if dm.msUp then
        if done ~= nil then done(true) end
        return true
    end
    pcall(function() mp:SetNickname(VR.dmNick()) end)
    local okCall = pcall(function()
        mp:Connect(function(ok, err)
            dm.msUp = ok == true
            if ok then
                if done ~= nil then done(true) end
            else
                say(TEXT.cur().dmErr)
                SND.play("dsnoway")
            end
        end)
    end)
    if not okCall then
        say(TEXT.cur().dmErr)
        return false
    end
    return true
end

function VR.openDmPage()
    if EMRAPI.Multiplayer == nil then
        say(TEXT.cur().dmErr)
        SND.play("dsnoway")
        return
    end
    local t = TEXT.cur()
    menuMode = "dm"
    paused = true
    -- Row 0 cycles the chosen nickname (left/right in the menu changes it in
    -- place, A opens the host/join page), so the name can be changed before
    -- connecting - after SetNickname the platform takes it as the Photon
    -- name for the room.
    menuRef:OpenList(t.dmTitle,
        { string.format(t.nick, VR.dmNick()), t.dmHost, t.dmJoin, t.back }, 0)
    SND.play("dsswtchn")
end

function VR.dmShowWait()
    local dm = VR.dm
    local t = TEXT.cur()
    dm.myActor = -1
    pcall(function() dm.myActor = EMRAPI.Multiplayer:GetLocalActor() end)
    menuMode = "dmwait"
    paused = true
    if dm.isHost then
        local n = 1
        pcall(function() n = EMRAPI.Multiplayer:GetPlayerCount() end)
        menuRef:OpenList(t.dmTitle, { t.dmWait .. " " .. tostring(n), t.dmStart, t.back }, 0)
    else
        menuRef:OpenList(t.dmTitle, { t.dmWaiting, t.back }, 0)
    end
    SND.play("dsswtchn")
end

function VR.dmHost()
    VR.dmConnect(function(ok)
        if not ok then return end
        VR.dmReg()
        local dm = VR.dm
        local mp = EMRAPI.Multiplayer
        local okCall = pcall(function()
            mp:CreateRoom(dm.roomName, 4, function(ok2, err)
                if not ok2 then
                    say(TEXT.cur().dmErr)
                    return
                end
                dm.inRoom = true
                dm.isHost = true
                VR.dmShowWait()
            end)
        end)
        if not okCall then say(TEXT.cur().dmErr) end
    end)
end

function VR.dmJoinList()
    VR.dmConnect(function(ok)
        if not ok then return end
        VR.dmReg()
        local dm = VR.dm
        local t = TEXT.cur()
        local mp = EMRAPI.Multiplayer
        local okCall = pcall(function()
            mp:GetRoomList(function(json, err)
                local rooms = {}
                if json ~= nil and EMRAPI.Json ~= nil then
                    local okd, dec = pcall(function() return EMRAPI.Json:Decode(json) end)
                    if okd and type(dec) == "table" then rooms = dec end
                end
                dm.rooms = rooms
                local labels = {}
                if #rooms == 0 then labels[#labels + 1] = t.dmNoRooms end
                for _, r in ipairs(rooms) do
                    labels[#labels + 1] = tostring(r.name) .. " (" ..
                        tostring(r.players or 0) .. "/" .. tostring(r.maxPlayers or 4) .. ")"
                end
                labels[#labels + 1] = t.back
                menuMode = "dmjoin"
                paused = true
                menuRef:OpenList(t.dmTitle, labels, 0)
                SND.play("dsswtchn")
            end)
        end)
        if not okCall then say(t.dmErr) end
    end)
end

function VR.dmPick(i)
    if i == 0 then
        -- Confirming the name row cycles it forward, like A on an option.
        VR.dmCycleNick(1)
        VR.openDmPage()
    elseif i == 1 then VR.dmHost()
    elseif i == 2 then VR.dmJoinList()
    else VR.dmBack() end
end

function VR.dmPickJoin(i)
    local dm = VR.dm
    local rooms = dm.rooms or {}
    if i >= #rooms then
        VR.dmBack()
        return
    end
    local room = rooms[i + 1]
    local mp = EMRAPI.Multiplayer
    local okCall = pcall(function()
        mp:JoinRoom(room.name, function(ok, err)
            if not ok then
                say(TEXT.cur().dmErr)
                return
            end
            dm.inRoom = true
            dm.isHost = false
            VR.dmShowWait()
        end)
    end)
    if not okCall then say(TEXT.cur().dmErr) end
end

function VR.dmPickWait(i)
    local dm = VR.dm
    if dm.isHost then
        if i == 1 then VR.dmStartMatch()
        elseif i == 2 then VR.dmBack() end
    else
        if i == 1 then VR.dmBack() end
    end
end

function VR.dmBack()
    VR.dmLeaveRoom()
    openMenu(false)
end

function VR.dmLeaveRoom()
    local dm = VR.dm
    if dm == nil then return end
    local wasIn = dm.inRoom
    dm.active = false
    dm.inRoom = false
    dm.isHost = false
    dm.respawnAt = nil
    VR.dmClearPawns()
    if wasIn and EMRAPI.Multiplayer ~= nil then
        pcall(function() EMRAPI.Multiplayer:LeaveRoom(function(ok, err) end) end)
    end
end

function VR.dmLevelIndex()
    for i, e in ipairs(levels) do
        if e.world == "DoomWorldDm" then return i end
    end
    return 1
end

function VR.dmActorList()
    local out = {}
    local mp = EMRAPI.Multiplayer
    if mp ~= nil and EMRAPI.Json ~= nil then
        local ok, dec = pcall(function() return EMRAPI.Json:Decode(mp:GetPlayers()) end)
        if ok and type(dec) == "table" then
            for _, p in ipairs(dec) do
                if type(p) == "table" and p.actor ~= nil then out[#out + 1] = p.actor end
            end
        end
    end
    if #out == 0 then out = { VR.dm.myActor > 0 and VR.dm.myActor or 1 } end
    table.sort(out)
    return out
end

function VR.dmStartMatch()
    VR.dmSend({ t = "start", lvl = VR.dmLevelIndex() })
    VR.dmBeginMatch()
end

function VR.dmBeginMatch()
    local dm = VR.dm
    VR.dmClearPawns()
    dm.pawns = {}
    dm.frags = {}
    dm.active = true
    dm.respawnAt = nil
    local mp = EMRAPI.Multiplayer
    if mp ~= nil then
        pcall(function()
            local a = mp:GetLocalActor()
            if a ~= nil and a >= 0 then dm.myActor = a end
        end)
    end
    VR.beginPick(function()
        startLevel(VR.dmLevelIndex())
        VR.dmPlaceAtSpawn(true)
        say(TEXT.cur().dmTitle)
    end)
end

function VR.dmSpawnPoint(initial)
    local starts = (level ~= nil and level.starts) or {}
    if #starts == 0 then return nil end
    local dm = VR.dm
    if initial then
        local actors = VR.dmActorList()
        local idx = 1
        for i, a in ipairs(actors) do
            if a == dm.myActor then idx = i break end
        end
        return starts[((idx - 1) % #starts) + 1]
    end
    -- Respawn: the start whose nearest other player is furthest away.
    local best, bestScore = starts[1], -1.0
    for _, s in ipairs(starts) do
        local sx, sz = s.x * SCALE, s.y * SCALE
        local score = 1e9
        for actor, p in pairs(dm.pawns) do
            if actor ~= dm.myActor and not p.dead and p.x ~= nil then
                local d = math.sqrt((p.x - sx) * (p.x - sx) + (p.z - sz) * (p.z - sz))
                if d < score then score = d end
            end
        end
        if score > bestScore then best, bestScore = s, score end
    end
    return best
end

function VR.dmPlaceAtSpawn(initial)
    if playerTf == nil or world == nil then return end
    local s = VR.dmSpawnPoint(initial)
    if s == nil then return end
    local lx, lz = s.x * SCALE, s.y * SCALE
    local w = world.transform:TransformPoint(Vector3(lx, 0.0, lz))
    local fake = { tf = playerTf, height = 20.0 }
    local fl = MON.floorAt(fake, w.x, w.z)
    if fl == nil then return end
    local lp = world.transform:InverseTransformPoint(Vector3(w.x, fl, w.z))
    if controller ~= nil then pcall(function() controller.enabled = false end) end
    playerTf.localPosition = Vector3(lp.x, lp.y + ccHalfHeight, lp.z)
    yaw = 90.0 - (s.angle or 0)
    playerTf.localRotation = Quaternion.Euler(0.0, yaw, 0.0)
    momX, momZ, momY = 0.0, 0.0, 0.0
    pcall(function() Physics.SyncTransforms() end)
    if controller ~= nil then pcall(function() controller.enabled = true end) end
    spawnPoint = Vector3(lp.x, lp.y + ccHalfHeight, lp.z)
    spawnYaw = yaw
    local pp = playerTf.localPosition
    local dm = VR.dm
    dm.spawnX, dm.spawnZ = pp.x, pp.z
end

function VR.dmPawn(actor)
    local dm = VR.dm
    local p = dm.pawns[actor]
    if p == nil then
        p = { actor = actor, hp = 100 }
        dm.pawns[actor] = p
    end
    return p
end

function VR.dmPawnGo(pawn)
    if pawn.go ~= nil then return pawn.go end
    if world == nil then return nil end
    local go = EMRAPI.Bundle:Instantiate("DoomDmPawn")
    if go == nil then return nil end
    go.transform:SetParent(world.transform, false)
    go.transform.localPosition = Vector3(pawn.x or 0.0, pawn.y or 0.0, pawn.z or 0.0)
    pawn.go = go
    pawn.tf = go.transform
    return go
end

function VR.dmClearPawns()
    local dm = VR.dm
    if dm == nil then return end
    for _, p in pairs(dm.pawns) do
        if p.go ~= nil then VR.discard(p.go) end
    end
    dm.pawns = {}
end

function VR.dmSendPose()
    if playerTf == nil then return end
    local lp = playerTf.localPosition
    VR.dmSend({ t = "pose", x = lp.x, y = lp.y - ccHalfHeight, z = lp.z,
                yaw = yaw, hp = health, w = currentWeapon, n = VR.dmNick() })
end

function VR.dmUpdatePawns(dt)
    local dm = VR.dm
    if playerTf == nil then return end
    local pp = playerTf.position
    local blend = math.min(1.0, dt * 12.0)
    for actor, p in pairs(dm.pawns) do
        if actor ~= dm.myActor and p.x ~= nil and p.go ~= nil then
            local cur = p.tf.localPosition
            p.tf.localPosition = Vector3(cur.x + (p.x - cur.x) * blend, p.y,
                                         cur.z + (p.z - cur.z) * blend)
            local wp = p.tf.position
            local ang = (math.atan2 or math.atan)(pp.x - wp.x, pp.z - wp.z) * 57.2957795
            p.tf.rotation = Quaternion.Euler(0.0, ang, 0.0)
        end
    end
end

function VR.dmTick(dt)
    local dm = VR.dm
    if dm == nil or not dm.active then return end
    for _, it in ipairs(items) do
        if it.respawnAt ~= nil and leveltime >= it.respawnAt then
            it.respawnAt = nil
            it.taken = false
            if it.tf ~= nil then it.tf.gameObject:SetActive(true) end
        end
    end
    if dm.respawnAt ~= nil and leveltime >= dm.respawnAt then
        dm.respawnAt = nil
        VR.dmResetLoadout()
        VR.dmPlaceAtSpawn(false)
        pushHud()
    end
    VR.dmUpdatePawns(dt)
    dm.poseAcc = (dm.poseAcc or 0.0) + dt
    if dm.poseAcc >= 0.1 then
        dm.poseAcc = 0.0
        VR.dmSendPose()
    end
end

function VR.dmResetLoadout()
    health = 100
    armor = 0
    backpack = false
    keys = { false, false, false }
    skullKeys = { false, false, false }
    weapons = { [1] = true, [2] = true }
    currentWeapon = 2
    berserk = false
    VR.berserkUntil = 0
    switchTo = 0
    switchDrop = 0.0
    ammo = { bullets = 50, shells = 0, cells = 0, rockets = 0 }
end

function VR.dmHit(victim, dmg, point, shooter)
    local dm = VR.dm
    if dm == nil or not dm.active then return end
    dmg = math.floor(dmg or 0)
    if dmg <= 0 then return end
    local killer = shooter or dm.myActor
    local p = dm.pawns[victim]
    if p ~= nil then p.hp = (p.hp or 100) - dmg end
    if point ~= nil and fxRef ~= nil then fxRef:SpawnPuff(point) end
    if victim == dm.myActor then VR.dmLocalDamage(dmg, killer) end
    VR.dmSend({ t = "hit", v = victim, d = dmg, s = killer })
end

function VR.dmLocalDamage(amount, killer)
    local dm = VR.dm
    if dm == nil or not dm.active or dm.respawnAt ~= nil then return end
    local hurt = amount
    if armor > 0 then
        local absorbed = math.floor(amount / 3)
        if absorbed > armor then absorbed = armor end
        armor = armor - absorbed
        hurt = amount - absorbed
    end
    health = health - hurt
    if health < 0 then health = 0 end
    pushHud()
    flashTint(1.0, 0.06, 0.04, math.min(0.6, 0.28 + hurt * 0.006))
    if health <= 0 then
        VR.dmDie(killer)
    else
        SND.play("dsplpain")
    end
end

function VR.dmDie(killer)
    local dm = VR.dm
    if dm.respawnAt ~= nil then return end
    health = 0
    pushHud()
    SND.play("dspldeth")
    VR.dmSend({ t = "die", v = dm.myActor, k = killer or -1 })
    dm.respawnAt = leveltime + 70
end

function VR.dmSplash(at, exceptActor)
    local dm = VR.dm
    if dm == nil or not dm.active or at == nil or world == nil then return end
    for actor, p in pairs(dm.pawns) do
        if actor ~= dm.myActor and actor ~= exceptActor and not p.dead and p.x ~= nil then
            local c = world.transform:TransformPoint(Vector3(p.x, p.y + 0.875, p.z))
            local d = (c - at).magnitude - 0.5
            if d >= 0.0 and d < 2.0 then
                VR.dmHit(actor, math.floor(110 * (1.0 - d / 2.0) + 0.5), at)
            end
        end
    end
end

function VR.dmItemTaken(it)
    local dm = VR.dm
    if dm == nil or not dm.active then return end
    local idx = nil
    for i, x in ipairs(items) do
        if x == it then idx = i break end
    end
    if idx ~= nil then
        it.respawnAt = leveltime + 1050
        VR.dmSend({ t = "item", i = idx })
    end
end

function VR.dmPawnRay(from, dir, maxDist)
    local dm = VR.dm
    if dm == nil or not dm.active or world == nil then return nil end
    local best = nil
    for actor, p in pairs(dm.pawns) do
        if actor ~= dm.myActor and not p.dead and p.x ~= nil then
            local c = world.transform:TransformPoint(Vector3(p.x, p.y, p.z))
            local ox, oz = from.x - c.x, from.z - c.z
            local a = dir.x * dir.x + dir.z * dir.z
            if a > 0.000001 then
                local b = 2.0 * (ox * dir.x + oz * dir.z)
                local q = ox * ox + oz * oz - 0.25
                local disc = b * b - 4.0 * a * q
                if disc >= 0.0 then
                    local t = (-b - math.sqrt(disc)) / (2.0 * a)
                    if t < 0.0 then t = 0.0 end
                    if t <= maxDist then
                        local y = from.y + dir.y * t
                        if y >= c.y - 0.1 and y <= c.y + 1.75 then
                            if best == nil or t < best.t then
                                best = { actor = actor, t = t,
                                         point = from + dir * t }
                            end
                        end
                    end
                end
            end
        end
    end
    return best
end

function VR.dmMeleePawn(from, fwd)
    local hit = VR.dmPawnRay(from, fwd, MON.MELEE_RANGE)
    if hit == nil then return nil end
    local dmg = math.random(1, 10) * 2
    if berserk and currentWeapon == 1 then dmg = dmg * 10 end
    return hit.actor, dmg
end

function VR.dmMissilePawn(from, to)
    local dm = VR.dm
    if dm == nil or not dm.active or world == nil then return nil end
    local seg = to - from
    local len2 = seg.x * seg.x + seg.y * seg.y + seg.z * seg.z
    if len2 < 0.000001 then return nil end
    local segLen = math.sqrt(len2)
    local best = nil
    for actor, p in pairs(dm.pawns) do
        if actor ~= dm.myActor and not p.dead and p.x ~= nil then
            local c = world.transform:TransformPoint(Vector3(p.x, p.y + 0.875, p.z))
            local rel = c - from
            local tt = (rel.x * seg.x + rel.y * seg.y + rel.z * seg.z) / len2
            if tt >= 0.0 and tt <= 1.0 then
                local at = from + seg * tt
                if (c - at).magnitude <= 0.5 then
                    local t = segLen * tt
                    if best == nil or t < best.t then
                        best = { actor = actor, t = t, point = at }
                    end
                end
            end
        end
    end
    return best
end

function VR.dmOnEvent(actor, json)
    local dm = VR.dm
    if dm == nil or json == nil or EMRAPI.Json == nil then return end
    local ok, data = pcall(function() return EMRAPI.Json:Decode(json) end)
    if not ok or type(data) ~= "table" then return end
    local t = data.t
    if t == "start" then
        VR.dmBeginMatch()
        return
    end
    if not dm.active then return end
    if t == "nick" then
        local p = VR.dmPawn(actor)
        if data.n ~= nil and tostring(data.n) ~= "" then p.nick = tostring(data.n) end
    elseif t == "pose" then
        local p = VR.dmPawn(actor)
        p.x, p.y, p.z = tonumber(data.x), tonumber(data.y), tonumber(data.z)
        p.yaw, p.w = tonumber(data.yaw), tonumber(data.w)
        if data.n ~= nil and tostring(data.n) ~= "" then p.nick = tostring(data.n) end
        local hp = tonumber(data.hp)
        if hp ~= nil then p.hp = hp end
        if p.dead and hp ~= nil and hp > 0 then
            p.dead = false
            if p.go ~= nil then p.go:SetActive(true) end
        end
        if p.x ~= nil then VR.dmPawnGo(p) end
    elseif t == "hit" then
        local v, d = tonumber(data.v), tonumber(data.d)
        if v ~= nil and d ~= nil then
            local p = dm.pawns[v]
            if p ~= nil then p.hp = (p.hp or 100) - d end
            if v == dm.myActor then VR.dmLocalDamage(d, tonumber(data.s)) end
        end
    elseif t == "die" then
        local v, k = tonumber(data.v), tonumber(data.k)
        if v ~= nil then
            local p = dm.pawns[v]
            if p ~= nil then
                p.dead = true
                if p.go ~= nil then p.go:SetActive(false) end
            end
        end
        if k ~= nil and k >= 0 then
            dm.frags[k] = (dm.frags[k] or 0) + 1
        end
        if k ~= nil and k == dm.myActor then
            say(string.format(TEXT.cur().dmScore, dm.frags[dm.myActor] or 0,
                              v ~= nil and (dm.frags[v] or 0) or 0))
            SND.play("dsswtchn")
        elseif v ~= nil and v == dm.myActor then
            say(TEXT.cur().dmDeath)
        end
    elseif t == "item" then
        local idx = tonumber(data.i)
        local it = idx ~= nil and items[idx] or nil
        if it ~= nil and not it.taken then
            it.taken = true
            if it.tf ~= nil then it.tf.gameObject:SetActive(false) end
            it.respawnAt = leveltime + 1050
        end
    end
end

-- The platform calls start. A failure used to leave the player in an empty
-- scene with no hint why, so the body above runs under pcall and every step
-- lands in doom_log.txt.
function start()
    VR.traceOn, VR.traceFirst = true, true
    pcall(function() VR.trace("start platform=" .. tostring(EMRAPI.System:GetPlatform())) end)
    local ok, err = pcall(startGame)
    if not ok then
        VR.trace("START FAILED: " .. tostring(err))
        EMRAPI:LogError("[Doom] start failed: " .. tostring(err))
    end
end

-- One 35 Hz simulation step. Input is sampled per frame and reused across the
-- tics of that frame, which is what the original does with its tic commands.
local function runTic(moveIn, turnIn, running, strafing)
    leveltime = leveltime + 1

    -- Dead: the only thing that moves is the fall. Input, hazards, items and
    -- shooting all stop until the level is rebuilt.
    if VR.death ~= nil and VR.death.active then
        VR.stepDeath()
        return
    end

    if not strafing and turnIn ~= 0.0 then
        yaw = yaw + turnIn * (running and TURN_RUN or TURN_WALK) * SET.turn
        playerTf.rotation = Quaternion.Euler(0.0, yaw, 0.0)
    end

    local fwd = playerTf.forward
    local right = playerTf.right

    if moveIn ~= 0.0 then
        local t = (running and FWD_RUN or FWD_WALK) * moveIn * SET.move
        momX = momX + fwd.x * t
        momZ = momZ + fwd.z * t
    end

    -- Holding B turns the stick's X axis into sidestepping, which is the only
    -- way to strafe without a second stick.
    if strafing and turnIn ~= 0.0 then
        local t = (running and SIDE_RUN or SIDE_WALK) * turnIn * SET.move
        momX = momX + right.x * t
        momZ = momZ + right.z * t
    end

    local wasGrounded = grounded

    if grounded then
        momX = momX * FRICTION
        momZ = momZ * FRICTION
        if momX * momX + momZ * momZ < STOPSPEED * STOPSPEED then
            momX, momZ = 0.0, 0.0
        end
        if momY < 0.0 then momY = -GROUND_STICK end
    end
    momY = momY - GRAVITY

    -- Friction stops while the player is off the floor, so this clamp is what
    -- keeps a fall in check: without it every tic of a drop added its thrust on
    -- top of a speed nothing was slowing down, and a run off a ledge ran away
    -- with itself.
    if momX > MAXMOVE then momX = MAXMOVE elseif momX < -MAXMOVE then momX = -MAXMOVE end
    if momZ > MAXMOVE then momZ = MAXMOVE elseif momZ < -MAXMOVE then momZ = -MAXMOVE end

    -- Planes move before the player does, so a lift's travel this tic is known
    -- and can be handed to whoever is riding it.
    local ride = 0.0
    if level ~= nil then
        updateTasks()
        updateSwitches()
        local rider = findRideMover()
        if rider ~= nil then
            ride = rider.delta
            -- The platform dictates vertical motion while it carries the player.
            momY = -GROUND_STICK
        end
    end

    -- Momentum is per tic, so one Move call per tic converts straight to metres.
    -- A monster in the way blocks the step as Doom's P_TryMove does; without
    -- this the CharacterController climbed the capsule of the demon.
    local ppos = playerTf.position
    local stepX, stepZ = momX * SCALE, momZ * SCALE
    if MON.playerBlocked(ppos.x, ppos.z, stepX, stepZ) then
        if not MON.playerBlocked(ppos.x, ppos.z, stepX, 0.0) then
            momZ = 0.0
        elseif not MON.playerBlocked(ppos.x, ppos.z, 0.0, stepZ) then
            momX = 0.0
        else
            momX, momZ = 0.0, 0.0
        end
    end
    local vertical = (ride ~= 0.0) and ride or momY
    local before = playerTf.localPosition
    controller:Move(Vector3(momX * SCALE, vertical * SCALE, momZ * SCALE))

    -- The capsule is built without a step of its own (Unity's lifts it into the
    -- ceiling of a 64-unit passage and stops the player dead at the opening), so
    -- a walk into a step it cannot climb is retried the way P_TryMove does it:
    -- up, across, then back down. It only runs when the move was actually cut
    -- short, and the drop is what keeps a wall a wall - a rise the step cannot
    -- reach just falls back to where it started.
    local want = math.sqrt(momX * momX + momZ * momZ) * SCALE
    if wasGrounded and want > 0.001 then
        local after = playerTf.localPosition
        local gotX, gotZ = after.x - before.x, after.z - before.z
        if math.sqrt(gotX * gotX + gotZ * gotZ) < want * 0.5 then
            controller:Move(Vector3(0.0, STEP_HEIGHT, 0.0))
            controller:Move(Vector3(momX * SCALE, 0.0, momZ * SCALE))
            controller:Move(Vector3(0.0, -STEP_HEIGHT, 0.0))
        end
    end

    grounded = controller.isGrounded

    local lp = playerTf.localPosition
    local nowX, nowY = lp.x / SCALE, lp.z / SCALE

    if level ~= nil then
        if usePending then
            usePending = false
            -- The line data is in the level's own axes; in VR the world is
            -- turned, so the heading has to be taken back into them.
            local ufx, ufz = fwd.x, fwd.z
            if vr then
                local lf = world.transform:InverseTransformDirection(fwd)
                ufx, ufz = lf.x, lf.z
            end
            tryUse(nowX, nowY, ufx, ufz)
        end
        checkWalkTriggers(prevX, prevY, nowX, nowY)

        -- Items, hazards and the shooting edge all run on the tic clock so a
        -- fast frame rate cannot apply them more often than the original.
        if respawnTic == 0 then
            if firePending then
                firePending = false
                fireWeapon()
            end
            if cyclePending then
                cyclePending = false
                cycleWeapon()
            end
            updateMissiles()
            MON.think()
            checkItems(nowX, nowY, lp.y - ccHalfHeight, ccHalfHeight * 2.0)

            if level.damage ~= nil and (leveltime % 32) == 0 then
                for i = 1, #level.damage do
                    local d = level.damage[i]
                    if insidePoly(d.poly, nowX, nowY) then
                        takeDamage(d.dmg)
                        break
                    end
                end
            end
        end
    end
    prevX, prevY = nowX, nowY

    if respawnTic > 0 then
        respawnTic = respawnTic - 1
        if respawnTic == 0 then respawn() end
    end

    if camTf ~= nil and (not vr or VR.flat) then
        local bob = (momX * momX + momZ * momZ) * 0.25
        if bob > MAXBOB then bob = MAXBOB end
        local phase = (leveltime % BOB_TICS) / BOB_TICS * 6.2831853
        camTf.localPosition = Vector3(0.0, eyeBase + bob * 0.5 * math.sin(phase) * SCALE, 0.0)
    end

    -- The weapon rides the run: a circle whose radius grows with the speed,
    -- which is what A_WeaponReady draws, plus the kick from the last shot
    -- decaying away. Both are in Doom's screen units, so the barrel sweeps the
    -- view the way it does in the original.
    local amount = (momX * momX + momZ * momZ) * 0.25
    if amount > MAXBOB then amount = MAXBOB end
    local wphase = leveltime * WEAPON_BOB_RATE
    weaponBobX = math.cos(wphase) * amount * WEAPON_BOB_X
    weaponBobY = math.sin(wphase) * amount * WEAPON_BOB_Y
    kickX = kickX * WEAPON_KICK_DECAY
    kickY = kickY * WEAPON_KICK_DECAY

    -- A change that reached the bottom swaps the gun here, and that is the
    -- moment the bar's weapon number has to follow it.
    if updateWeaponSwitch() then
        pushHud()
        if currentWeapon == 8 then SND.play("dssawup") end
    end

    -- A_ReFire's other half: a shot that spent the last round switches at the
    -- END of the firing sequence, trigger released or not. One-shot per shot
    -- (weaponAnim.tic = -1), and it does not fight a manual switch to an
    -- empty gun (weaponAnim.weapon no longer matches after the swap).
    if weaponAnim.tic >= 0 and weaponAnim.weapon == currentWeapon
        and switchTo == 0 and WEAPON_AMMO[currentWeapon] ~= nil
        and leveltime - weaponAnim.tic >= (WEAPON_REFIRE[currentWeapon] or 0) then
        weaponAnim.tic = -1
        local left = WEAPON_AMMO[currentWeapon]
        if (ammo[left] or 0) < (WEAPON_COST[currentWeapon] or 1) then
            WEAPON_REFIRE.autoSwitch()
        end
    end
    pushWeaponMotion()

    -- The firing animation follows the tic clock: the frame the WAD state table
    -- would show, not a timer that drifts with the frame rate.
    local frame = 0
    if weaponAnim.weapon == currentWeapon and weaponAnim.tic >= 0 then
        frame = WEAPON_REFIRE.frameAt(currentWeapon, leveltime - weaponAnim.tic)
        if currentWeapon == 8 and weaponAnim.pose ~= nil
            and leveltime - weaponAnim.tic < 4 then
            frame = weaponAnim.pose
        end
    end
    -- The saw at rest alternates its two rest poses (C and D, frames 0 and 3
    -- in the baked list), four tics each, as S_SAW/S_SAWB do.
    if currentWeapon == 8 and frame == 0 and (leveltime % 8) >= 4 then frame = 3 end
    if frame ~= weaponAnim.shown then
        weaponAnim.shown = frame
        if hudRef ~= nil then hudRef:SetWeaponFrame(frame) end
    end

    -- The screen flashes fade on the tic clock too, so they last the same time
    -- whatever the frame rate is.
    updateTint()

    -- Muzzle flash: the flash sprite replaces the idle one for a few tics.
    local wantFlash = leveltime < flashUntil
    if wantFlash ~= flashState then
        flashState = wantFlash
        if hudRef ~= nil then hudRef:SetFlash(wantFlash) end
    end
end

-- Section profiler for the device log: a few spans of update() are timed
-- every frame and one line lands in doom_log.txt every few seconds, so a
-- report from the headset says WHAT was slow while the hands were moving,
-- not just that something was. The counters live on VR.perf (no new chunk
-- locals: the main chunk is near its 200-local cap).
VR.perf = { acc = {}, frames = 0, clock = 0.0 }

function VR.perfNow()
    return CS.UnityEngine.Time.realtimeSinceStartup
end

function VR.perfSpan(name, t0)
    local p = VR.perf
    p.acc[name] = (p.acc[name] or 0.0)
        + (CS.UnityEngine.Time.realtimeSinceStartup - t0) * 1000.0
end

function VR.perfReport(dt)
    local p = VR.perf
    p.frames = p.frames + 1
    p.clock = p.clock + dt
    if p.clock < 2.0 then return end
    local parts = {}
    for k, v in pairs(p.acc) do
        parts[#parts + 1] = k .. "=" .. string.format("%.2f", v / p.frames)
    end
    table.sort(parts)
    VR.trace(string.format("perf fps=%.0f %s", p.frames / p.clock,
        table.concat(parts, " ")))
    p.acc, p.frames, p.clock = {}, 0, 0.0
end

function update()
    if not started then return end

    local dt = EMRAPI.System:GetDeltaTime()
    if dt <= 0.0 then return end
    -- Never simulate more than a handful of tics at once: after a pause the
    -- accumulated time would otherwise fling the player across the level.
    if dt > 0.25 then dt = 0.25 end

    -- The body faces where the head does, menu or not.
    if vr and not VR.flat and playerTf ~= nil then VR.face() end
    local pt0 = VR.perfNow()
    VR.readHands()
    VR.frameNo = (VR.frameNo or 0) + 1
    VR.placeWeapon()
    if VR.hud ~= nil then VR.hud:Tick(dt) end
    if VR.dmTick ~= nil then VR.dmTick(dt) end
    if VR.fx ~= nil then VR.fx:Tick(dt) end
    VR.perfSpan("hands", pt0)

    -- The gun's lower half is hidden at the bar's top edge; the plane is
    -- rebuilt every frame because the head (or the panel) has moved.
    local pt1 = VR.perfNow()
    VR.updateClip()

    -- The bar and the menu run even while the game is frozen, and so does the
    -- music: Doom's tracks play through the pause menu.
    SND.tickMusic(dt)

    if VR.pending ~= nil then
        VR.pending.frames = VR.pending.frames - 1
        if VR.pending.frames <= 0 then
            local pending = VR.pending
            VR.pending = nil
            VR.runPending(pending)
        end
    end

    -- The menus run even while the game is frozen, and Start lives here.
    -- While the body is down the menu must not act: the death screen is its
    -- own page, and the key that ends it starts the rebuild.
    if VR.death ~= nil and VR.death.active then
        VR.placeCrosshair()
        if VR.updateDeath(dt) then return end
    elseif VR.closing ~= nil then
        -- The menu is on its way out and the level starts at the end of it, so
        -- no input reaches the list meanwhile.
        VR.placeCrosshair()
        VR.stepPick(dt)
    else
        updateMenuInput()
        VR.updateIntro(dt)
    end
    VR.perfSpan("menu", pt1)

    -- RB recentres: the world is turned so that the way the head points now is
    -- the way the player faces. Start is taken by the menu.
    if vr and not VR.flat and not (VR.death ~= nil and VR.death.active) then
        local rbHeld = Input.GetKey(KeyCode.__CastFrom(330 + VR.k.recenterButton))
        if rbHeld and not VR.startDown then VR.calibrate() end
        VR.startDown = rbHeld
    end

    if paused then
        accum = 0.0
        if vr and not VR.screen and playerTf ~= nil then VR.place() end
        VR.billboards()
        VR.placeCrosshair()
        VR.perfReport(dt)
        if dbg ~= nil then
            local what = "PAUSED"
            if menuMode == "main" then what = "MAIN MENU"
            elseif menuMode == "levels" then what = "LEVEL LIST" end
            dbg:Set("input", what)
            dbg:Set("speed", "0 u/s  paused")
        end
        return
    end

    -- GetAxisRaw avoids Unity's own input smoothing, which would stack on top
    -- of Doom's friction and make the controls feel loose.
    local rawV = axisBest("Vertical", "JoyY2")
    local rawH = axisBest("Horizontal", "JoyX2")
    local moveIn = deadzone(rawV)
    local turnIn = deadzone(rawH)
    -- Pad diagnostics for the device, where the axes cannot be watched live: a
    -- line every two seconds says what the stick reads and where the player is,
    -- so a pad that sends nothing at all is visible in the log too.
    VR.padClock = (VR.padClock or 0) + 1
    if VR.padClock > 70 then
        VR.padClock = 0
        local at = playerTf ~= nil and tostring(playerTf.localPosition) or "none"
        VR.trace(string.format("pad vertical=%.2f horizontal=%.2f move=%.2f turn=%.2f at %s",
                               rawV, rawH, moveIn, turnIn, at))
    end
    local running = button(BTN_LB)
    local strafing = button(BTN_B)
    local useHeld = button(BTN_A)

    -- Which numbers this pad actually sends: one line per number per run, so a
    -- report from the headset says what the pad is, not what the layout guessed.
    VR.btnSeen = VR.btnSeen or {}
    for i = 0, 19 do
        if not VR.btnSeen[i] and button(i) then
            VR.btnSeen[i] = true
            VR.trace("button " .. i)
        end
    end

    -- The head turns the body, so the stick's sideways axis can only strafe. On
    -- the 2D screen the head turns nothing, so the stick turns the body.
    if vr and not VR.flat then strafing = true end

    if editorInput then
        -- Arrow keys and WASD share the Horizontal/Vertical axes, so only the
        -- modifiers and the use key need a keyboard equivalent.
        if Input.GetKey(KeyCode.LeftShift) then running = true end
        if Input.GetKey(KeyCode.LeftAlt) then strafing = true end
        if Input.GetKey(KeyCode.E) or Input.GetKey(KeyCode.Space) then useHeld = true end
    end

    -- Latch the press. It stays pending until a tic actually runs, so a press
    -- landing on a frame that simulates nothing is not lost.
    if useHeld and not usePressed then usePending = true end
    usePressed = useHeld

    local fireHeld = button(BTN_FIRE)
    local nextHeld = button(BTN_NEXT)

    -- Hand gestures join the pad here, never instead of it: the right fist
    -- fires, OK uses (held long: next weapon), the left palm out walks and
    -- runs, and both fists together cycle the weapon (the platform reliably
    -- tells apart only fist, palm and OK).
    if vr and not VR.flat and VR.hs ~= nil then
        local g = VR.hs
        if g.use then useHeld = true end
        if g.fire then fireHeld = true end
        if g.next then nextHeld = true; fireHeld = false end
        if g.walk > 0.0 and moveIn == 0.0 then
            moveIn = g.walk
            if g.run then running = true end
        end
    end

    if editorInput then
        if Input.GetKey(KeyCode.LeftControl) or Input.GetKey(KeyCode.F) then fireHeld = true end
        if Input.GetKey(KeyCode.Q) then nextHeld = true end

        -- Direct weapon selection, as the number keys do in the original.
        -- Key 1 is the fists' slot, which also holds the chainsaw: it picks
        -- the saw when the player has one, the fists otherwise.
        if Input.GetKeyDown(KeyCode.__CastFrom(49)) then
            selectWeapon(weapons[8] and 8 or 1)
        end
        for w = 2, 8 do
            if Input.GetKeyDown(KeyCode.__CastFrom(48 + w)) then selectWeapon(w) end
        end
    end

    -- The chainsaw keeps cutting while the trigger is held; every other
    -- weapon waits for a fresh press.
    if fireHeld and (not firePressed or currentWeapon == 8) then firePending = true end
    firePressed = fireHeld
    if nextHeld and not cyclePressed then cyclePending = true end
    cyclePressed = nextHeld

    accum = accum + dt
    local pt2 = VR.perfNow()
    local guard = 0
    while accum >= TIC and guard < 8 do
        accum = accum - TIC
        guard = guard + 1
        runTic(moveIn, turnIn, running, strafing)
    end
    VR.perfSpan("tics", pt2)

    local pt3 = VR.perfNow()
    if vr and not VR.screen and playerTf ~= nil then VR.place() end
    -- After the world is placed round the head, not before: the billboards are
    -- yawed in world space.
    VR.billboards()
    VR.placeCrosshair()
    VR.perfSpan("tail", pt3)

    if dbg ~= nil then
        local speed = math.sqrt(momX * momX + momZ * momZ)
        dbg:Set("mom", string.format("%.2f u/tic = %.0f u/s", speed, speed * TICRATE))
        dbg:Set("level", string.format("%d/%d %s", levelIndex, #levels,
            (levels[levelIndex] ~= nil) and levels[levelIndex].world or "-"))
        dbg:Set("input", string.format("move %.2f turn %.2f%s%s%s",
            moveIn, turnIn, running and " RUN" or "", strafing and " STRAFE" or "",
            useHeld and " USE" or ""))
        dbg:Set("grounded", tostring(grounded))
        dbg:Set("keys", string.format("%s%s%s  tint %.2f",
            keys[1] and "blue " or "", keys[2] and "yellow " or "",
            keys[3] and "red" or "", tintA))

        if level ~= nil then
            local busy, moving = 0, 0
            for _, mv in pairs(movers) do
                if mv.busy then busy = busy + 1 end
                if mv.delta ~= nil and mv.delta ~= 0.0 then moving = moving + 1 end
            end
            dbg:Set("doors", string.format("%d movers, %d busy, %d moving now, %d tasks",
                #level.movers, busy, moving, #tasks))
            dbg:Set("last action", lastAction)

            -- Name the nearest usable line so it is obvious what A would do.
            local lp = playerTf.localPosition
            local px, py = lp.x / SCALE, lp.z / SCALE
            local bestKind, bestDist = "-", USE_RANGE
            for i = 1, #level.lines do
                local L = level.lines[i]
                if L.trig == "use" then
                    local d = pointSegDistance(px, py, L.x1, L.y1, L.x2, L.y2)
                    if d < bestDist then bestKind, bestDist = L.kind, d end
                end
            end
            dbg:Set("nearest use", bestKind == "-" and "none in range"
                or string.format("%s at %.0f u", bestKind, bestDist))

            local rider = findRideMover()
            dbg:Set("riding", rider ~= nil
                and string.format("%s (%.1f u/tic)", rider.name, rider.delta) or "-")
        end

        if leveltime < messageUntil then dbg:Set("message", message)
        else dbg:Set("message", "") end
    end
    VR.perfReport(dt)
end


function onDestroy()
    SND.stopMusic()
    if vr and EMRAPI.Camera ~= nil then EMRAPI.Camera:Reset() end
    if VR.screenGo ~= nil then
        VR.discard(VR.screenGo)
        VR.screenGo = nil
    end
    if VR.screenRt ~= nil then
        pcall(function() VR.screenRt:Release() end)
        VR.screenRt = nil
    end
    if VR.hud ~= nil then
        VR.hud:Destroy()
        VR.hud = nil
    end
    if VR.fx ~= nil then
        VR.fx:Clear()
        VR.fx = nil
    end
    if VR.menu ~= nil then
        VR.menu:Destroy()
        VR.menu = nil
    end
    if VR.mods ~= nil then VR.rtRelease() end
    if world ~= nil then
        -- The bundle stays loaded on this path (Quit returns to the launcher),
        -- so the level must really go: EMRAPI's own Destroy is the one that
        -- leaves objects standing on iOS, and the next run would build a second
        -- world on top of the first. VR.discard hides it first, then calls
        -- Unity's Object.Destroy, which does remove it.
        VR.discard(world)
        world = nil
    end
    movers = {}
    tasks = {}
    lineState = {}
    swAnims = {}
    items = {}
    levels = {}
    level = nil
    menuRef = nil
    hudRef = nil
    paused = false
    started = false
end
