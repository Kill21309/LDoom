-- Doom for ETMR — the launcher.
-- Авторы: kill21309, Muse, Claude, DeepSeek (см. AUTHORS.md).
--
-- The app opens in display "scene": there is no window, so the first thing the
-- player sees is a room. It is a prefab baked from the WAD's own textures —
-- E1M1's start-room walls, floor and ceiling, a door and the title screen on
-- the front wall (Editor/Wad/HubBuilder.cs, "DoomHub"). A package baked before
-- that prefab existed falls back to a plain room of Unity primitives.
--
-- The panel is hung in front of the eyes, below the screen on the wall, and
-- offers the two ways to play — VR, with the level drawn around the head, or
-- SCREEN, with the level on a flat quad just in front of it — and START hands
-- over to the game itself (Lua/doom.lua, the DoomVr prefab). QUIT closes the app.
--
-- The choice travels two ways. `_G.DOOM_LAUNCH` is the plain one: both scripts
-- run in the shared Lua state, and although each gets its own environment table,
-- `_G` in that table is still the real global one. The file beside the app is
-- the fallback, for a build where the shared route is not there. The game reads
-- both when it starts (see the launch section of doom.lua).
--
-- Nothing here needs a C# component: on the device only ETMR.AppSDK types are
-- kept by IL2CPP, so everything the launcher does is Lua and baked quads.
--
-- Gamepad: stick up/down picks a row, A selects, Start also works as A on the
-- rows, B goes back to the mode row. Layouts are the same as the game's:
-- Android A=0 B=1 Start=7, iOS A=14 B=13 Start=0.

local Input = CS.UnityEngine.Input
local KeyCode = CS.UnityEngine.KeyCode
local Vector3 = CS.UnityEngine.Vector3

local BTN_A, BTN_B, BTN_START = 0, 1, 7

local function applyButtonMap(platform)
    if platform == "ios" then
        BTN_A, BTN_B, BTN_START = 14, 13, 0
    end
end

local function button(index)
    return Input.GetKey(KeyCode.__CastFrom(330 + index))
end

-- Which button this pad actually reports. Cheap pads do not all call the "A"
-- button 0 (or 14 on iOS): a clone whose confirm is another number could
-- scroll this list but never select a row, and never read the gamepad card.
-- The lobby is the only place where the player's press can be watched on a
-- button the game does not need, so take the first held button (B excluded:
-- it means "back") and pass its number to the game (DOOM_LAUNCH.confirm),
-- where it becomes confirm/use for the rest of the run.
local function pressedIndex()
    if button(BTN_A) then return BTN_A end
    if button(BTN_START) then return BTN_START end
    for i = 0, 19 do
        if i ~= BTN_B and button(i) then return i end
    end
    return nil
end

-- Some clone pads do not put the stick on axes 0/1 (JoyY2/JoyX2 in the input
-- manager): take whichever reads stronger, a centred extra axis reads 0.
local function axisBest(primary, alternate)
    local a = Input.GetAxisRaw(primary) or 0.0
    local b = Input.GetAxisRaw(alternate) or 0.0
    if math.abs(b) > math.abs(a) then return b end
    return a
end

-- First line of a run truncates the log file, the rest append to it.
local traced = false

local function log(text)
    EMRAPI:Log("[Launcher] " .. text)
    -- A copy beside the app: the headset has no console, and when the game
    -- hands over badly the lobby's own steps are what explain it.
    pcall(function()
        local dir = CS.UnityEngine.Application.persistentDataPath
        local path = CS.System.IO.Path.Combine(dir, "launcher_log.txt")
        local line = text .. "\n"
        if traced then
            CS.System.IO.File.AppendAllText(path, line)
        else
            traced = true
            CS.System.IO.File.WriteAllText(path, line)
        end
    end)
end

-- All the state in one table: this chunk lives under the same 200-local limit
-- as doom.lua, so constants of its own would eat into it for no reason.
local L = {
    mode = "vr",          -- "vr" | "flat"
    selected = 0,         -- 0 mode, 1 start, 2 quit
    rows = 3,
    nav = 0,
    aDown = false,
    page = "notice",      -- "notice" (gamepad card) | "list" (modes)
    lang = "ru",          -- the settings file's language, for the card
    started = false,      -- the game has been handed over
    game = nil,           -- the DoomVr instance while a run is on
    panelDistance = 0.75, -- metres in front of the eyes
}

-- A click or a step in the panel. The platform's audio call is the same one the
-- game uses for its effects; a file that will not play leaves one line in the
-- log instead of vanishing.
local function beep(name)
    local ok, err = pcall(function() EMRAPI.Audio:Play("sounds/" .. name .. ".wav") end)
    if not ok and not L.warned then
        L.warned = true
        EMRAPI:LogWarning("[Launcher] sound " .. name .. " failed: " .. tostring(err))
    end
end

-- The language the game was left in, so the notice speaks the same one. The
-- settings file is the game's own (Lua/doom.lua reads the same keys); the
-- lobby only needs `lang`.
local function readLang()
    local lang = "ru"
    pcall(function()
        local path = CS.System.IO.Path.Combine(
            CS.UnityEngine.Application.persistentDataPath, "doom_settings.txt")
        if not CS.System.IO.File.Exists(path) then return end
        local text = CS.System.IO.File.ReadAllText(path)
        for key, value in text:gmatch("([%w_]+)=([^\r\n]+)") do
            if key == "lang" then lang = value == "en" and "en" or "ru" end
        end
    end)
    return lang
end

----------------------------------------------------------------------
-- the room
----------------------------------------------------------------------

-- A primitive by name, whatever the platform's spelling of it is: the API is
-- documented as "quad" in the capability probe, Unity's own enum is "Cube", and
-- a build that refuses both simply gets no room.
local function primitive(kind)
    local capital = kind:sub(1, 1):upper() .. kind:sub(2)
    local ok, go = pcall(function() return EMRAPI.Scene:CreatePrimitive(kind) end)
    if ok and go ~= nil then return go end
    ok, go = pcall(function() return EMRAPI.Scene:CreatePrimitive(capital) end)
    if ok and go ~= nil then return go end
    return nil
end

-- One box: centre in metres, size in metres, colour 0..1. The tint is set
-- through SetColor, the same call the game's menu uses to light a row.
local function box(root, mat, x, y, z, sx, sy, sz, r, g, b)
    local go = primitive("cube")
    if go == nil then return false end
    pcall(function()
        go.name = "Box"
        go.transform:SetParent(root.transform, false)
        go.transform.localPosition = Vector3(x, y, z)
        go.transform.localScale = Vector3(sx, sy, sz)
        local renderer = go:GetComponent("MeshRenderer")
        if renderer ~= nil and mat ~= nil then
            -- The primitive comes with Unity's lit default material, which the
            -- device build may not carry (and which needs a light anyway).
            renderer.sharedMaterial = CS.UnityEngine.Material(mat)
        end
        EMRAPI.Scene:SetColor(go, r, g, b, 1.0)
    end)
    return true
end

-- A closed room around the origin: the head sits at y = 0 when the platform
-- opens a scene app, so the floor is 1.6 m below the eyes. The walls are far
-- enough that the panel (0.75 m out) never touches them.
local function buildRoom(kit)
    local mat
    if kit ~= nil then
        local renderer = kit:GetComponent("MeshRenderer")
        if renderer ~= nil then mat = renderer.sharedMaterial end
    end

    local ok, root = pcall(function() return CS.UnityEngine.GameObject("LauncherRoom") end)
    if not ok or root == nil then return nil end

    local boxes = {
        -- x,     y,      z,     sx,   sy,   sz,   r,    g,    b
        { 0,    -1.70,  0,     10.0, 0.20, 10.0, 0.32, 0.32, 0.36 },  -- floor
        { 0,     2.10,  0,     10.0, 0.20, 10.0, 0.15, 0.15, 0.18 },  -- ceiling
        { 0,     0.20, -5.0,   10.0, 3.80, 0.20, 0.44, 0.34, 0.24 },  -- walls
        { 0,     0.20,  5.0,   10.0, 3.80, 0.20, 0.44, 0.34, 0.24 },
        {-5.0,   0.20,  0,      0.20, 3.80, 10.0, 0.38, 0.30, 0.22 },
        { 5.0,   0.20,  0,      0.20, 3.80, 10.0, 0.38, 0.30, 0.22 },
        {-2.8,  -0.70,  2.6,    0.55, 1.80, 0.55, 0.52, 0.20, 0.16 },  -- pillars
        { 2.8,  -0.70,  2.6,    0.55, 1.80, 0.55, 0.52, 0.20, 0.16 },
        {-2.8,   0.40,  2.6,    0.75, 0.40, 0.75, 0.60, 0.52, 0.28 },  -- capitals
        { 2.8,   0.40,  2.6,    0.75, 0.40, 0.75, 0.60, 0.52, 0.28 },
        { 0,    -1.55,  1.2,    3.00, 0.10, 2.00, 0.24, 0.22, 0.20 },  -- rug
    }

    local made = 0
    for i = 1, #boxes do
        local b = boxes[i]
        if box(root, mat, b[1], b[2], b[3], b[4], b[5], b[6], b[7], b[8], b[9]) then
            made = made + 1
        else
            break
        end
    end

    if made == 0 then return nil end
    return root
end

----------------------------------------------------------------------
-- the panel
----------------------------------------------------------------------

-- Reads the baked quads out of DoomLauncherPanel. Rows are one quad each; the
-- mode row is two quads, only one of them shown.
local function bindPanel(go)
    local root = go.transform
    local function find(path)
        local tf = root:Find(path)
        if tf == nil then return nil end
        return tf.gameObject
    end

    local panel = { root = go }
    -- The mode list's own furniture: the card stands alone on the first page,
    -- so these are lowered while the notice is up and raised with the list.
    panel.plate = find("Panel/Plate")
    panel.title = find("Panel/Title")
    panel.subtitle = find("Panel/Subtitle")
    panel.hint = find("Panel/Hint")
    panel.modeVr = find("Panel/ModeVr")
    panel.modeScreen = find("Panel/ModeScreen")
    panel.startRow = find("Panel/Start")
    panel.quitRow = find("Panel/Quit")
    panel.rows = { panel.modeVr, panel.startRow, panel.quitRow }
    panel.cursors = { find("Panel/Cursor0"), find("Panel/Cursor1"), find("Panel/Cursor2") }
    -- The gamepad card, one baked page per language.
    panel.notice = find("Panel/Notice")
    panel.noticeEn = find("Panel/Notice/EN")
    panel.noticeRu = find("Panel/Notice/RU")
    return panel
end

-- Lights the chosen row and moves the skull beside it, and shows the row for
-- the mode that is armed.
local function apply()
    local p = L.panel
    if p == nil then return end

    -- The notice is the lobby's first page: the mode list and the panel's
    -- title, subtitle and hint stay hidden until it has been read, so its
    -- words never draw over the card or poke into the list.
    local list = L.page ~= "notice"
    if p.plate ~= nil then p.plate:SetActive(list) end
    if p.title ~= nil then p.title:SetActive(list) end
    if p.subtitle ~= nil then p.subtitle:SetActive(list) end
    if p.hint ~= nil then p.hint:SetActive(list) end
    if p.notice ~= nil then
        p.notice:SetActive(not list)
        if p.noticeEn ~= nil then p.noticeEn:SetActive(L.lang ~= "ru") end
        if p.noticeRu ~= nil then p.noticeRu:SetActive(L.lang == "ru") end
    end

    if p.startRow ~= nil then p.startRow:SetActive(list) end
    if p.quitRow ~= nil then p.quitRow:SetActive(list) end
    if p.modeVr ~= nil then p.modeVr:SetActive(list and L.mode == "vr") end
    if p.modeScreen ~= nil then p.modeScreen:SetActive(list and L.mode ~= "vr") end

    for i = 1, #p.rows do
        local row = p.rows[i]
        if row ~= nil then
            local chosen = (i - 1) == L.selected
            local level = chosen and 1.0 or 0.62
            -- A dimmed row is the same call the game's own menu uses.
            EMRAPI.Scene:SetColor(row, level, level, level, 1.0)
            local cursor = p.cursors[i]
            if cursor ~= nil then cursor:SetActive(list and chosen) end
        end
    end
end

-- Hands over to the game. The mode goes into the shared globals and into a file
-- beside the app; the panel and the room are hidden (the game's world is drawn
-- around the head, so the room would show through it), and the launcher itself
-- stays alive and idle — destroying it from inside its own update is not worth
-- the risk on the device.
local function launch()
    if L.started then return end
    L.started = true
    log("launch mode=" .. tostring(L.mode))

    local ok = pcall(function()
        _G.DOOM_LAUNCH = { mode = L.mode, confirm = L.confirm }
    end)
    if not ok then log("the shared globals refused DOOM_LAUNCH; using the file only") end
    pcall(function()
        local dir = CS.UnityEngine.Application.persistentDataPath
        CS.System.IO.File.WriteAllText(
            CS.System.IO.Path.Combine(dir, "doom_launch.txt"),
            "mode=" .. L.mode .. "\nconfirm=" .. tostring(L.confirm or "") .. "\n")
    end)

    local okGo, game = pcall(function() return EMRAPI.Bundle:Instantiate("DoomVr") end)
    if not okGo or game == nil then
        L.started = false
        log("the game prefab is not in the package: " .. tostring(game))
        return
    end
    log("game instantiated")

    if L.panel ~= nil then L.panel.root:SetActive(false) end
    -- The 2D mode is watched from the hub: the room must stay, because the
    -- level is on a screen in it. In VR the level is drawn around the head and
    -- the room would show through it.
    if L.room ~= nil and L.mode ~= "flat" then L.room:SetActive(false) end
    L.game = game
    log("starting: " .. L.mode)
end

-- Returning from the game. The game's Quit calls this through the shared
-- globals instead of asking the platform to exit: the platform's exit unloads
-- the bundle while the launcher's own objects stay standing without shaders,
-- which is what left the pink window and room on the device. Here the game's
-- prefab is destroyed — its onDestroy takes the world, bar, menu and screen
-- down and stops the music — and the launcher brings its own room and panel
-- back.
local function returnToLobby()
    local game = L.game
    L.game = nil
    if game ~= nil then
        pcall(function() game:SetActive(false) end)
        pcall(function() CS.UnityEngine.Object.Destroy(game) end)
    end
    L.started = false
    L.selected = 0
    L.aDown = true          -- the Quit press must not select START again
    if L.panel ~= nil and L.panel.root ~= nil then L.panel.root:SetActive(true) end
    if L.room ~= nil then L.room:SetActive(true) end
    apply()
    log("back in the lobby")
end

local function select()
    if L.selected == 0 then
        L.mode = (L.mode == "vr") and "flat" or "vr"
        apply()
        return
    end
    if L.selected == 1 then
        launch()
        return
    end
    pcall(function() EMRAPI.App:RequestExit() end)
end

----------------------------------------------------------------------
-- lifecycle
----------------------------------------------------------------------

function start()
    traced = false
    L.page = "notice"
    L.lang = readLang()
    -- A button already held at launch must not dismiss the card before it has
    -- been read: the first press has to be a fresh one.
    L.aDown = true
    local platform = EMRAPI.System:GetPlatform()
    L.editorInput = (platform == "editor")
    applyButtonMap(platform)
    log("start platform=" .. tostring(platform))

    local okPanel, panelGo = pcall(function() return EMRAPI.Bundle:Instantiate("DoomLauncherPanel") end)
    if okPanel and panelGo ~= nil then
        -- 0.75 m out and 0.30 m down: the head is at y = 0, so the panel hangs
        -- under the eye line and leaves the screen on the far wall in view.
        local okAttach, attachErr = pcall(function()
            EMRAPI.Scene:AttachToHeadAt(panelGo, 0.0, -0.30, L.panelDistance)
        end)
        if not okAttach then log("panel attach failed: " .. tostring(attachErr)) end
        L.panel = bindPanel(panelGo)
        log("panel ready, rows=" .. tostring(#L.panel.rows))
    else
        log("the panel is not in the package: " .. tostring(panelGo))
    end

    -- The room: the baked hub, a room of E1M1's own textures. Older packages
    -- have no DoomHub, so the primitive room stays as the fallback; the kit
    -- quad is the material donor for it, and the first baked thing that pulls
    -- Doom/SceneUnlit into the bundle.
    local okHub, hub = pcall(function() return EMRAPI.Bundle:Instantiate("DoomHub") end)
    if okHub and hub ~= nil then
        L.room = hub
        log("the hub room came from DoomHub")
    else
        local kit = transform:Find("Kit")
        L.room = buildRoom(kit ~= nil and kit.gameObject or nil)
        if L.room == nil then log("the room could not be built; the panel stands alone") end
    end

    -- The game's Quit hands control back through this global instead of asking
    -- the platform to exit (see VR.quit in doom.lua).
    pcall(function() _G.DOOM_RETURN_TO_LOBBY = returnToLobby end)

    apply()
    log("ready; mode " .. L.mode)
end
function update()
    if L.started then return end

    -- The first page: the gamepad card. The stick does nothing here; A (or
    -- Start) reads it and raises the mode list.
    if L.page == "notice" then
        local index = pressedIndex()
        local act = index ~= nil
        if L.editorInput and Input.GetKeyDown(KeyCode.Return) then act = true end
        if act and not L.aDown then
            if index ~= nil then L.confirm = index end
            beep("dspstop")
            L.page = "list"
            apply()
            log("notice read; mode list up, confirm=" .. tostring(L.confirm))
        end
        L.aDown = act
        return
    end

    local vy = axisBest("Vertical", "JoyY2")
    local dir = 0
    if vy > 0.5 then dir = -1 elseif vy < -0.5 then dir = 1 end
    if dir ~= 0 and L.nav == 0 then
        L.selected = ((L.selected + dir) % L.rows + L.rows) % L.rows
        apply()
        beep("dspstop")
    end
    L.nav = dir

    -- A and Start both act: a player reaching for the pad's biggest button
    -- should not have to learn which one the launcher wanted. Whichever was
    -- pressed is remembered for the game.
    local index = pressedIndex()
    local act = index ~= nil
    if L.editorInput and Input.GetKeyDown(KeyCode.Return) then act = true end
    if act and not L.aDown then
        if index ~= nil then L.confirm = index end
        beep("dspistol")
        select()
    end
    L.aDown = act

    -- B backs out of the list of rows: it puts the skull back on the mode row
    -- without changing anything.
    local back = button(BTN_B)
    if back and not L.bDown then
        L.selected = 0
        apply()
    end
    L.bDown = back
end

function onDestroy()
    pcall(function() _G.DOOM_RETURN_TO_LOBBY = nil end)
    if L.game ~= nil then
        pcall(function() CS.UnityEngine.Object.Destroy(L.game) end)
        L.game = nil
    end
    if L.panel ~= nil then pcall(function() L.panel.root:SetActive(false) end) end
    if L.room ~= nil then pcall(function() L.room:SetActive(false) end) end
end
