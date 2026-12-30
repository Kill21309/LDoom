-- Headless VR harness: runs the real doom.lua in the editor, with a Lua stand-in
-- for the platform (EMRAPI) and for the gamepad, so menus, level loading and
-- walking can be driven and checked without a phone.
--
-- Globals set from C#: __inst(name) -> GameObject, __color(go, r, g, b, a),
-- __destroy(go), __log(text), SRC (table of lua sources: doom, rt_wad, ...),
-- LEVEL_DATA, LEVEL_DATA_TEST (TextAssets), HEAD (a GameObject for Camera.main).

local out = {}
local function note(s) out[#out + 1] = s end

-- ---- the gamepad ---------------------------------------------------------
local pad = { axes = { Vertical = 0, Horizontal = 0 }, keys = {} }
local fakeInput = {
    GetAxisRaw = function(name) return pad.axes[name] or 0 end,
    GetKey = function(k) return pad.keys[tostring(k):match("^%w+")] == true end,
    GetKeyDown = function(k) return false end,
}
local realUE = CS.UnityEngine
-- Destroy is refused outside play mode; DestroyImmediate does the same job here.
local fakeObject = setmetatable({ Destroy = function(o) realUE.Object.DestroyImmediate(o) end },
                               { __index = realUE.Object })
local fakeUE = setmetatable({ Input = fakeInput, Object = fakeObject }, { __index = realUE })
local fakeCS = setmetatable({ UnityEngine = fakeUE }, { __index = CS })

-- ---- the platform --------------------------------------------------------
local clock = 0.0
local audioCalls = 0
local audioPaths = {}
-- The stand-in's head and hands: the hands scenario drives them; otherwise
-- the head sits at the origin looking straight ahead and no hand is tracked.
local hands = {
    head = { x = 0.0, y = 0.0, z = 0.0, qx = 0.0, qy = 0.0, qz = 0.0, qw = 1.0 },
    left = { tracked = false, x = 0.0, y = 0.0, z = 0.0, gesture = "", pinch = 0.0 },
    right = { tracked = false, x = 0.0, y = 0.0, z = 0.0, gesture = "", pinch = 0.0 },
}
-- Minimal JSON for the flat payloads the game exchanges, and a Photon stub:
-- every call succeeds at once, sends are recorded, and the dm scenario
-- injects a peer through mpInject(actor, "dm", data-as-table).
local function jsonEncode(v)
    local tv = type(v)
    if tv == "number" then return tostring(v)
    elseif tv == "string" then
        return '"' .. v:gsub('["\\]', function(c) return "\\" .. c end) .. '"'
    elseif tv == "boolean" then return tostring(v)
    elseif tv == "table" then
        local parts = {}
        if #v > 0 then
            for i = 1, #v do parts[#parts + 1] = jsonEncode(v[i]) end
            return "[" .. table.concat(parts, ",") .. "]"
        end
        for k, val in pairs(v) do
            parts[#parts + 1] = jsonEncode(tostring(k)) .. ":" .. jsonEncode(val)
        end
        return "{" .. table.concat(parts, ",") .. "}"
    end
    return "null"
end
local function jsonDecode(s)
    if type(s) ~= "string" then return nil end
    local pos, len = 1, #s
    local parse
    local function ws() while pos <= len and s:sub(pos, pos):match("%s") do pos = pos + 1 end end
    parse = function()
        ws()
        local c = s:sub(pos, pos)
        if c == "{" then
            pos = pos + 1
            local out = {}
            ws()
            if s:sub(pos, pos) == "}" then pos = pos + 1 return out end
            while true do
                local k = parse()
                ws()
                if s:sub(pos, pos) == ":" then pos = pos + 1 end
                out[k] = parse()
                ws()
                local d = s:sub(pos, pos)
                pos = pos + 1
                if d == "}" then break end
            end
            return out
        elseif c == "[" then
            pos = pos + 1
            local out = {}
            ws()
            if s:sub(pos, pos) == "]" then pos = pos + 1 return out end
            while true do
                out[#out + 1] = parse()
                ws()
                local d = s:sub(pos, pos)
                pos = pos + 1
                if d == "]" then break end
            end
            return out
        elseif c == '"' then
            pos = pos + 1
            local buf = {}
            while pos <= len do
                local ch = s:sub(pos, pos)
                if ch == "\\" then
                    local nx = s:sub(pos + 1, pos + 1)
                    pos = pos + 2
                    if nx == "n" then buf[#buf + 1] = "\n"
                    elseif nx == "u" then pos = pos + 3
                    else buf[#buf + 1] = nx end
                elseif ch == '"' then
                    pos = pos + 1
                    break
                else
                    buf[#buf + 1] = ch
                    pos = pos + 1
                end
            end
            return table.concat(buf)
        else
            local num = s:match("^%-?%d+[%d%.eE%+%-]*", pos)
            if num ~= nil then pos = pos + #num return tonumber(num) end
            if s:sub(pos, pos + 3) == "true" then pos = pos + 4 return true end
            if s:sub(pos, pos + 4) == "false" then pos = pos + 5 return false end
            pos = pos + 1
            return nil
        end
    end
    local ok, v = pcall(parse)
    if ok then return v end
    return nil
end
local mpstub = {
    sent = {}, handlers = {}, actor = 1, connected = false, inRoom = false, room = "LDOOM_DM",
    peers = {
        { actor = 1, nick = "DOOMER", isMaster = true, isLocal = true },
        { actor = 2, nick = "PEER2", isMaster = false, isLocal = false },
    },
    rooms = { { name = "LDOOM_DM", players = 1, maxPlayers = 4 } },
}
local function mpInject(actor, name, data)
    local h = mpstub.handlers[name]
    if h ~= nil then h(actor, jsonEncode(data)) end
end
local emrMp = {
    Connect = function(self, cb) mpstub.connected = true if cb then cb(true, nil) end end,
    ConnectWithAppId = function(self, id, cb) mpstub.connected = true if cb then cb(true, nil) end end,
    Disconnect = function(self) mpstub.connected = false end,
    IsConnected = function(self) return mpstub.connected end,
    GetState = function(self) return mpstub.inRoom and "inroom" or (mpstub.connected and "connected" or "offline") end,
    OnDisconnected = function(self, cb) end,
    SetNickname = function(self, nick) mpstub.nick = nick end,
    CreateRoom = function(self, name, maxp, cb) mpstub.inRoom = true mpstub.room = name if cb then cb(true, nil) end end,
    JoinRoom = function(self, name, cb) mpstub.inRoom = true mpstub.room = name if cb then cb(true, nil) end end,
    JoinOrCreateRoom = function(self, name, maxp, cb) mpstub.inRoom = true if cb then cb(true, nil) end end,
    JoinRandomOrCreateRoom = function(self, maxp, cb) mpstub.inRoom = true if cb then cb(true, nil) end end,
    LeaveRoom = function(self, cb) mpstub.inRoom = false if cb then cb(true, nil) end end,
    GetRoomList = function(self, cb) if cb then cb(jsonEncode(mpstub.rooms), nil) end end,
    IsInRoom = function(self) return mpstub.inRoom end,
    GetRoomName = function(self) return mpstub.room end,
    GetPlayerCount = function(self) return #mpstub.peers end,
    IsMaster = function(self) return true end,
    GetLocalActor = function(self) return mpstub.actor end,
    GetPlayers = function(self) return jsonEncode(mpstub.peers) end,
    SendEvent = function(self, name, json) mpstub.sent[#mpstub.sent + 1] = { name = name, json = json } end,
    SendEventToAll = function(self, name, json) mpstub.sent[#mpstub.sent + 1] = { name = name, json = json, all = true } end,
    SendEventTo = function(self, actor, name, json) mpstub.sent[#mpstub.sent + 1] = { name = name, json = json, to = actor } end,
    OnEvent = function(self, name, cb) mpstub.handlers[name] = cb end,
    OffEvent = function(self, name) mpstub.handlers[name] = nil end,
    OnPlayerJoined = function(self, cb) mpstub.joined = cb end,
    OnPlayerLeft = function(self, cb) mpstub.left = cb end,
    OnMasterChanged = function(self, cb) end,
    SetAvatarsEnabled = function(self, on) end,
    SetSyncRate = function(self, hz) end,
    SetRoomProperty = function(self, k, v) end,
    GetRoomProperty = function(self, k) return "" end,
    SetPlayerProperty = function(self, k, v) end,
    GetPlayerProperty = function(self, a, k) return "" end,
    OnRoomPropertyChanged = function(self, cb) end,
    OnPlayerPropertyChanged = function(self, cb) end,
}
local emr = {
    App = { displayMode = "scene" },
    System = {
        GetDeltaTime = function() return 1 / 35 end,
        GetTime = function() return clock end,
        GetPlatform = function() return "ios" end,
        GetTrackingMode = function() return "3dof" end,
    },
    Input = {
        GetHeadRotationX = function() return hands.head.qx end,
        GetHeadRotationY = function() return hands.head.qy end,
        GetHeadRotationZ = function() return hands.head.qz end,
        GetHeadRotationW = function() return hands.head.qw end,
        GetHeadPositionX = function() return hands.head.x end,
        GetHeadPositionY = function() return hands.head.y end,
        GetHeadPositionZ = function() return hands.head.z end,
        IsHandTracked = function(self, hand)
            local h = hands[hand]
            return h ~= nil and h.tracked == true
        end,
        GetHandPosition = function(self, hand, point)
            local h = hands[hand]
            if h == nil then return 0.0, 0.0, 0.0 end
            return h.x, h.y, h.z
        end,
        GetHandRotation = function(self, hand, point)
            local h = hands[hand]
            if h == nil then return 0.0, 0.0, 0.0, 1.0 end
            return h.qx or 0.0, h.qy or 0.0, h.qz or 0.0, h.qw or 1.0
        end,
        GetHandPositionX = function(self, hand)
            local h = hands[hand]
            return h ~= nil and h.x or 0.0
        end,
        GetHandPositionY = function(self, hand)
            local h = hands[hand]
            return h ~= nil and h.y or 0.0
        end,
        GetHandPositionZ = function(self, hand)
            local h = hands[hand]
            return h ~= nil and h.z or 0.0
        end,
        GetHandGesture = function(self, hand)
            local h = hands[hand]
            return h ~= nil and h.gesture or ""
        end,
        GetPinchStrength = function(self, hand)
            local h = hands[hand]
            return h ~= nil and h.pinch or 0.0
        end,
        IsGrabbing = function(self, hand)
            local h = hands[hand]
            return h ~= nil and h.pinch > 0.6
        end,
    },
    Camera = { SetBackground = function() end, Reset = function() end },
    Audio = {
        Play = function(self, path) audioCalls = audioCalls + 1; audioPaths[#audioPaths + 1] = tostring(path) end,
        PlayAtPoint = function(self, path) audioCalls = audioCalls + 1; audioPaths[#audioPaths + 1] = tostring(path) end,
    },
    Scene = {
        SetColor = function(self, go, r, g, b, a) __color(go, r, g, b, a) end,
        AttachToHeadAt = function(self, go, x, y, z)
            go.transform.position = CS.UnityEngine.Vector3(x, y, z)
        end,
        SetPosition = function(self, go, x, y, z) go.transform.position = CS.UnityEngine.Vector3(x, y, z) end,
        Destroy = function(self, go) __destroy(go) end,
    },
    Bundle = { Instantiate = function(self, name) return __inst(name) end },
    Json = {
        Encode = function(self, v) return jsonEncode(v) end,
        Decode = function(self, s) return jsonDecode(s) end,
    },
    Multiplayer = emrMp,
    Log = function(self, text) __log(text) end,
    LogWarning = function(self, text) __log("WARN " .. text) end,
    LogError = function(self, text) __log("ERROR " .. text) end,
}

-- ---- the script, in an environment of its own ----------------------------
local env = setmetatable({
    CS = fakeCS, EMRAPI = emr,
    levelData = LEVEL_DATA, levelDataTest = LEVEL_DATA_TEST, levelDataDm = LEVEL_DATA_DM,
    rt_wad = SRC.rt_wad, rt_gfx = SRC.rt_gfx, rt_level = SRC.rt_level, rt_build = SRC.rt_build,
}, { __index = _G })

-- The launcher's choice, when the caller asks for one: "flat" runs the game in
-- 2D mode (the screen quad), anything else leaves it in VR.
-- "vr" is written explicitly when no mode is asked for, so a leftover file
-- beside the app cannot turn a VR run into the 2D screen.
if LAUNCH_MODE ~= nil then _G.DOOM_LAUNCH = { mode = LAUNCH_MODE } else _G.DOOM_LAUNCH = { mode = "vr" } end

local chunk, err = load(SRC.doom.text, "doom", "t", env)
if chunk == nil then return "COMPILE ERROR: " .. tostring(err) end
chunk()

local function upvalue(fn, name)
    local i = 1
    while true do
        local n, v = debug.getupvalue(fn, i)
        if n == nil then return nil end
        if n == name then return v end
        i = i + 1
    end
end

local function step(n)
    for _ = 1, n or 1 do
        clock = clock + 1 / 35
        env.update()
    end
end

local function press(name, frames)
    pad.keys["JoystickButton" .. name] = true
    step(frames or 1)
    pad.keys["JoystickButton" .. name] = nil
    step(1)
end
local function tap(axis, value)
    pad.axes[axis] = value
    step(1)
    pad.axes[axis] = 0
    step(1)
end

local VR = upvalue(env.update, "VR")
local SND = upvalue(env.update, "SND")
-- start() is a thin wrapper now (it logs the body's failure), so the state
-- table lives one level down.
local SET = upvalue(env.start, "SET") or upvalue(upvalue(env.start, "startGame"), "SET")
local function A() press(14) end              -- the iOS layout: A is 14
local function B() press(13) end

local scenario = SCENARIO

-- The mods scenario stacks a test PWAD (a red AQF024 flat) under FREEDOOM1;
-- the flat is picked up by the runtime builder, not by the baker.
if scenario == "mods" then
    SET.mods = { "MODTEST.wad" }
    local labels = VR.modLabels()
    note("mods page: " .. table.concat(labels, " | "))
elseif scenario == "mods2" then
    -- Two layers at once: a sprite and a sound in one, the same flat in the
    -- other and later, so the flat must come from the later file.
    SET.mods = { "MODTEST2.wad", "MODTEST3.wad" }
    local labels = VR.modLabels()
    note("mods2 page: " .. table.concat(labels, " | "))
elseif scenario == "low" or scenario == "medium" then
    -- Configured after start(): start() loads the saved settings first.
end

-- The three detail levels and the automatic pick, checked by the numbers the
-- setting turns into (texture cap, far plane, screen size).
if scenario == "quality" then
    local function snap(tag)
        VR.applyQuality()
        local far = "none"
        pcall(function()
            local cam = CS.UnityEngine.Camera.main
            if cam ~= nil and not cam:Equals(nil) then
                far = string.format("%.0f", cam.farClipPlane)
            end
        end)
        note(string.format("quality %s: detail=%s maxTex=%d far=%.0f screen=%d camFar=%s",
            tag, tostring(VR.detail), VR.maxTex, VR.farClip, VR.screenMax, far))
    end
    for _, lvl in ipairs({ "low", "medium", "high", "auto" }) do
        SET.gfx = lvl
        snap(lvl)
    end
    return table.concat(out, "\n")
end

-- Loads whatever is waiting, then walks the player forward for two seconds and
-- reports where it started and where it got to.
local function walkAndShot()
    step(2)
    if __shot then __shot("start") end

    local world = upvalue(env.onDestroy, "world")
    local player = world and world.transform:Find("Player")
    if player == nil then return end
    local p0 = player.localPosition
    pad.axes.Vertical = 1
    step(70)
    pad.axes.Vertical = 0
    local p1 = player.localPosition
    note(string.format("walked: (%.2f, %.2f, %.2f) -> (%.2f, %.2f, %.2f)", p0.x, p0.y, p0.z, p1.x, p1.y, p1.z))
    if __shot then __shot("walked") end
end

-- How square a sprite is to the eye: 1 means its front points at the player,
-- 0 means it is edge-on. Items and monsters both have to read near 1.
local function billboardInfo()
    local runTic = upvalue(env.update, "runTic")
    local mon = runTic and upvalue(runTic, "MON")
    local checkItems = runTic and upvalue(runTic, "checkItems")
    local items = checkItems and upvalue(checkItems, "items")
    local world = upvalue(env.onDestroy, "world")
    local player = world and world.transform:Find("Player")
    if player == nil then return "no player" end
    local eye = player.position + CS.UnityEngine.Vector3(0.0, 1.6, 0.0)

    local function dot(tf)
        local d = eye - tf.position
        d.y = 0.0
        local f = tf.forward
        f.y = 0.0
        if d.magnitude < 0.0001 or f.magnitude < 0.0001 then return -1.0 end
        return CS.UnityEngine.Vector3.Dot(f.normalized, d.normalized)
    end

    local itemDot = -2.0
    if items ~= nil then
        for _, it in ipairs(items) do
            if not it.taken then itemDot = dot(it.tf) break end
        end
    end
    local monDot = -2.0
    if mon ~= nil and mon.list[1] ~= nil then monDot = dot(mon.list[1].tf) end
    return string.format("item=%.3f monster=%.3f", itemDot, monDot)
end

-- Where every monster actually stands: compared with its THINGS entry (x, y)
-- and with the physics floor under it. A monster that reads as "in the wrong
-- place" is usually off in height, not in the room.
local function placementInfo()
    local runTic = upvalue(env.update, "runTic")
    local mon = runTic and upvalue(runTic, "MON")
    local level = upvalue(env.onDestroy, "level")
    local SCALE = upvalue(runTic, "SCALE")
    if mon == nil or level == nil or SCALE == nil then return "no MON/level" end
    local xz, yOff, noFloor = 0, 0, 0
    local samples = {}
    for _, m in ipairs(mon.list) do
        local d = m.def or {}
        local lp = m.tf.localPosition
        local wx = (d.x or 0) * SCALE
        local wz = (d.y or 0) * SCALE
        if math.sqrt((lp.x - wx) * (lp.x - wx) + (lp.z - wz) * (lp.z - wz)) > 0.5 then
            xz = xz + 1
        end
        local fy = mon.floorAt(m, m.tf.position.x, m.tf.position.z)
        if fy == nil then
            noFloor = noFloor + 1
        elseif math.abs(fy - m.tf.position.y) > 0.3 then
            yOff = yOff + 1
            if #samples < 4 then
                samples[#samples + 1] = string.format("%s %.0f,%.0f body %.2f floor %.2f",
                    tostring(d.obj), d.x or 0, d.y or 0, m.tf.position.y, fy)
            end
        end
    end
    return string.format("%d monsters, xz-off=%d y-off=%d no-floor=%d [%s]",
        #mon.list, xz, yOff, noFloor, table.concat(samples, "; "))
end

-- Bodies in walls: for every monster, the nearest level surface within its
-- radius (16-ray fan at a low and a mid height) and any wall/step collider
-- its own capsule overlaps. Spawns on a sector boundary and chase-to-wall
-- both showed up here before the radius-aware blocked test and the spawn
-- depenetration existed.
local function wallInfo(tag)
    local runTic = upvalue(env.update, "runTic")
    local mon = runTic and upvalue(runTic, "MON")
    if mon == nil then return "no MON" end
    local V3 = CS.UnityEngine.Vector3
    local Phys = CS.UnityEngine.Physics
    local bad = {}
    for _, m in ipairs(mon.list) do
        local p, minD = m.tf.position, 1e9
        for _, hy in ipairs({ 0.15, m.height * 0.5 }) do
            local from = V3(p.x, p.y + hy, p.z)
            for k = 0, 15 do
                local a = k * math.pi / 8
                local hits = Phys.RaycastAll(from, V3(math.cos(a), 0, math.sin(a)), m.radius + 0.5)
                for i = 0, hits.Length - 1 do
                    local c = hits[i].collider
                    if tostring(c:GetType().Name) ~= "CapsuleCollider" and hits[i].distance < minD then
                        minD = hits[i].distance
                    end
                end
            end
        end
        local lo = math.max(p.y + m.radius * 0.98 + 0.02, p.y + m.height * 0.1)
        local hi = p.y + m.height - m.radius * 0.98
        if hi < lo then hi = lo end
        local ov = Phys.OverlapCapsule(V3(p.x, lo, p.z), V3(p.x, hi, p.z), m.radius * 0.98)
        local inside = 0
        for i = 0, ov.Length - 1 do
            if tostring(ov[i]:GetType().Name) ~= "CapsuleCollider" then inside = inside + 1 end
        end
        if inside > 0 or minD < m.radius + 0.17 then
            bad[#bad + 1] = string.format("%s %s minWall=%.2f rad=%.2f overlap=%d",
                tostring(m.def and m.def.obj), tostring(m.def and m.def.sprite), minD, m.radius, inside)
        end
    end
    return string.format("%s violators=%d [%s]", tag or "wall", #bad, table.concat(bad, "; "))
end

env.start()
step(2)
if scenario == "low" or scenario == "medium" then
    -- The chosen profile on the real E1M1: start() has just read the saved
    -- settings, and the level is built later.
    SET.gfx = scenario
    VR.applyQuality()
end
note("started; menu open=" .. tostring(VR.menu:IsOpen()) .. " selected=" .. VR.menu:Selected() .. " count=" .. VR.menu:Count())
note("music at the main menu=" .. tostring(SND.wantMusic))

-- The gamepad notice stands in front of the title page; any button dismisses it.
if VR.menu:IsWarning() then
    note("gamepad notice: count=" .. VR.menu:Count() .. " open=" .. tostring(VR.menu:IsOpen()) ..
         " lang=" .. tostring(SET.lang))
    local card = VR.menuGo ~= nil and VR.menuGo.transform:Find("Panel/Notice")
    note("notice card=" ..
         tostring(card ~= nil and not card:Equals(nil) and card.gameObject.activeSelf) ..
         " font=" .. VR.menu:FontInfo())
    note("notice options would read: " .. table.concat(SET.labels(), " | "))
    if __shot then __shot("notice") end
    -- The same card in English, which is set in the WAD's own font.
    SET.lang = "en"
    VR.menu:OpenWarning()
    step(2)
    if __shot then __shot("notice_en") end
    SET.lang = "ru"
    VR.menu:OpenWarning()
    step(2)
    A()
    note("after notice: warning=" .. tostring(VR.menu:IsWarning()) ..
         " count=" .. VR.menu:Count() .. " open=" .. tostring(VR.menu:IsOpen()))
    local gone = VR.menuGo ~= nil and VR.menuGo.transform:Find("Panel/Notice")
    note("notice card after A=" ..
         tostring(gone ~= nil and not gone:Equals(nil) and gone.gameObject.activeSelf))
else
    note("gamepad notice: not shown")
end
if __shot then __shot("main_ru") end

-- The language row is on the main page itself (row 4, between MODS and READ
-- THIS!), so the switch is found without opening the settings. In English the
-- page is set in the WAD's own font, in Russian in the typeface.
note("main menu rows=" .. VR.menu:Count() .. " font=" .. VR.menu:FontInfo())
for _ = 1, 4 do tap("Vertical", -1) end
note("language row=" .. VR.menu:Selected() ..
     " label='" .. tostring(VR.menu:Label(VR.menu:Selected())) .. "'")
A()
note("language switched: lang=" .. tostring(SET.lang) ..
     " label='" .. tostring(VR.menu:Label(VR.menu:Selected())) ..
     "' font=" .. VR.menu:FontInfo() .. " rows=" .. VR.menu:Count())
if __shot then __shot("main_en") end
A()
note("language restored: lang=" .. tostring(SET.lang) ..
     " label='" .. tostring(VR.menu:Label(VR.menu:Selected())) .. "'")
for _ = 1, 4 do tap("Vertical", 1) end
note("back on row=" .. VR.menu:Selected())

local function worldInfo()
    local world = upvalue(env.onDestroy, "world")
    if world == nil then return "no world" end
    local n = 0
    for _ in ipairs({}) do end
    return world.name .. " children=" .. world.transform.childCount
end

if scenario == "open" or scenario == "custom" or scenario == "freedoom" or scenario == "freedoom2"
   or scenario == "mods" or scenario == "mods2" or scenario == "low" or scenario == "medium" then
    -- Main: New Game, Options, Custom WAD, Read This!, Quit.
    tap("Vertical", -1)                       -- OPTIONS
    note("selected after one down=" .. VR.menu:Selected())
    tap("Vertical", -1)                       -- CUSTOM WAD
    note("selected after two downs=" .. VR.menu:Selected())
    A()
    local list = VR.wadList
    local names = {}
    for i, w in ipairs(list or {}) do names[i] = w.label end
    note("wad list: " .. table.concat(names, ", ") .. " | menu count=" .. VR.menu:Count())
    if __shot then __shot("wads") end

    if scenario ~= "open" then
        local want = (scenario == "custom") and "DOOMTEST" or
                     (scenario == "freedoom2" and "FREEDOOM2" or "FREEDOOM1")
        local index
        for i, w in ipairs(list) do if w.label == want then index = i - 1 end end
        if index == nil then return table.concat(out, "\n") .. "\nWAD NOT FOUND: " .. want end
        for _ = 1, index do tap("Vertical", -1) end
        note("chosen " .. want .. " selected=" .. VR.menu:Selected())
        A()
        local maps = VR.cur and VR.cur.maps or {}
        note("maps: " .. #maps .. " first=" .. tostring(maps[1]))
        if __shot then
            for _ = 1, 9 do tap("Vertical", -1) end      -- far enough down to scroll the list
            __shot("maps")
            for _ = 1, 9 do tap("Vertical", 1) end
        end
        A()                                   -- first map
        note("closing after choosing a map: " .. tostring(VR.closing ~= nil))
        step(16)
        note("after loading: " .. worldInfo())
        local level = upvalue(env.onDestroy, "level")
        if level ~= nil then
            -- Drop templates ride in LEVEL.things too; the map's own count is
            -- what the bake report calls things.
            local realThings = 0
            for _, t in ipairs(level.things) do if not t.dropOnly then realThings = realThings + 1 end end
            note("level: movers=" .. #level.movers .. " lines=" .. #level.lines .. " things=" .. realThings ..
                 " damage=" .. #level.damage .. " switches=" .. #level.switches)
        end
        note("menu open after load=" .. tostring(VR.menu:IsOpen()))
        note("music for the player's map=" .. tostring(SND.wantMusic) ..
             " track=" .. tostring(SND.wantTrack) .. " playing=" .. tostring(SND.track or SND.midiKey))
        if SND.midiKey ~= nil and SND.source ~= nil then
            -- A runtime-rendered track is finished on the main thread, and the
            -- harness has no Unity Update, so finish it here.
            local clock = os.clock()
            local clip = nil
            for _ = 1, 300 do
                CS.DoomEtmr.Runtime.DoomMusicPlayer.Pump(SND.source)
                clip = SND.source.clip
                if clip ~= nil and not clip:Equals(nil) then break end
                CS.System.Threading.Thread.Sleep(30)
            end
            note(string.format("midi lump=%s clip=%s at %.1f s playing=%s",
                tostring(SND.midiKey), tostring(clip ~= nil and clip.length),
                os.clock() - clock, tostring(SND.source.isPlaying)))
        end
        walkAndShot()
        note("billboards: " .. billboardInfo())

        if scenario == "low" or scenario == "medium" then
            local ctx = VR.buildCtx
            local maxW, maxH, n = 0, 0, 0
            for _, tex in pairs(ctx ~= nil and ctx.textures or {}) do
                n = n + 1
                if tex.width > maxW then maxW = tex.width end
                if tex.height > maxH then maxH = tex.height end
            end
            note(string.format("%s: cap=%d far=%.0f textures=%d largest=%dx%d",
                scenario, VR.maxTex, VR.farClip, n, maxW, maxH))
        end

        if scenario == "mods" or scenario == "mods2" then
            -- A mod's flat (and, for the two-layer file, its sprite and sound)
            -- must reach the runtime builder: the textures it made are read
            -- back by pixel.
            local ctx = VR.buildCtx
            local textures = ctx ~= nil and ctx.textures or {}
            local nTex, redTex, redKey = 0, 0, ""
            local function pixel(key)
                local tex = textures[key]
                if tex == nil then return "none" end
                local ok, c = pcall(function() return tex:GetPixel(32, 32) end)
                if not ok or c == nil then return "unreadable" end
                return string.format("%.2f,%.2f,%.2f", c.r, c.g, c.b)
            end
            for key, tex in pairs(textures) do
                nTex = nTex + 1
                local ok, c = pcall(function() return tex:GetPixel(32, 32) end)
                if ok and c ~= nil and c.r > 0.8 and c.g < 0.3 and c.b < 0.3 then
                    redTex = redTex + 1
                    if key < redKey or redKey == "" then redKey = key end
                end
            end
            if scenario == "mods" then
                note(string.format("mods: level red textures %d of %d first=%s",
                    redTex, nTex, redKey))
            else
                local path = SND.override and SND.override["dspistol"] or nil
                SND.play("dspistol")
                local used = 0
                for _, p in ipairs(audioPaths) do
                    if p:find("doom_mods", 1, true) ~= nil then used = used + 1 end
                end
                note(string.format("mods2: flat %s sprite %s sound=%s played=%d",
                    pixel("F:AQF024"), pixel("S:TROOA1"),
                    path ~= nil and "custom" or "none", used))
            end
        end

        -- Monsters: the runtime builder spawns them from the same THINGS pass.
        local mon = upvalue(upvalue(env.update, "runTic") or env.update, "MON")
        if mon ~= nil then
            note("monsters in the level=" .. #mon.list)
            local sargs = 0
            for _, m in ipairs(mon.list) do
                if m.def.sprite == "SARG" then sargs = sargs + 1 end
            end
            note("demons in the level=" .. sargs)
            -- The runtime builder has to keep the same hidden drop templates the
            -- bake does, or the shotgun guy falls back to a clip on this path.
            local takeCheck = upvalue(upvalue(env.update, "runTic") or env.update, "checkItems")
            local itemsTbl = takeCheck and upvalue(takeCheck, "items")
            if itemsTbl ~= nil then
                note(string.format("drop templates: clip=%s shotgun=%s chaingun=%s",
                    tostring(itemsTbl.templates["clip"] ~= nil),
                    tostring(itemsTbl.templates["shotgun"] ~= nil),
                    tostring(itemsTbl.templates["chaingun"] ~= nil)))
            end
            note("placement: " .. placementInfo())
note(wallInfo("walls"))
            local awake, attack = 0, 0
            for _, m in ipairs(mon.list) do
                if m.awake then awake = awake + 1 end
                if m.mode == "attack" then attack = attack + 1 end
            end
            note("awake after walking=" .. awake .. " attacking=" .. attack)

            -- Take the nearest monster and drop it four metres in front of the
            -- player, then let it run: it must turn, close the gap, attack and
            -- finally die when shot hard enough.
            local worldGo = upvalue(env.onDestroy, "world")
            local player = worldGo ~= nil and worldGo.transform:Find("Player") or nil
            local first, best = nil, nil
            if player ~= nil then
                for _, m in ipairs(mon.list) do
                    if not (m.dead or m.dying) then
                        local d = (m.tf.position - player.position).magnitude
                        if best == nil or d < best then first, best = m, d end
                    end
                end
            end
            if first ~= nil then
                note(string.format("nearest monster %s at %.2f m", first.def.sprite, best))
                local start = first.tf.localPosition
                note(string.format("nearest monster: hp=%d mode=%s frames=%d",
                    first.health, first.mode, #first.def.frames))

                local worldTf = first.tf.parent
                local function snapToFloor(m)
                    local p = m.tf.position
                    local f = mon.floorAt(m, p.x, p.z)
                    if f ~= nil then m.tf.position = CS.UnityEngine.Vector3(p.x, f, p.z) end
                end
                local at = worldTf:InverseTransformPoint(player.position)
                first.tf.localPosition = CS.UnityEngine.Vector3(at.x + 4.0, at.y, at.z)
                snapToFloor(first)
                start = first.tf.localPosition
                local d0 = (first.tf.position - player.position).magnitude
                note(string.format("teleported to (%.2f, %.2f, %.2f) dist=%.2f blocked=%s",
                    start.x, start.y, start.z, d0, tostring(mon.blocked(first, 0.25, 0.0))))
                mon.wake(first)

                -- Walk pace: Doom spends the thing's `speed` once per walk
                -- state (four tics), so 8 units is 2.2 m/s, not 8.75 m/s. Put
                -- it twelve metres out, hold its fire and time one second.
                local at3 = worldTf:InverseTransformPoint(player.position)
                first.tf.localPosition = CS.UnityEngine.Vector3(at3.x + 12.0, at3.y, at3.z)
                snapToFloor(first)
                first.mode, first.anim, first.cooldown = "chase", nil, 999
                local s0 = (first.tf.position - player.position).magnitude
                local p0 = first.tf.localPosition
                local trace = {}
                for k = 1, 35 do
                    step(1)
                    if k <= 5 then
                        local q = first.tf.localPosition
                        trace[#trace + 1] = string.format("%.3f",
                            math.sqrt((q.x - p0.x) * (q.x - p0.x) + (q.z - p0.z) * (q.z - p0.z)))
                    end
                end
                local s1 = (first.tf.position - player.position).magnitude
                local p1 = first.tf.localPosition
                local moved = math.sqrt((p1.x - p0.x) * (p1.x - p0.x) + (p1.z - p0.z) * (p1.z - p0.z))
                note("walk trace (flat local): " .. table.concat(trace, " "))
                note(string.format("walk speed: %.2f -> %.2f m in 1 s = %.2f m/s (flat %.2f)",
                    s0, s1, s0 - s1, moved))

                -- The body must stand on the level floor, not float where it was
                -- put: walking off a ledge or a lift has to follow the ground.
                local mp = first.tf.position
                local floorY = mon.floorAt(first, mp.x, mp.z)
                note(string.format("floor: body y=%.2f floor=%s", first.tf.position.y,
                    floorY ~= nil and string.format("%.2f", floorY) or "none"))

                first.cooldown = 0
                first.tf.localPosition = CS.UnityEngine.Vector3(at3.x + 4.0, at3.y, at3.z)
                snapToFloor(first)

                -- Auto-aim: a shot a few degrees off the crosshair is pulled onto
                -- the body; one well outside the six-degree cone is not.
                local eye2 = player.position + CS.UnityEngine.Vector3(0.0, 1.2, 0.0)
                local centre = first.tf.position + CS.UnityEngine.Vector3(0.0, first.height * 0.5, 0.0)
                local side = CS.UnityEngine.Vector3(0.0, 0.0, 1.0)
                local function aimAt(off)
                    local aim = centre + side * off
                    local d = aim - eye2
                    return mon.aimAssist(eye2, d.normalized) == first
                end
                note(string.format("auto-aim: 0.3 m off=%s, 2.0 m off=%s",
                    tostring(aimAt(0.3)), tostring(aimAt(2.0))))

                local sawAttack = false
                for _ = 1, 105 do
                    step(1)
                    if first.mode == "attack" then sawAttack = true end
                end
                local d1 = (first.tf.position - player.position).magnitude

                -- The walk can take a lift or a stair, leaving the monster on
                -- the floor above; put it level with the player again before
                -- testing the shot, or the ray legitimately goes over its head.
                local at2 = worldTf:InverseTransformPoint(player.position)
                first.tf.localPosition = CS.UnityEngine.Vector3(at2.x + 4.0, at2.y, at2.z)
                snapToFloor(first)

                -- The shot path: a ray from the player's eye must find it.
                local eye = player.position + CS.UnityEngine.Vector3(0.0, 1.2, 0.0)
                local target = first.tf.position + CS.UnityEngine.Vector3(0.0, 0.9, 0.0)
                local delta = target - eye
                local hit = nil
                if delta.magnitude > 0.0001 then
                    hit = mon.ray(eye, delta.normalized, 100.0)
                end
                note("ray from player to monster hit=" ..
                    tostring(hit ~= nil and hit.mon.def.sprite or "none") ..
                    (hit ~= nil and string.format(" t=%.2f of %.2f", hit.t, delta.magnitude) or ""))

                note(string.format("monster after 3 s: dist %.2f -> %.2f mode=%s attack=%s anim=%s",
                    d0, d1, first.mode, tostring(sawAttack),
                    first.anim ~= nil and first.anim.list[1] or "none"))
                -- Reach: a monster with a clear line still does no harm from
                -- beyond its reach, and close shots land. The sight cache is
                -- pinned so only the distance decides, not a wall in between.
                -- Each hit costs one hp, so the health lost over 30 shots is
                -- the number of hits: a stable accuracy reading at two ranges.
                local dmg = upvalue(upvalue(env.update, "runTic"), "takeDamage")
                local lvl = upvalue(upvalue(env.update, "runTic"), "leveltime")
                local healthNow = function() return upvalue(dmg, "health") or 0 end
                local hit0 = first.stats.hit
                first.stats.hit = 1
                local function volley(atDist, tries)
                    local a = worldTf:InverseTransformPoint(player.position)
                    first.tf.localPosition = CS.UnityEngine.Vector3(a.x + atDist, a.y, a.z)
                    local before = healthNow()
                    for _ = 1, tries do
                        first.losTic, first.los = lvl, true
                        mon.strike(first)
                    end
                    return before - healthNow()
                end
                note(string.format("reach: 5 m %d/30 hits, 10 m %d/30, 22 m %d/30",
                    volley(5.0, 30), volley(10.0, 30), volley(22.0, 30)))
                first.stats.hit = hit0

                -- Fire rate: count the rising edges of the attack state over
                -- 20 s with a clear line at 4 m. Every monster's hit points are
                -- zeroed so no stray shot can kill the player while the probe
                -- runs; the animation and cooldown are untouched. Doom's cycle
                -- is attack frames x 5 tics + cooldown.
                local runTic = upvalue(env.update, "runTic")
                -- `mon.stats` is one shared table per monster type, so save it
                -- once per table, not per body, or the restore would write the
                -- zeroes back over the originals.
                local savedStats = {}
                for _, mm in ipairs(mon.list) do
                    if savedStats[mm.stats] == nil then
                        savedStats[mm.stats] = { hit = mm.stats.hit, missileHit = mm.stats.missileHit }
                    end
                    mm.stats.hit, mm.stats.missileHit = 0, 0
                end
                local at = worldTf:InverseTransformPoint(player.position)
                first.tf.localPosition = CS.UnityEngine.Vector3(at.x + 4.0, at.y, at.z)
                first.awake, first.dead, first.dying = true, false, false
                first.mode, first.cooldown = "chase", 0
                local attacks, wasAttacking = 0, false
                for _ = 1, 700 do
                    first.losTic, first.los = upvalue(runTic, "leveltime"), true
                    step(1)
                    local now = first.mode == "attack"
                    if now and not wasAttacking then attacks = attacks + 1 end
                    wasAttacking = now
                end
                for st, v in pairs(savedStats) do st.hit, st.missileHit = v.hit, v.missileHit end
                note(string.format("fire rate: %d attacks in 20 s (%.2f s apart)",
                    attacks, attacks > 1 and 20.0 / attacks or 0))

                -- Hurt it hard enough to die, then let the death frames run.
                mon.hurt(first, 999)
                step(60)
                note(string.format("monster after 999 damage: hp=%d dead=%s mode=%s",
                    first.health, tostring(first.dead), first.mode))
                for _, mm in ipairs(mon.list) do
                    if mm.def.sprite == "SPOS" then
                        note(string.format("shotgun guy death frames: %d, last=%s",
                            #mm.death, tostring(mm.death[#mm.death])))
                        break
                    end
                end
            end
        end

        -- The exit goes to the next map of the same WAD.
        VR.finishLevel()
        note("intermission: [" .. table.concat(VR.levelStats(), " | ") .. "]")
        VR.nextLevel()
        step(16)
        note("next map: " .. tostring(VR.curMap) ..
             " level=" .. tostring(upvalue(env.update, "levelIndex")))

        -- Sight at spawn: in the original the monsters of a fresh map stand
        -- until the player steps into their line or shoots. Count how many
        -- wake on their own and what their ray actually meets.
        local mon2 = upvalue(upvalue(env.update, "runTic") or env.update, "MON")
        local world2 = upvalue(env.onDestroy, "world")
        local player2 = world2 ~= nil and world2.transform:Find("Player") or nil
        if mon2 ~= nil and player2 ~= nil then
            local awake, seen, near = 0, 0, 0
            local samples = {}
            for _, m in ipairs(mon2.list) do
                if m.awake then awake = awake + 1 end
                local d = (player2.position - m.tf.position).magnitude
                if d < m.stats.sight then
                    near = near + 1
                    local eye = m.tf.position + CS.UnityEngine.Vector3(0.0, m.height * 0.85, 0.0)
                    local to = player2.position + CS.UnityEngine.Vector3(0.0, 0.9, 0.0)
                    local delta = to - eye
                    local hits = CS.UnityEngine.Physics.RaycastAll(eye, delta.normalized,
                        math.max(0.2, delta.magnitude - 0.9))
                    if hits.Length == 0 then seen = seen + 1 end
                    if #samples < 6 then
                        local firstHit = hits.Length > 0 and hits[0].collider.gameObject.name or "none"
                        samples[#samples + 1] = string.format("%s d=%.1f hits=%d %s at %.0f,%.0f",
                            tostring(m.def.sprite), d, hits.Length, firstHit,
                            (m.def.x or 0), (m.def.y or 0))
                    end
                end
            end
            note(string.format("E1M2 spawn: awake=%d/%d near=%d clear=%d [%s]",
                awake, #mon2.list, near, seen, table.concat(samples, "; ")))
            -- A shot is heard even without a line: the neighbours wake at once.
            mon2.noise(player2.position.x, player2.position.z, mon2.NOISE_RADIUS)
            local heard = 0
            for _, m in ipairs(mon2.list) do if m.awake then heard = heard + 1 end end
            note("E1M2 noise: awake " .. awake .. " -> " .. heard)
        end

        -- A save of a WAD map comes back on the same map: the level is rebuilt
        -- from the WAD, the state from the file.
        local SAVE = VR.save
        note("wad save: write=" .. tostring(SAVE.write(2)) ..
             " map=" .. tostring(VR.curMap))
        local d = SAVE.read(2)
        local okLoad = SAVE.restore(d)
        step(16)
        note("wad load: ok=" .. tostring(okLoad) ..
             " map=" .. tostring(VR.curMap) ..
             " level=" .. tostring(upvalue(env.update, "levelIndex")))
    end
elseif scenario == "death" then
    -- The fall, the death screen and the full rebuild are checked by numbers:
    -- health to zero, the view offsets move, and the level comes back with the
    -- player at its spawn.
    A()                                       -- New Game
    A()                                       -- first map
    step(16)
    local runTic = upvalue(env.update, "runTic")
    local takeDamage = upvalue(runTic, "takeDamage")
    local health = takeDamage and upvalue(takeDamage, "health")
    local levelIndex = upvalue(env.update, "levelIndex")
    if takeDamage == nil then return "death test: takeDamage not found" end
    local world = upvalue(env.onDestroy, "world")
    local player = world and world.transform:Find("Player")
    local spawn = player and player.localPosition
    note(string.format("before death: health=%s level=%s pos=(%.2f, %.2f, %.2f)",
        tostring(health), tostring(levelIndex), spawn.x, spawn.y, spawn.z))
    takeDamage(500)
    note("death active=" .. tostring(VR.death ~= nil and VR.death.active) ..
         " phase=" .. tostring(VR.death and VR.death.phase) ..
         " health=" .. tostring(upvalue(takeDamage, "health")))
    step(45)
    note(string.format("after fall: phase=%s drop=%.2f roll=%.1f paused=%s menu=%s",
        tostring(VR.death and VR.death.phase), VR.viewDrop or 0.0, VR.viewRoll or 0.0,
        tostring(upvalue(env.update, "paused")), tostring(VR.menu:IsOpen())))
    press(6)                                  -- any button ends the death screen
    step(30)
    world = upvalue(env.onDestroy, "world")
    player = world and world.transform:Find("Player")
    local back = player and player.localPosition
    note(string.format("after rebuild: death=%s health=%s level=%s menu=%s pos=(%.2f, %.2f, %.2f) fadeGo=%s",
        tostring(VR.death), tostring(upvalue(takeDamage, "health")), tostring(levelIndex), tostring(VR.menu:IsOpen()),
        back.x, back.y, back.z, tostring(VR.fadeGo ~= nil)))
    note(string.format("back at spawn=%s intro=%s",
        tostring(math.abs(back.x - spawn.x) < 0.05 and math.abs(back.z - spawn.z) < 0.05),
        tostring(VR.intro)))
    if __shot then __shot("death") end

elseif scenario == "door" then
    -- A door that closes on the player must reverse, not pin the capsule or
    -- shove it through the floor. The door is opened by hand, the player is
    -- put in the doorway, and the plane's height is watched through a close.
    A()                                       -- New Game
    A()                                       -- first map
    step(16)
    local runTic = upvalue(env.update, "runTic")
    local updateTasks = upvalue(runTic, "updateTasks")
    local tryUse = upvalue(runTic, "tryUse")
    local fireLine = tryUse and upvalue(tryUse, "fireLine")
    local playerTf = upvalue(env.update, "playerTf")
    local controller = upvalue(runTic, "controller")
    local ccHalfHeight = upvalue(runTic, "ccHalfHeight")
    local SCALE = upvalue(runTic, "SCALE")
    local level = upvalue(env.update, "level")
    local takeDamage = upvalue(runTic, "takeDamage")
    local movers = updateTasks and upvalue(updateTasks, "movers")
    local mv = movers and movers.C10
    if fireLine == nil or mv == nil or level == nil then
        return "door test: missing fireLine, mover or level"
    end

    -- The doorway is in the open; monsters that wake up while the player stands
    -- there for ten seconds would kill him, which is not what this test is
    -- about. Take them out of the run first.
    local MON = upvalue(runTic, "MON")
    if MON ~= nil then
        for i = 1, #MON.list do
            local m = MON.list[i]
            m.dead, m.awake = true, false
            if m.tf ~= nil then m.tf.gameObject:SetActive(false) end
        end
    end

    local lineIndex
    for i = 1, #level.lines do
        if level.lines[i].line == 55 then lineIndex = i end
    end
    if lineIndex == nil then return "door test: line 55 not found" end
    local floor = level.lines[lineIndex].t[1].ret

    local cx = (mv.x1 + mv.x2) * 0.5
    local cz = (mv.y1 + mv.y2) * 0.5
    local feetY = floor * SCALE
    local head = (feetY + ccHalfHeight * 2.0) / SCALE
    note(string.format("door C10 at (%d, %d) floor=%d head=%.1f open=%.1f",
        cx, cz, floor, head, mv.height))

    fireLine(lineIndex)
    step(75)
    note(string.format("opened: height=%.1f", mv.height))

    local health0 = upvalue(takeDamage, "health")
    local minH, maxH, reversed = 1e9, -1e9, false
    local last = mv.height
    for _ = 1, 260 do
        -- The player is held in the doorway across the whole wait and close.
        if controller ~= nil then controller.enabled = false end
        playerTf.localPosition = CS.UnityEngine.Vector3(cx * SCALE, feetY + ccHalfHeight, cz * SCALE)
        pcall(function() CS.UnityEngine.Physics.SyncTransforms() end)
        if controller ~= nil then controller.enabled = true end
        step(1)
        if mv.height < minH then minH = mv.height end
        if mv.height > maxH then maxH = mv.height end
        if mv.height > last + 0.5 then reversed = true end
        last = mv.height
    end

    note(string.format("closing: min=%.1f max=%.1f reversed=%s head=%.1f health=%s",
        minH, maxH, tostring(reversed), head, tostring(upvalue(takeDamage, "health"))))
    note("door never entered the player=" .. tostring(minH >= head - 2.0))
    note("player health unchanged=" .. tostring(upvalue(takeDamage, "health") == health0))

elseif scenario == "combat" then
    -- Shooting, weapon switching, auto-aim and ammo, all on the shipped E1M1.
    -- One monster is put in front of the eye and kept there (mode "attack"
    -- skips the walk, a long cooldown skips its shot), so every number below
    -- is about the player's weapon, not about the monster wandering off.
    A()                                       -- New Game
    A()                                       -- first map
    step(24)

    local runTic = upvalue(env.update, "runTic")
    local MON = runTic and upvalue(runTic, "MON")
    local fireWeapon = runTic and upvalue(runTic, "fireWeapon")
    local selectWeapon = upvalue(env.update, "selectWeapon")
    if MON == nil or fireWeapon == nil or selectWeapon == nil then
        return "combat test: missing MON/fireWeapon/selectWeapon"
    end
    local ammo = upvalue(fireWeapon, "ammo")
    local weapons = upvalue(selectWeapon, "weapons")
    local say = upvalue(fireWeapon, "say")
    local dmg = upvalue(runTic, "takeDamage")
    local healthNow = function() return dmg and upvalue(dmg, "health") or 0 end
    -- Heal / clear death state between probes: imp balls and demon bites
    -- accumulate, and a dead player picks nothing up (the chainsaw probe
    -- then reports taken=false for a reason that is not the pickup code).
    local function setVar(fn, name, value)
        if fn == nil or debug.setupvalue == nil then return false end
        local i = 1
        while true do
            local n = debug.getupvalue(fn, i)
            if n == nil then return false end
            if n == name then debug.setupvalue(fn, i, value) return true end
            i = i + 1
        end
    end
    local function healPlayer()
        setVar(dmg, "health", 100)
        setVar(runTic, "respawnTic", 0)
        setVar(env.update, "paused", false)
        local vrShade = upvalue(env.update, "VR")
        if vrShade ~= nil then vrShade.death = nil end
    end

    local world = upvalue(env.onDestroy, "world")
    local controller = upvalue(runTic, "controller")
    local player = world and world.transform:Find("Player")
    local head = CS.UnityEngine.Camera.main
    if player == nil or head == nil or ammo == nil or weapons == nil then
        return "combat test: no player, head or ammo"
    end
    local headTf = head.transform
    local Physics = CS.UnityEngine.Physics
    local Vector3 = CS.UnityEngine.Vector3

    -- A death that slips past a heal rebuilds the level (any fresh fire press
    -- restarts it), leaving world/player/headTf stale. Re-fetch them from the
    -- live world before a probe leans on them.
    local function refreshPlayer()
        local wNow = upvalue(env.onDestroy, "world")
        if wNow ~= nil and not wNow:Equals(nil) then
            world = wNow
            local pNow = world.transform:Find("Player")
            if pNow ~= nil then player = pNow end
        end
        local camNow = CS.UnityEngine.Camera.main
        if camNow ~= nil then head, headTf = camNow, camNow.transform end
    end

    weapons[2], weapons[3], weapons[4], weapons[5] = true, true, true, true
    ammo.bullets, ammo.shells, ammo.rockets = 200, 50, 10

    -- VR.place pins the player's eye at the world origin every frame, so the
    -- harness head has to sit there too: that is where shots start.
    local function eyePoint()
        headTf.position = player.position + Vector3(0.0, 1.2, 0.0)
        return headTf.position
    end

    local function aimAt(point)
        local d = point - headTf.position
        if d.magnitude > 0.0001 then
            headTf.rotation = CS.UnityEngine.Quaternion.LookRotation(
                d.normalized, Vector3.up)
        end
    end

    local probe = nil
    for _, m in ipairs(MON.list) do
        if not (m.dead or m.dying) and not m.stats.barrel then probe = m break end
    end
    if probe == nil then return table.concat(out, "\n") .. "\ncombat: no monsters" end

    local function clearLine(from, point, mon)
        local d = point - from
        local len = d.magnitude
        if len < 0.2 then return true end
        local hits = Physics.RaycastAll(from, d / len, len - 0.05)
        for i = 0, hits.Length - 1 do
            local h = hits[i]
            if h.collider ~= controller and
               (mon == nil or h.collider.gameObject ~= mon.go) then
                return false
            end
        end
        return true
    end

    -- A place `dist` away with floor under it and a clear line from the eye,
    -- both to the body and to the crosshair point beside it. E1M1's spawn room
    -- is narrow, so the direction is searched instead of assumed.
    local function findSpot(dist, lateral)
        local eye = eyePoint()
        for i = 0, 31 do
            local a = i * math.pi / 16
            local dx, dz = math.cos(a), math.sin(a)
            local px = eye.x + dx * dist - dz * lateral
            local pz = eye.z + dz * dist + dx * lateral
            probe.tf.position = Vector3(px, player.position.y, pz)
            local floor = MON.floorAt(probe, px, pz)
            if floor ~= nil then
                local centre = Vector3(px, floor + probe.height * 0.5, pz)
                local aimPoint = Vector3(eye.x + dx * dist, centre.y, eye.z + dz * dist)
                if clearLine(eye, centre, probe) and clearLine(eye, aimPoint, probe) then
                    return dx, dz, floor, centre, aimPoint
                end
            end
        end
        return nil
    end

    local function placeMonster(dist, lateral)
        local dx, dz, floor, centre, aimPoint = findSpot(dist, lateral)
        if dx == nil then return nil end
        local eye = eyePoint()
        probe.tf.position = Vector3(eye.x + dx * dist - dz * lateral, floor,
                                    eye.z + dz * dist + dx * lateral)
        probe.health = 1000
        probe.awake, probe.dying, probe.dead = true, false, false
        probe.mode, probe.cooldown, probe.losTic = "attack", 999, -100
        probe.anim = nil
        probe.tf.gameObject:SetActive(true)
        return probe, centre, aimPoint
    end

    -- Fires the button, lets the tic clock run, and returns the last sound the
    -- shot asked for (the weapon report) so a missing sound is visible.
    local function fire(tics)
        local before = #audioPaths
        press(15, 2)                 -- BTN_FIRE on the iOS layout of the harness
        step(tics or 12)
        return #audioPaths > before and audioPaths[#audioPaths] or "none"
    end

    selectWeapon(2)
    step(24)

    -- Pistol straight ahead: 8 damage, one bullet, dspistol.
    local m, centre, aimPoint = placeMonster(4.0, 0.0)
    if m == nil then return table.concat(out, "\n") .. "\ncombat: no open 4 m" end
    aimAt(centre)
    local hp0, b0 = m.health, ammo.bullets
    local snd = fire(12)
    note(string.format("pistol: dmg=%d bullets %d->%d sound=%s weapon=%s",
        hp0 - m.health, b0, ammo.bullets, snd,
        tostring(upvalue(fireWeapon, "currentWeapon"))))

    -- Auto-aim: 0.75 m off at 8 m (5.4 degrees) is outside the body but inside
    -- the six-degree cone, so the shot is pulled in; 2.0 m off (14 degrees) is
    -- not. Both are aimed at the same point ahead, not at the monster.
    m, centre, aimPoint = placeMonster(8.0, 0.75)
    if m ~= nil then
        aimAt(aimPoint)
        hp0 = m.health
        fire(12)
        note(string.format("auto-aim 0.75 m off at 8 m: dmg=%d (expect 8)",
            hp0 - m.health))
    else
        note("auto-aim 0.75 m: no open 8 m spot")
    end

    m, centre, aimPoint = placeMonster(8.0, 2.0)
    if m ~= nil then
        aimAt(aimPoint)
        hp0 = m.health
        fire(12)
        note(string.format("auto-aim 2.0 m off at 8 m: dmg=%d (expect 0)",
            hp0 - m.health))
    else
        note("auto-aim 2.0 m: no open 8 m spot")
    end

    -- Vertical pull: the body is lifted 1.8 m off the floor but the view stays
    -- level, aimed at the empty point the body used to occupy. The old single
    -- 3D six-degree cone rejected this; yaw-only cone + slope must take it.
    m, centre, aimPoint = placeMonster(8.0, 0.0)
    if m ~= nil then
        m.tf.position = m.tf.position + Vector3(0.0, 1.8, 0.0)
        m.awake = false               -- keep it from falling back during the shot
        aimAt(aimPoint)               -- level, not at the lifted body
        hp0 = m.health
        fire(12)
        note(string.format("auto-aim 1.8 m up at 8 m: dmg=%d (expect 8)",
            hp0 - m.health))
    else
        note("auto-aim 1.8 m up: no open 8 m spot")
    end

    -- Shotgun: one shell, seven pellets, dsshotgn.
    selectWeapon(3)
    step(40)
    m, centre = placeMonster(4.0, 0.0)
    aimAt(centre)
    local sh0, hp1 = ammo.shells, m.health
    snd = fire(34)
    note(string.format("shotgun: dmg=%d shells %d->%d sound=%s weapon=%s",
        hp1 - m.health, sh0, ammo.shells, snd,
        tostring(upvalue(fireWeapon, "currentWeapon"))))

    -- Chaingun: one bullet, 8 damage, dspistol.
    selectWeapon(4)
    step(40)
    m, centre = placeMonster(4.0, 0.0)
    aimAt(centre)
    local b1, hp2 = ammo.bullets, m.health
    snd = fire(6)
    note(string.format("chaingun: dmg=%d bullets %d->%d sound=%s",
        hp2 - m.health, b1, ammo.bullets, snd))

    -- Rocket: one shell of ammo, 110 damage on the monster, dsrlaunc.
    selectWeapon(5)
    step(40)
    m, centre = placeMonster(5.0, 0.0)
    aimAt(centre)
    local r0, hp3 = ammo.rockets, m.health
    snd = fire(30)
    note(string.format("rocket: dmg=%d rockets %d->%d sound=%s",
        hp3 - m.health, r0, ammo.rockets, snd))

    -- Empty gun: P_CheckAmmo switches away in the same tic (chaingun is out
    -- on bullets=0, so shotgun is next on the ladder); shells untouched.
    selectWeapon(2)
    step(40)
    ammo.bullets = 0
    ammo.shells = 12
    press(15, 2)
    step(2)
    local msg = say and upvalue(say, "message") or nil
    note(string.format("auto-switch attempt: switchTo=%s bullets=%d shells=%d msg=%s (expect 3, 0, 12)",
        tostring(upvalue(selectWeapon, "switchTo")), ammo.bullets, ammo.shells, tostring(msg)))
    step(40)
    note(string.format("auto-switch done: current=%s shells=%d (expect 3, 12)",
        tostring(upvalue(fireWeapon, "currentWeapon")), ammo.shells))
    -- Everything spent but the chainsaw owned: saw comes before the launcher.
    ammo.shells = 0
    weapons[8] = true
    selectWeapon(2)
    step(40)
    press(15, 2)
    step(40)
    note(string.format("auto-switch to saw: current=%s (expect 8)",
        tostring(upvalue(fireWeapon, "currentWeapon"))))
    -- And with nothing at all left it lands on the fists and stays there.
    weapons[8] = nil
    ammo.rockets = 0
    selectWeapon(2)
    step(40)
    press(15, 2)
    step(40)
    note(string.format("auto-switch to fists: current=%s (expect 1)",
        tostring(upvalue(fireWeapon, "currentWeapon"))))

    -- Fists: slot 1, no ammo, a 1.8 m reach, dspunch, 2..20 damage; a berserk
    -- pack sets health to 100, gives the fists and tenfolds the punch.
    local checkItems = upvalue(runTic, "checkItems")
    local takeItem = checkItems and upvalue(checkItems, "takeItem")
    weapons[1] = true
    selectWeapon(1)
    step(40)
    m, centre = placeMonster(1.5, 0.0)
    if m ~= nil then
        aimAt(centre)
        hp0 = m.health
        snd = fire(12)
        note(string.format("fists: dmg=%d weapon=%s sound=%s", hp0 - m.health,
            tostring(upvalue(fireWeapon, "currentWeapon")), snd))
    else
        note("fists: no open 1.5 m spot")
    end
    if takeItem ~= nil then
        local ok = takeItem({ name = "berserk", kind = "health" })
        note(string.format("berserk: taken=%s health=%s fists=%s flag=%s",
            tostring(ok), tostring(healthNow()), tostring(weapons[1]),
            tostring(upvalue(fireWeapon, "berserk"))))
        step(2)
        local VRs = upvalue(env.update, "VR")
        selectWeapon(2)
        step(20)
        note(string.format(
            "berserk lock: weapon=%s tint=(%.2f,%.2f,%.2f a=%.2f) (expect 1, red, a>0.15)",
            tostring(upvalue(fireWeapon, "currentWeapon")),
            VRs.tintR or -1.0, VRs.tintG or -1.0, VRs.tintB or -1.0, VRs.tintA or -1.0))
        -- The minute runs out: flag drops, the red screen clears, and the
        -- pack can be taken again (probed by rewinding its deadline).
        local VRy = upvalue(env.update, "VR")
        if VRy ~= nil then VRy.berserkUntil = -1 end
        step(2)
        local VRx = VRy
        note(string.format("berserk expiry: flag=%s tintA=%.2f (expect false, 0.00)",
            tostring(upvalue(fireWeapon, "berserk")), VRx.tintA or -1.0))
        takeItem({ name = "berserk", kind = "health" })
        step(2)
        m, centre = placeMonster(1.5, 0.0)
        if m ~= nil then
            aimAt(centre)
            hp0 = m.health
            fire(12)
            note(string.format("berserk fists: dmg=%d (expect 20..200)",
                hp0 - m.health))
        end
    else
        note("berserk: takeItem not found")
    end

    -- Chainsaw: slot 8, no ammo, the same 1.8 m reach, dssawhit. The berserk
    -- orb now locks the gun to the fists for the rest of the run (a user
    -- requirement), so clear the flag first: the saw must not tenfold anyway,
    -- and selectWeapon(8) would be refused while it is on.
    setVar(fireWeapon, "berserk", false)
    weapons[8] = true
    selectWeapon(8)
    step(40)
    do
        local VRs = upvalue(env.update, "VR")
        note(string.format("berserk tint after fade: a=%.2f (expect 0)",
            VRs.tintA or -1.0))
    end
    m, centre = placeMonster(1.5, 0.0)
    if m ~= nil then
        aimAt(centre)
        local sawHp, sawBullets = m.health, ammo.bullets
        snd = fire(12)
        note(string.format("chainsaw: dmg=%d weapon=%s sound=%s bullets %d->%d (expect 2..20, dssawhit, no spend)",
            sawHp - m.health, tostring(upvalue(fireWeapon, "currentWeapon")), snd,
            sawBullets, ammo.bullets))
    else
        note("chainsaw: no open 1.5 m spot")
    end

    -- Chainsaw stun: holding the saw on a monster must not lock it out of
    -- ever attacking. Ten seconds of saw at arm's length: count the tics it
    -- spends in attack and in pain, and what the player took for it.
    if m ~= nil and not m.dead then
        healPlayer()
        m.mode, m.cooldown, m.awake, m.reaction = "chase", 0, true, 0
        aimAt(centre)
        local sndStun0 = #audioPaths
        local ph0, lostTotal = healthNow(), 0
        local atkTics, painTics = 0, 0
        pad.keys["JoystickButton15"] = true
        for k = 1, 350 do
            if k % 35 == 0 then
                -- Stay alive for the whole sample (a death rebuilds the
                -- level and every stale transform with it).
                lostTotal = lostTotal + (ph0 - healthNow())
                healPlayer()
                ph0 = healthNow()
                local c = m.tf.position
                aimAt(Vector3(c.x, c.y + m.height * 0.5, c.z))
            end
            step(1)
            if m.dead or m.dying then break end
            if m.mode == "attack" then atkTics = atkTics + 1 end
            if m.mode == "pain" then painTics = painTics + 1 end
        end
        pad.keys["JoystickButton15"] = nil
        lostTotal = lostTotal + (ph0 - healthNow())
        local gunShots = 0
        for i = sndStun0 + 1, #audioPaths do
            if audioPaths[i]:find("dspistol") or audioPaths[i]:find("dsshotgn") then gunShots = gunShots + 1 end
        end
        note(string.format("saw stun 10s (%s): attackTics=%d painTics=%d playerLost=%d gunShots=%d monDead=%s hp=%d (expect attacks>0)",
            tostring(m.def.sprite), atkTics, painTics, lostTotal, gunShots, tostring(m.dead or m.dying), m.health))
        -- Same, but a trooper walks in from 8 m under the held saw (the
        -- stand-distance / cooldown path, not a frozen dummy at arm's length).
        -- The demon used here before froze against yard scenery on the way in:
        -- at radius 0.94 m the fit test honestly refuses those destinations.
        healPlayer()
        refreshPlayer()
        local walker = nil
        for _, mm in ipairs(MON.list) do
            if not (mm.dead or mm.dying) and mm.def.sprite == "POSS" then walker = mm break end
        end
        local keepP = probe
        probe = walker
        placeMonster(8.0, 0.0)
        probe = keepP
        m = walker
        -- A real spawn is depenetrated out of nearby geometry; a teleport is
        -- not, and the fit test then (correctly) refuses every step.
        MON.depenetrate(m.tf, m.radius, m.height)
        m.mode, m.cooldown, m.awake, m.reaction = "chase", 0, true, 0
        ph0, lostTotal, atkTics, painTics = healthNow(), 0, 0, 0
        pad.keys["JoystickButton15"] = true
        for k = 1, 350 do
            if k % 35 == 0 then
                lostTotal = lostTotal + (ph0 - healthNow())
                healPlayer()
                ph0 = healthNow()
                local c = m.tf.position
                aimAt(Vector3(c.x, c.y + m.height * 0.5, c.z))
            end
            step(1)
            if m.dead or m.dying then break end
            if m.mode == "attack" then atkTics = atkTics + 1 end
            if m.mode == "pain" then painTics = painTics + 1 end
        end
        pad.keys["JoystickButton15"] = nil
        lostTotal = lostTotal + (ph0 - healthNow())
        note(string.format("saw walk-in 10s: attackTics=%d painTics=%d playerLost=%d monDead=%s hp=%d dist=%.2f mode=%s (expect attacks>0)",
            atkTics, painTics, lostTotal, tostring(m.dead or m.dying), m.health,
            (m.tf.position - player.position).magnitude, tostring(m.mode)))
        do
            local toP = player.position - m.tf.position
            local tl = math.sqrt(toP.x * toP.x + toP.z * toP.z)
            local sx, sz = toP.x / tl * 0.06, toP.z / tl * 0.06
            local mp = m.tf.position
            local fl = MON.floorAt(m, mp.x + sx, mp.z + sz)
            local hits = Physics.OverlapCapsule(
                Vector3(mp.x + sx, (fl or mp.y) + m.radius, mp.z + sz),
                Vector3(mp.x + sx, (fl or mp.y) + m.height - m.radius, mp.z + sz), m.radius * 0.98)
            local kinds = {}
            for i = 0, hits.Length - 1 do
                kinds[#kinds + 1] = tostring(hits[i]:GetType().Name) .. "@" .. tostring(hits[i].gameObject.name)
            end
            note(string.format("walk-in diag: tryMove=%s blocked=%s floor=%s overlaps=[%s] monPos=%s",
                tostring(MON.tryMove(m, sx, sz)), tostring(MON.blocked(m, sx, sz)),
                tostring(fl), table.concat(kinds, ", "), tostring(mp)))
        end
    end

    -- Walking into a demon must stop at its body, not lift the player onto
    -- the rounded top of its capsule (the "pinkies are climbable" report).
    -- Face it, hold forward for two seconds, watch the closest gap and rise.
    do
        healPlayer()
        refreshPlayer()
        local demon = nil
        for _, mm in ipairs(MON.list) do
            if not (mm.dead or mm.dying) and mm.def.sprite == "SARG" then demon = mm break end
        end
        if demon ~= nil then
            local keepP3 = probe
            probe = demon
            local placedD = placeMonster(3.0, 0.0)
            probe = keepP3
            if placedD ~= nil then
                demon.mode, demon.cooldown, demon.awake, demon.reaction = "chase", 999, true, 0
                local eye = eyePoint()
                aimAt(Vector3(demon.tf.position.x, eye.y, demon.tf.position.z))
                local y0 = player.localPosition.y
                local p0 = player.localPosition
                local minGap, maxY = 99.0, y0
                -- VR.face turns the body to the tracked head every frame, so
                -- walking is steered by the head quaternion, not by the camera.
                local headYaw = 0.0
                local function setHead(deg)
                    local a = deg * math.pi / 360.0
                    emr.Input.GetHeadRotationY = function() return math.sin(a) end
                    emr.Input.GetHeadRotationW = function() return math.cos(a) end
                end
                pad.axes.Vertical = 1
                for k = 1, 70 do
                    local pl = player.localPosition
                    local dl = demon.tf.localPosition
                    local want = (math.atan2 or math.atan)(dl.x - pl.x, dl.z - pl.z) * 57.2957795
                    local cur = player.localEulerAngles.y
                    local delta = (want - cur + 180.0) % 360.0 - 180.0
                    headYaw = headYaw + delta
                    setHead(headYaw)
                    step(1)
                    pl = player.localPosition
                    local dx = pl.x - demon.tf.localPosition.x
                    local dz = pl.z - demon.tf.localPosition.z
                    local gap = math.sqrt(dx * dx + dz * dz) - demon.radius
                    if gap < minGap then minGap = gap end
                    if pl.y > maxY then maxY = pl.y end
                end
                pad.axes.Vertical = 0
                setHead(0.0)
                local plEnd = player.localPosition
                local dEnd = demon.tf.localPosition
                note(string.format(
                    "walk into demon: minGap=%.2f rise=%.2f from=(%.2f,%.2f) to=(%.2f,%.2f) demon=(%.2f,%.2f) (expect minGap>=0.3, rise<0.3)",
                    minGap, maxY - y0, p0.x, p0.z, plEnd.x, plEnd.z, dEnd.x, dEnd.z))
            else
                note("walk into demon: no open 3 m spot")
            end
        else
            note("walk into demon: no demon")
        end
    end

    -- Hitscan monsters fire on ENTERING attack, with their gun sound
    -- (A_PosAttack): a trooper at 4 m must produce a pistol sound within
    -- a couple of seconds without the player firing anything.
    do
        healPlayer()
        refreshPlayer()
        local trooper = nil
        for _, mm in ipairs(MON.list) do
            if not (mm.dead or mm.dying) and mm.def.sprite == "POSS" then trooper = mm break end
        end
        if trooper ~= nil then
            local keepP2 = probe
            probe = trooper
            local placedT = placeMonster(4.0, 0.0)
            probe = keepP2
            if placedT ~= nil then
                trooper.mode, trooper.cooldown, trooper.awake, trooper.reaction = "chase", 0, true, 0
                local gs0 = #audioPaths
                for k = 1, 70 do
                    step(1)
                    if trooper.mode == "attack" then break end
                end
                local shots = 0
                for i = gs0 + 1, #audioPaths do
                    if audioPaths[i]:find("dspistol") then shots = shots + 1 end
                end
                note(string.format("trooper strike: mode=%s pistolSounds=%d (expect attack, >=1)",
                    tostring(trooper.mode), shots))
            else
                note("trooper strike: no open 4 m spot")
            end
        end
    end

    healPlayer()
    refreshPlayer()

    -- Imp fireball: an imp 8 m away throws one. The prefab has to exist (the
    -- shot is drawn), the launch uses dsfirsht, and the ball takes 12 hp off
    -- the player. Every other monster is muted for the probe so only this
    -- fireball is measured; the player does not move.
    local imp = nil
    for _, mm in ipairs(MON.list) do
        if not (mm.dead or mm.dying) and mm.def.sprite == "TROO" then imp = mm break end
    end
    if imp ~= nil then
        local savedStats = {}
        for i, mm in ipairs(MON.list) do
            savedStats[i] = mm.stats
            if mm ~= imp then
                local muted = {}
                for k, v in pairs(mm.stats) do muted[k] = v end
                muted.hit, muted.missileHit, muted.missile = 0, 0, nil
                mm.stats = muted
            end
        end
        local impStats = {}
        for k, v in pairs(imp.stats) do impStats[k] = v end
        impStats.hit, impStats.missileHit = 9, 12
        imp.stats = impStats

        local keep = probe
        probe = imp
        local im = placeMonster(8.0, 0.0)
        probe = keep
        if im ~= nil then
            im.mode, im.cooldown, im.awake = "chase", 0, true
            local h0, snd0 = healthNow(), #audioPaths
            -- Trajectory probe: the ball used to aim 0.9 m over the player's
            -- capsule centre (already 0.875 m over the floor), so it climbed
            -- over the head while the hit sphere shared the same wrong point.
            local live = upvalue(MON.fireball, "missiles")
            local ballDirY, ballY0, ballMaxY = nil, nil, nil
            for _ = 1, 140 do
                im.losTic, im.los = upvalue(runTic, "leveltime"), true
                step(1)
                if live ~= nil and #live > 0 then
                    local m = live[1]
                    if ballDirY == nil then ballDirY, ballY0 = m.dir.y, m.pos.y end
                    ballMaxY = math.max(ballMaxY or m.pos.y, m.pos.y)
                end
            end
            if ballDirY ~= nil then
                note(string.format("imp ball trajectory: dir.y=%+.4f y %.3f->%.3f (expect dir.y<0, no climb)",
                    ballDirY, ballY0, ballMaxY))
            else
                note("imp ball trajectory: no ball seen")
            end
            local lost, heard = h0 - healthNow(), false
            for k = snd0 + 1, #audioPaths do
                local p = audioPaths[k]
                if p:find("dsfirsht") or p:find("dsfirxpl") then heard = true end
            end
            note(string.format("imp fireball at 8 m: player lost %d hp, sound=%s (expect 12+)",
                lost, tostring(heard)))
        else
            note("imp fireball: no open 8 m spot")
        end

        for i, mm in ipairs(MON.list) do mm.stats = savedStats[i] end
    else
        note("imp fireball: no imp in the level")
    end

    healPlayer()
    refreshPlayer()

    -- Firing frames, sampled every tic from the shot itself (press() would
    -- eat e0-e2): the run-length list must cover the whole refire, with no
    -- early idle. Pistol: _1@0 _2@3 _3@6 idle@10, flash to e7. Shotgun: pump
    -- out and back (_1 _2 _3 _2 _1) to e26, idle at 26 of 32 refire.
    selectWeapon(2)
    step(40)
    ammo.bullets = 50
    local VR = upvalue(env.update, "VR")
    local hud = VR and VR.hud
    local showQuad = hud and hud.SetWeaponFrame and upvalue(hud.SetWeaponFrame, "show")
    local shown = showQuad and upvalue(showQuad, "shown")
    if shown ~= nil then
        local function frameName()
            local q = shown.weapon
            return q ~= nil and tostring(q.name) or "none"
        end
        local function flashName()
            local q = shown.flash
            return q ~= nil and tostring(q.name) or "-"
        end
        local function shotSeq(label)
            pad.keys["JoystickButton15"] = true
            step(1)                    -- the shot tic: e=0 already on screen
            pad.keys["JoystickButton15"] = nil
            local lastW, lastF, runsW, runsF = nil, nil, {}, {}
            for e = 0, 33 do
                local wN, fN = frameName(), flashName()
                if wN ~= lastW then runsW[#runsW + 1] = wN .. "@" .. e lastW = wN end
                if fN ~= lastF then runsF[#runsF + 1] = fN .. "@" .. e lastF = fN end
                step(1)
            end
            note(label .. " frames: " .. table.concat(runsW, " ") ..
                 " | flash: " .. table.concat(runsF, " "))
        end
        shotSeq("pistol")
        selectWeapon(3)
        step(40)
        ammo.shells = 50
        shotSeq("shotgun")
        -- Chainsaw: attack is A/B held 4 tics each (frames _1/_2), a whiff
        -- roars dssawful rather than the hit sound; at rest it alternates
        -- the C/D poses (Weapon8 / Weapon8_3).
        weapons[8] = true
        selectWeapon(8)
        step(40)
        local saw0 = #audioPaths
        pad.keys["JoystickButton15"] = true
        local lastS, runsS = nil, {}
        for e = 0, 23 do
            local wN = frameName()
            if wN ~= lastS then runsS[#runsS + 1] = wN .. "@" .. e lastS = wN end
            step(1)
        end
        pad.keys["JoystickButton15"] = nil
        local sawful, sawhit = 0, 0
        for i = saw0 + 1, #audioPaths do
            if audioPaths[i]:find("dssawful") then sawful = sawful + 1 end
            if audioPaths[i]:find("dssawhit") then sawhit = sawhit + 1 end
        end
        step(20)
        note(string.format("chainsaw held: %s | sawful=%d sawhit=%d",
            table.concat(runsS, " "), sawful, sawhit))
        note(string.format("chainsaw rest frame: %s (expect Weapon8 or Weapon8_3)", frameName()))
    else
        note("weapon frames: HUD not available")
    end

    -- Drop: a former human leaves a clip where it falls. Count the pickups,
    -- kill one, step onto the spot, and check the ammo went up by a clip.
    local poss = nil
    for _, mm in ipairs(MON.list) do
        if not (mm.dead or mm.dying) and mm.def.sprite == "POSS" then poss = mm break end
    end
    if poss ~= nil then
        local checkItems = upvalue(runTic, "checkItems")
        local items = checkItems and upvalue(checkItems, "items")
        local before = items and #items or -1
        healPlayer()
        refreshPlayer()
        ammo.bullets = 40
        MON.hurt(poss, 10000)
        step(80)
        local grew = items and #items or -1
        local name = "none"
        if items ~= nil then
            for i = #items, 1, -1 do
                if not items[i].taken and items[i].def.name == "clip" then
                    name = items[i].def.name
                    -- The harness keeps the player where it is and brings the
                    -- drop over: the movement code owns the player transform.
                    local lp = player.localPosition
                    items[i].tf.localPosition = Vector3(lp.x, lp.y - 0.85, lp.z)
                    break
                end
            end
        end
        step(6)
        note(string.format("drop: items %d->%d (%s), bullets=40->%d (expect 45 = dropped half-clip)",
            before, grew, name, ammo.bullets))
    else
        note("drop: no former human in the level")
    end

    -- Shotgun guy: the map has no shotgun on the floor at this skill, so the
    -- drop can only work through the hidden template the bake now keeps. The
    -- body must leave a shotgun, not fall back to a clip.
    local spos = nil
    for _, mm in ipairs(MON.list) do
        if not (mm.dead or mm.dying) and mm.def.sprite == "SPOS" then spos = mm break end
    end
    if spos ~= nil then
        local takeCheck = upvalue(runTic, "checkItems")
        local drops = takeCheck and upvalue(takeCheck, "items")
        if drops ~= nil then
            local before = #drops
            MON.hurt(spos, 10000)
            step(80)
            local name = "none"
            for i = #drops, 1, -1 do
                if not drops[i].taken and drops[i].drop then name = drops[i].def.name break end
            end
            note(string.format("shotgun drop: items %d->%d (%s), template=%s (expect shotgun)",
                before, #drops, name, tostring(drops.templates["shotgun"] ~= nil)))
            -- Already owning the shotgun does not make its drop untakeable:
            -- the ammo bonus is the pickup (dropped = half the placed shells).
            healPlayer()
            refreshPlayer()
            weapons[3] = true
            ammo.shells = 10
            selectWeapon(4)
            step(40)
            local snd0 = #audioPaths
            for i = #drops, 1, -1 do
                if not drops[i].taken and drops[i].drop and drops[i].def.name == "shotgun" then
                    local lp = player.localPosition
                    drops[i].tf.localPosition = Vector3(lp.x, lp.y - 0.85, lp.z)
                    step(6)
                    local wpn = false
                    for k = snd0 + 1, #audioPaths do
                        if audioPaths[k]:find("dswpnup") then wpn = true end
                    end
                    note(string.format("owned shotgun drop: shells 10->%d (expect 14) taken=%s active=%s wpnup=%s current=%s switchTo=%s (expect 4, 0)",
                        ammo.shells, tostring(drops[i].taken),
                        tostring(drops[i].tf.gameObject.activeSelf), tostring(wpn),
                        tostring(upvalue(fireWeapon, "currentWeapon")),
                        tostring(upvalue(selectWeapon, "switchTo"))))
                    break
                end
            end
        end
    else
        note("shotgun drop: no shotgun guy in the level")
    end

    -- Demon: type 3002 is the pinky, which only bites. It has to spawn with the
    -- SARG sprite (it used to be mapped to the chaingunner and quietly dropped
    -- from the level), and its bite takes 12 hp at arm's length.
    healPlayer()
    local sarg = nil
    for _, mm in ipairs(MON.list) do
        if not (mm.dead or mm.dying) and mm.def.sprite == "SARG" then sarg = mm break end
    end
    if sarg ~= nil then
        -- Keep every other monster quiet so only this bite is measured.
        local saved = {}
        for i, mm in ipairs(MON.list) do
            saved[i] = mm.stats
            if mm ~= sarg then
                local muted = {}
                for k, v in pairs(mm.stats) do muted[k] = v end
                muted.hit, muted.missileHit, muted.missile = 0, 0, nil
                mm.stats = muted
            end
        end
        local keep = probe
        probe = sarg
        local dm = placeMonster(1.5, 0.0)
        probe = keep
        if dm ~= nil then
            dm.mode, dm.cooldown, dm.awake = "chase", 0, true
            local h0 = healthNow()
            for _ = 1, 60 do
                dm.losTic, dm.los = upvalue(runTic, "leveltime"), true
                step(1)
            end
            note(string.format("demon bite at 1.5 m: player lost %d hp (expect 12+)",
                h0 - healthNow()))
        else
            note("demon: no open 1.5 m spot")
        end
        for i, mm in ipairs(MON.list) do mm.stats = saved[i] end
    else
        note("demon: no SARG in the level")
    end

    -- Line of sight through a fellow monster: bodies do not block sight in
    -- the original, so a hunter with a blocker on the ray still sees the
    -- player (and wakes, facing him).
    local losHunter, losBlocker = nil, nil
    for _, mm in ipairs(MON.list) do
        if not (mm.dead or mm.dying) and not mm.stats.barrel then
            if losHunter == nil then losHunter = mm
            elseif losBlocker == nil and mm ~= losHunter then losBlocker = mm end
        end
    end
    if losHunter ~= nil and losBlocker ~= nil then
        healPlayer()
        local keepProbe = probe
        probe = losHunter
        local placed = placeMonster(4.0, 0.0)
        probe = keepProbe
        if placed ~= nil then
            local mid = (player.position + losHunter.tf.position) * 0.5
            losBlocker.tf.position = Vector3(mid.x, losHunter.tf.position.y, mid.z)
            local bf = MON.floorAt(losBlocker, mid.x, mid.z)
            if bf ~= nil then losBlocker.tf.position = Vector3(mid.x, bf, mid.z) end
            losBlocker.awake, losBlocker.mode, losBlocker.cooldown = true, "attack", 999
            local wTf = losHunter.tf.parent
            local pp = wTf:InverseTransformPoint(player.position)
            local mp = losHunter.tf.localPosition
            losHunter.angle = (math.atan2 or math.atan)(pp.z - mp.z, pp.x - mp.x) * 57.2957795
            losHunter.awake, losHunter.mode, losHunter.losTic = false, "idle", -100
            local seenNow = MON.sees(losHunter)
            step(35)
            note(string.format("los through monster: sees=%s awake=%s (expect true, true)",
                tostring(seenNow), tostring(losHunter.awake)))
        else
            note("los through monster: no open 4 m spot")
        end
    end

    -- Shot through a CLOSE wall: a trooper just behind a thin wall slab must
    -- neither see nor hit the player. The old shortened sight ray (dist-0.9)
    -- never reached a wall in the last metre before the player, and the
    -- abstracted strike never checked the wall either.
    do
        healPlayer()
        refreshPlayer()
        local wallTrooper = nil
        for _, mm in ipairs(MON.list) do
            if not (mm.dead or mm.dying) and mm.def.sprite == "POSS" then wallTrooper = mm break end
        end
        if wallTrooper ~= nil then
            local keepP4 = probe
            probe = wallTrooper
            local placedW = placeMonster(4.0, 0.0)
            probe = keepP4
            if placedW ~= nil then
                local mid = (player.position + wallTrooper.tf.position) * 0.5
                local dirTo = player.position - wallTrooper.tf.position
                dirTo.y = 0.0
                local cube = CS.UnityEngine.GameObject.CreatePrimitive(CS.UnityEngine.PrimitiveType.Cube)
                cube.transform.position = Vector3(mid.x, mid.y + 0.5, mid.z)
                cube.transform.rotation = CS.UnityEngine.Quaternion.LookRotation(
                    dirTo.normalized, Vector3.up)
                cube.transform.localScale = Vector3(3.0, 3.0, 0.1)
                Physics.SyncTransforms()
                wallTrooper.awake, wallTrooper.mode, wallTrooper.losTic = true, "chase", -100
                local seenWall = MON.sees(wallTrooper)
                local hBefore = healthNow()
                MON.strike(wallTrooper)
                note(string.format("wall shot: sees=%s hp %s->%s (expect false, equal)",
                    tostring(seenWall), tostring(hBefore), tostring(healthNow())))
                CS.UnityEngine.Object.DestroyImmediate(cube)
                wallTrooper.losTic = -100
                note(string.format("open shot control: sees=%s (expect true)",
                    tostring(MON.sees(wallTrooper))))
            else
                note("wall shot: no open 4 m spot")
            end
        end
    end

    -- Pause freezes the world: with an awake monster at 4 m and the pause
    -- menu open, 70 tics pass with no damage and no mode change.
    do
        healPlayer()
        refreshPlayer()
        local pm = nil
        for _, mm in ipairs(MON.list) do
            if not (mm.dead or mm.dying) and not mm.stats.barrel then pm = mm break end
        end
        if pm ~= nil then
            local keepP3 = probe
            probe = pm
            local placedP = placeMonster(4.0, 0.0)
            probe = keepP3
            if placedP ~= nil then
                pm.mode, pm.cooldown, pm.awake, pm.reaction, pm.losTic = "chase", 0, true, 0, -100
                press(6)                       -- open the pause menu (discovered button)
                local hP, modeP = healthNow(), pm.mode
                step(70)
                note(string.format("pause freeze: hp %s->%s mode %s->%s open=%s (expect equal, equal, true)",
                    tostring(hP), tostring(healthNow()), modeP, tostring(pm.mode),
                    tostring(VR.menu ~= nil and VR.menu:IsOpen())))
                press(6)                       -- close it again
                step(5)
            else
                note("pause freeze: no open 4 m spot")
            end
        end
    end

    -- Chainsaw pickup: E1M1 lays one at (3104, 2160) on this skill, so the item
    -- must be in the level, get taken on contact and land in slot 8. The world
    -- sprite is a prefab child ("T2"), so this covers the Lua side of it.
    local checkSaw = upvalue(runTic, "checkItems")
    local sawItems = checkSaw and upvalue(checkSaw, "items")
    if sawItems ~= nil then
        local saw = nil
        for _, it in ipairs(sawItems) do
            if it.def.name == "chainsaw" then saw = it break end
        end
        if saw == nil then
            note("chainsaw: no item in the level")
        else
            healPlayer()
            weapons[8] = nil
            local lp = player.localPosition
            saw.tf.localPosition = CS.UnityEngine.Vector3(lp.x, lp.y - 0.85, lp.z)
            step(6)
            note(string.format("chainsaw pickup: taken=%s slot8=%s current=%s",
                tostring(saw.taken), tostring(weapons[8]),
                tostring(upvalue(selectWeapon, "currentWeapon"))))
        end
    end

    -- The restart returns the run to the pistol and drops the red screen.
    if takeItem ~= nil then
        takeItem({ name = "berserk", kind = "health" })
        step(2)
        local umi = upvalue(env.update, "updateMenuInput")
        local ms = umi ~= nil and upvalue(umi, "menuSelect") or nil
        local rr = ms ~= nil and upvalue(ms, "restartRun") or nil
        if rr ~= nil then
            rr()
            step(1)
            local VRs = upvalue(env.update, "VR")
            note(string.format("restart: berserk=%s weapon=%s tintA=%.2f health=%s (expect false, 2, 0.00, 100)",
                tostring(upvalue(fireWeapon, "berserk")),
                tostring(upvalue(fireWeapon, "currentWeapon")),
                VRs.tintA or -1.0, tostring(healthNow())))
        else
            note("restart: restartRun not reachable")
        end
    end

    if __shot then __shot("combat") end

elseif scenario == "barrel" then
    -- Explosive barrels, on the shipped E1M1: three pistol shots (20 health,
    -- 8 a bullet) must set one off, the blast must take the barrel standing
    -- 1.5 m away with it, and the original's dsbarexp must be heard. The
    -- player is untouched by the earlier combat numbers, so the run starts
    -- fresh.
    A()
    A()
    step(24)

    local runTic = upvalue(env.update, "runTic")
    local MON = runTic and upvalue(runTic, "MON")
    local fireWeapon = runTic and upvalue(runTic, "fireWeapon")
    if MON == nil or fireWeapon == nil then
        return "barrel test: missing MON/fireWeapon"
    end
    local world = upvalue(env.onDestroy, "world")
    local player = world and world.transform:Find("Player")
    local head = CS.UnityEngine.Camera.main
    if player == nil or head == nil then return "barrel test: no player or head" end
    local headTf = head.transform
    local Vector3 = CS.UnityEngine.Vector3
    local Physics = CS.UnityEngine.Physics
    local controller = upvalue(runTic, "controller")

    local b1, b2 = nil, nil
    for _, m in ipairs(MON.list) do
        if m.stats.barrel and not (m.dead or m.dying) then
            if b1 == nil then b1 = m elseif b2 == nil then b2 = m end
        end
    end
    if b1 == nil or b2 == nil then return "barrel test: fewer than two barrels" end

    local function eyePoint()
        headTf.position = player.position + Vector3(0.0, 1.2, 0.0)
        return headTf.position
    end

    local function aimAt(point)
        local d = point - headTf.position
        if d.magnitude > 0.0001 then
            headTf.rotation = CS.UnityEngine.Quaternion.LookRotation(d.normalized, Vector3.up)
        end
    end

    local function clearLine(from, point, mon)
        local d = point - from
        local len = d.magnitude
        if len < 0.2 then return true end
        local hits = Physics.RaycastAll(from, d / len, len - 0.05)
        for i = 0, hits.Length - 1 do
            local h = hits[i]
            if h.collider ~= controller and
               (mon == nil or h.collider.gameObject ~= mon.go) then
                return false
            end
        end
        return true
    end

    -- A clear 3.8 m spot for a body, the same search the combat test uses.
    local function place(mover, dist, lateral)
        local eye = eyePoint()
        for i = 0, 31 do
            local a = i * math.pi / 16
            local dx, dz = math.cos(a), math.sin(a)
            local px = eye.x + dx * dist - dz * lateral
            local pz = eye.z + dz * dist + dx * lateral
            mover.tf.position = Vector3(px, player.position.y, pz)
            local floor = MON.floorAt(mover, px, pz)
            if floor ~= nil then
                local centre = Vector3(px, floor + mover.height * 0.5, pz)
                if clearLine(eye, centre, mover) then
                    mover.tf.position = Vector3(px, floor, pz)
                    mover.health = 20
                    mover.dying, mover.dead, mover.awake = false, false, false
                    mover.anim, mover.shown = nil, nil
                    mover.tf.gameObject:SetActive(true)
                    return dx, dz, centre
                end
            end
        end
        return nil
    end

    local dx, dz, c1 = place(b1, 3.8, 0.0)
    local _, _, c2 = place(b2, 3.8, 1.5)
    if dx == nil or c2 == nil then return "barrel test: no open 3.8 m spot" end

    local function fire(tics)
        press(15, 2)
        step(tics or 12)
    end

    -- The shot path is the one the pistol uses (MON.ray).
    local eye = eyePoint()
    local hit = MON.ray(eye, (c1 - eye).normalized, 10.0)
    aimAt(c1)
    local aimTf = nil
    local hs = upvalue(fireWeapon, "hitscan")
    if hs ~= nil then aimTf = upvalue(hs, "aimTf") end
    local aimHit = aimTf and MON.ray(aimTf.position, aimTf.forward, 10.0)
    local before = #audioPaths
    aimAt(c1)
    step(4)
    aimAt(c1)
    fire(12)
    local hp1 = b1.health
    fire(12)
    fire(12)
    step(8)
    local heard = false
    for i = before + 1, #audioPaths do
        if audioPaths[i]:find("dsbarexp") then heard = true end
    end

    note(string.format("barrel: ray=%s aimray=%s after one shot=%d dead=%s chain=%s blast=%s hidden=%s/%s",
        tostring(hit ~= nil and hit.mon == b1),
        tostring(aimHit ~= nil and aimHit.mon == b1), hp1,
        tostring(b1.dead), tostring(b2.dead), tostring(heard),
        tostring(b1.go ~= nil and not b1.go.activeSelf),
        tostring(b2.go ~= nil and not b2.go.activeSelf)))
    if __shot then __shot("barrel") end

elseif scenario == "pk3" then
    -- A Doom-format map kept inside a PK3/IPK3 (maps/<NAME>.wad): the list of
    -- custom WADs must show the archive, picking it must list the map, and the
    -- level must build from the WAD unpacked out of it.
    tap("Vertical", -1)                       -- OPTIONS
    tap("Vertical", -1)                       -- CUSTOM WAD
    A()
    local list = VR.wadList
    local index
    for i, w in ipairs(list or {}) do
        if w.pk3 then index = i - 1 break end
    end
    if index == nil then
        note("pk3: no archive in the custom WAD list")
    else
        local label = list[index + 1].label
        note("pk3 list: count=" .. #list .. " picked=" .. label)
        for _ = 1, index do tap("Vertical", -1) end
        A()
        note("pk3 maps: " .. table.concat(VR.cur and VR.cur.maps or {}, ","))
        A()
        step(16)
        local level = upvalue(env.onDestroy, "level")
        note("pk3 world: " .. worldInfo() ..
             " things=" .. tostring(level and #level.things or -1))
        note("pk3 music: track=" .. tostring(SND.wantTrack) ..
             " playing=" .. tostring(SND.track or SND.midiKey))
    end

elseif scenario == "baked" then
    -- Quit on the title page hands control back to the launcher through the
    -- shared callback; the stub here only records the call.
    local quitBack = false
    _G.DOOM_RETURN_TO_LOBBY = function() quitBack = true end
    -- Main page: New Game, Options, Custom WAD, Mods, Language, Multiplayer,
    -- Read This!, Quit -- seven rows down from New Game.
    for _ = 1, 7 do tap("Vertical", -1) end
    note("main quit row=" .. VR.menu:Selected())
    A()
    note("quit called the lobby callback=" .. tostring(quitBack))
    for _ = 1, 7 do tap("Vertical", 1) end
    _G.DOOM_RETURN_TO_LOBBY = nil

    -- The settings page: one row down from New Game. The values come from SET,
    -- so the labels must follow a change on the same frame.
    tap("Vertical", -1)
    A()
    note("options: count=" .. VR.menu:Count() .. " selected=" .. VR.menu:Selected())
    note("options labels: " .. table.concat(SET.labels(), " | "))
    local musicBefore = SET.music
    A()                                       -- MUSIC ON/OFF
    note("music toggled " .. tostring(musicBefore) .. " -> " .. tostring(SET.music))
    A()                                       -- and back
    note("music restored=" .. tostring(SET.music == musicBefore))

    -- The language row: the same font draws both alphabets, so switching only
    -- changes the strings and costs no rebake.
    local langBefore = SET.lang
    for _ = 1, 5 do tap("Vertical", -1) end
    A()
    note("language row: " .. tostring(langBefore) .. " -> " .. tostring(SET.lang) ..
         " labels=" .. table.concat(SET.labels(), " | "))
    A()
    note("language restored=" .. tostring(SET.lang == langBefore))

    -- The MIDI engine row (7): a toggle that must persist and stop the track.
    for _ = 1, 2 do tap("Vertical", -1) end
    A()
    note("midi toggled -> " .. tostring(SET.midi) ..
         " label=" .. tostring(SET.labels()[8]))
    A()
    note("midi restored=" .. tostring(SET.midi == "fm"))
    B()
    note("after options back: open=" .. tostring(VR.menu:IsOpen()) ..
         " selected=" .. VR.menu:Selected())

    -- The shipped level: New Game on the main menu, then the first map of the
    -- baked list (DoomWorld prefab, not a runtime build).
    A()
    note("levels: count=" .. VR.menu:Count() .. " selected=" .. VR.menu:Selected())
    A()
    note("closing: started=" .. tostring(VR.closing ~= nil) ..
         " menu=" .. tostring(VR.menu:IsOpen()))
    step(6)
    note("closing mid: alpha=" .. string.format("%.2f", VR.fadeMat ~= nil and VR.fadeMat.color.a or -1))
    step(12)
    note("after loading: " .. worldInfo())
    note("menu open after load=" .. tostring(VR.menu:IsOpen()))

    -- The chainsaw is a plain pickup in THINGS: it must exist, be switched on
    -- and be painted, otherwise it is in the map but invisible.
    local worldGo = upvalue(env.onDestroy, "world")
    local bakedLevel = upvalue(env.onDestroy, "level")
    if worldGo ~= nil and bakedLevel ~= nil then
        for _, def in ipairs(bakedLevel.things) do
            if def.name == "chainsaw" then
                local tf = worldGo.transform:Find(def.obj)
                if tf == nil then
                    note("chainsaw: object " .. tostring(def.obj) .. " missing")
                else
                    local shown, tex = 0, "none"
                    local rend = tf:GetComponent("MeshRenderer")
                    if rend ~= nil then
                        if rend.gameObject.activeInHierarchy and rend.enabled then shown = 1 end
                        local m = rend.sharedMaterial
                        if m ~= nil and m.mainTexture ~= nil then tex = m.mainTexture.name end
                    end
                    local player = worldGo.transform:Find("Player")
                    local d = player ~= nil and (tf.position - player.position).magnitude or -1
                    local hits = CS.UnityEngine.Physics.RaycastAll(tf.position + CS.UnityEngine.Vector3(0.0, 1.0, 0.0),
                        CS.UnityEngine.Vector3(0.0, -1.0, 0.0), 20.0)
                    local drop, where = -1, "none"
                    for i = 0, hits.Length - 1 do
                        local q = hits[i]
                        if q.collider.gameObject.name:match("^Static") then
                            drop = q.point.y
                            where = q.collider.gameObject.name
                            break
                        end
                    end
                    note(string.format("chainsaw: %s at (%.2f, %.2f, %.2f) shown=%d tex=%s dist=%.1f floor=%.2f (%s)",
                        def.obj, tf.localPosition.x, tf.localPosition.y, tf.localPosition.z, shown, tex, d,
                        drop, where))
                end
                break
            end
        end
    end

    -- The entry fade: it must exist, hang in front of the eye, be on, and fade
    -- out over the first second. The material is written directly, so its own
    -- alpha is the number to read (the platform's SetColor is a no-op here).
    local fade = VR.fadeGo
    if fade == nil then
        note("fade: none")
    else
        local rend = fade:GetComponent("MeshRenderer")
        local mat = rend ~= nil and rend.sharedMaterial or nil
        local col = mat ~= nil and mat.color or nil
        note(string.format("fade: active=%s on=%s parent=%s alpha=%s local=%s scale=(%.2f, %.2f)",
            tostring(fade.activeSelf), tostring(VR.fadeOn),
            tostring(fade.transform.parent ~= nil and fade.transform.parent.name or "none"),
            col ~= nil and string.format("%.2f", col.a) or "?",
            tostring(fade.transform.localPosition),
            fade.transform.localScale.x, fade.transform.localScale.y))
        -- Step the fade itself, so the check does not spend game time.
        VR.updateIntro(0.20)
        local mid = mat ~= nil and mat.color or nil
        note("fade mid: on=" .. tostring(VR.fadeOn) ..
             " alpha=" .. (mid ~= nil and string.format("%.2f", mid.a) or "?"))
        VR.updateIntro(0.20)
        local mid2 = mat ~= nil and mat.color or nil
        note("fade late: on=" .. tostring(VR.fadeOn) ..
             " alpha=" .. (mid2 ~= nil and string.format("%.2f", mid2.a) or "?"))
        VR.updateIntro(0.80)
        local done = mat ~= nil and mat.color or nil
        note("fade done: on=" .. tostring(VR.fadeOn) ..
             " alpha=" .. (done ~= nil and string.format("%.2f", done.a) or "?"))
    end
    note("billboards: " .. billboardInfo())
    note("placement: " .. placementInfo())
note(wallInfo("walls"))
    note("music after choosing a level=" .. tostring(SND.wantMusic) ..
         " track=" .. tostring(SND.wantTrack) .. " playing=" .. tostring(SND.track))

    -- The pause key is not the same number on every pad, so an unused button
    -- has to open the menu. Button 6 is free on the iOS layout. A real finger
    -- holds the key for many frames: the held pause button must not be
    -- learned as confirm (that shut the pause page on its second frame).
    local confirmBefore = upvalue(env.update, "BTN_A")
    press(6, 8)
    local confirmAfter = upvalue(env.update, "BTN_A")
    note("menu after held button 6=" .. tostring(VR.menu:IsOpen()) ..
         " confirm " .. tostring(confirmBefore) .. "->" .. tostring(confirmAfter))
    press(6)
    note("menu after button 6 again=" .. tostring(VR.menu:IsOpen()))

    walkAndShot()

    -- The exit: the intermission lists kills, items and the time, and the way
    -- on is the next shipped level.
    VR.finishLevel()
    note("intermission: menu=" .. tostring(VR.menu:IsOpen()) ..
         " rows=" .. VR.menu:Count() .. " [" .. table.concat(VR.levelStats(), " | ") .. "]")
    VR.nextLevel()
    note("next: closing=" .. tostring(VR.closing ~= nil))
    step(16)
    note("after next: level=" .. tostring(upvalue(env.update, "levelIndex")) ..
         " menu=" .. tostring(VR.menu:IsOpen()))

    -- Saving: a slot file beside the app, restored onto a rebuilt level.
    local SAVE = VR.save
    note("save: write=" .. tostring(SAVE.write(1)) .. " exists=" .. tostring(SAVE.exists(1)))
    local d = SAVE.read(1)
    note("save file: level=" .. tostring(d and d.index) .. " health=" .. tostring(d and d.health) ..
         " weapons=" .. tostring(d and d.weapons))
    local okLoad = SAVE.restore(d)
    note("load: ok=" .. tostring(okLoad) ..
         " health=" .. tostring(upvalue(upvalue(env.update, "runTic"), "health")) ..
         " level=" .. tostring(upvalue(env.update, "levelIndex")))

    -- The pause page carries SAVE GAME and LOAD GAME as rows 4 and 5.
    press(6)
    note("pause rows=" .. VR.menu:Count() .. " open=" .. tostring(VR.menu:IsOpen()))
    for _ = 1, 4 do tap("Vertical", -1) end
    note("save row=" .. VR.menu:Selected())
    A()
    note("save page rows=" .. VR.menu:Count())
    A()                                       -- slot 1
    note("saved: menu=" .. tostring(VR.menu:IsOpen()))

    press(6)
    for _ = 1, 5 do tap("Vertical", -1) end
    note("load row=" .. VR.menu:Selected())
    A()
    note("load page rows=" .. VR.menu:Count())
    A()                                       -- slot 1
    step(16)
    note("loaded: menu=" .. tostring(VR.menu:IsOpen()) ..
         " level=" .. tostring(upvalue(env.update, "levelIndex")))

elseif scenario == "demondoor" then
    -- The demon remembers the last place it saw the player: put it in front of
    -- a closed door with that memory on the far side (the player himself is
    -- far away, out of sight), and it must open the door and cross.
    A()                                       -- New Game
    A()                                       -- first map
    step(24)

    local runTic = upvalue(env.update, "runTic")
    local MON = runTic and upvalue(runTic, "MON")
    local world = upvalue(env.onDestroy, "world")
    local level = upvalue(env.onDestroy, "level")
    local SCALE = runTic and upvalue(runTic, "SCALE")
    local V3 = CS.UnityEngine.Vector3
    local player = world and world.transform:Find("Player")
    local demon = nil
    if MON ~= nil then
        for _, mm in ipairs(MON.list) do
            if not (mm.dead or mm.dying) and mm.def.sprite == "SARG" then demon = mm break end
        end
    end
    if demon == nil or level == nil or player == nil or SCALE == nil then
        return table.concat(out, "\n") .. "\ndemondoor: no demon/level/player"
    end

    local ploc = player.localPosition
    local function floorAtLocal(lx, lz)
        local w = world.transform:TransformPoint(V3(lx, 0.0, lz))
        demon.tf.position = V3(w.x, player.position.y, w.z)
        local f = MON.floorAt(demon, w.x, w.z)
        if f == nil then return nil end
        return V3(w.x, f, w.z)
    end

    local crossed, doorMoved, tries, lastDot = false, false, 0, 0.0
    for _, L in ipairs(level.lines) do
        if crossed or tries >= 6 then break end
        if (L.kind == "doorRaise" or L.kind == "doorOpen") and (L.key or 0) == 0
           and L.t ~= nil and #L.t > 0 then
            local cx, cy = (L.x1 + L.x2) * 0.5, (L.y1 + L.y2) * 0.5
            local sx, sy = L.x2 - L.x1, L.y2 - L.y1
            local sl = math.sqrt(sx * sx + sy * sy)
            if sl > 0.001 then
                local nx, ny = -sy / sl, sx / sl
                local cxm, czm = cx * SCALE, cy * SCALE
                local pd = math.sqrt((cxm - ploc.x) ^ 2 + (czm - ploc.z) ^ 2)
                if pd > 24.0 then
                    for _, sgn in ipairs({ 1, -1 }) do
                        if crossed or tries >= 6 then break end
                        local dxm = (cx - nx * sgn * 80.0) * SCALE
                        local dzm = (cy - ny * sgn * 80.0) * SCALE
                        local txm = (cx + nx * sgn * 64.0) * SCALE
                        local tzm = (cy + ny * sgn * 64.0) * SCALE
                        local at = floorAtLocal(dxm, dzm)
                        local tfloor = at ~= nil and floorAtLocal(txm, tzm) or nil
                        if tfloor ~= nil then
                            tries = tries + 1
                            demon.tf.position = at
                            MON.depenetrate(demon.tf, demon.radius, demon.height)
                            demon.health = 1000
                            demon.awake, demon.dying, demon.dead = true, false, false
                            demon.mode, demon.cooldown, demon.reaction = "chase", 999, 0
                            demon.losTic, demon.los = -100, false
                            demon.anim = nil
                            demon.lastX, demon.lastZ = txm, tzm
                            demon.tf.gameObject:SetActive(true)
                            local doorTf = world.transform:Find(L.t[1].obj)
                            local doorY0 = doorTf ~= nil and doorTf.localPosition.y or 0.0
                            for _ = 1, 400 do
                                step(1)
                                if demon.dead or demon.dying then break end
                                local lp = demon.tf.localPosition
                                lastDot = ((lp.x - cxm) * nx + (lp.z - czm) * ny) * sgn
                                if lastDot > 0.3 then crossed = true end
                                if doorTf ~= nil and
                                   math.abs(doorTf.localPosition.y - doorY0) > 0.01 then
                                    doorMoved = true
                                end
                                if crossed then break end
                            end
                        end
                    end
                end
            end
        end
    end
    note(string.format("demon door: crossed=%s doorMoved=%s tries=%d lastDot=%.2f (expect true true)",
        tostring(crossed), tostring(doorMoved), tries, lastDot))

elseif scenario == "dm" then
    -- Deathmatch over the Photon stub: host a room from the main menu, start
    -- on FreeDM MAP01, a peer poses in front of the eye and takes a pistol
    -- shot, a peer hit event wounds us, a lethal one respawns us, and a peer
    -- death credits the frag.
    local V3 = CS.UnityEngine.Vector3
    for _ = 1, 5 do tap("Vertical", -1) end
    note("dm row=" .. VR.menu:Selected() .. " label='" .. tostring(VR.menu:Label(VR.menu:Selected())) .. "'")
    A()                                        -- MULTIPLAYER page
    note("dm page: count=" .. VR.menu:Count() .. " mode label0='" .. tostring(VR.menu:Label(0)) .. "'")
    A()                                        -- cycle the nickname on row 0
    step(1)
    note("dm nick: label0='" .. tostring(VR.menu:Label(0)) .. "' nick='" ..
         tostring(mpstub.nick) .. "' setNick=" .. tostring(SET.nick))
    tap("Vertical", -1)                        -- HOST GAME row
    A()                                        -- HOST GAME
    step(3)
    note("dm wait: count=" .. VR.menu:Count() .. " label0='" .. tostring(VR.menu:Label(0)) ..
         "' inRoom=" .. tostring(mpstub.inRoom))
    tap("Vertical", -1)                        -- START row
    A()
    step(20)
    local dm = VR.dm
    local world = upvalue(env.onDestroy, "world")
    local player = world and world.transform:Find("Player")
    local level = upvalue(env.onDestroy, "level")
    local runTic = upvalue(env.update, "runTic")
    local dmgFn = runTic and upvalue(runTic, "takeDamage")
    note(string.format("dm started: active=%s actor=%s world=%s starts=%d spawn=(%.2f,%.2f)",
        tostring(dm.active), tostring(dm.myActor), tostring(world and world.name),
        level and level.starts and #level.starts or -1, dm.spawnX or -1, dm.spawnZ or -1))
    if not dm.active or player == nil then
        return table.concat(out, "\n") .. "\ndm: match did not start"
    end
    local healthNow = function() return dmgFn and upvalue(dmgFn, "health") or -1 end
    local ccHalf = upvalue(runTic, "ccHalfHeight") or 0.875
    step(30)                                   -- let the pistol finish rising

    -- The peer stands 2 m ahead in level space, facing the spawn heading.
    local lp = player.localPosition
    local yawRad = player.localEulerAngles.y * math.pi / 180.0
    local fx, fz = math.sin(yawRad), math.cos(yawRad)
    local px, pz = lp.x + fx * 2.0, lp.z + fz * 2.0
    mpInject(2, "dm", { t = "pose", x = px, y = lp.y - ccHalf, z = pz, yaw = 0, hp = 100, w = 2 })
    step(3)
    local pawnGo = dm.pawns[2] ~= nil and dm.pawns[2].go ~= nil
    note("dm peer pawn: spawned=" .. tostring(pawnGo) .. " hp=" .. tostring(dm.pawns[2] and dm.pawns[2].hp))

    -- Aim the harness head at the peer and fire the pistol (button 15).
    local head = CS.UnityEngine.Camera.main
    local headTf = head.transform
    local function aimAtPeer()
        headTf.position = player.position + V3(0.0, 1.2, 0.0)
        local w = world.transform:TransformPoint(V3(px, lp.y - ccHalf + 0.9, pz))
        local d = w - headTf.position
        if d.magnitude > 0.0001 then
            headTf.rotation = CS.UnityEngine.Quaternion.LookRotation(d.normalized, V3.up)
        end
    end
    local sent0 = #mpstub.sent
    aimAtPeer()
    do
        local w = world.transform:TransformPoint(V3(px, lp.y - ccHalf + 0.9, pz))
        local d = w - headTf.position
        local dot = headTf.forward.x * d.normalized.x + headTf.forward.y * d.normalized.y +
                    headTf.forward.z * d.normalized.z
        note(string.format("dm aim diag: dot=%.3f dist=%.2f eye=%s peer=%s",
            dot, d.magnitude, tostring(headTf.position), tostring(w)))
    end
    press(15, 2)
    step(10)
    aimAtPeer()
    local hits, poses = 0, 0
    for i = sent0 + 1, #mpstub.sent do
        local data = jsonDecode(mpstub.sent[i].json)
        if data ~= nil and data.t == "hit" then hits = hits + 1 end
    end
    for i = 1, #mpstub.sent do
        local data = jsonDecode(mpstub.sent[i].json)
        if data ~= nil and data.t == "pose" then poses = poses + 1 end
    end
    note(string.format("dm my shot: pawnHp=%s hitEvents=%d posesSent=%d (expect <100, >=1, >=1)",
        tostring(dm.pawns[2] and dm.pawns[2].hp), hits, poses))

    -- A peer hit wounds us; a lethal one respawns us at a start point.
    local h0 = healthNow()
    mpInject(2, "dm", { t = "hit", v = 1, d = 10, s = 2 })
    step(2)
    note(string.format("dm peer hit me: health %s->%s (expect -10)", tostring(h0), tostring(healthNow())))
    mpInject(2, "dm", { t = "hit", v = 1, d = 500, s = 2 })
    step(90)
    note(string.format("dm death/respawn: health=%s (expect 100)", tostring(healthNow())))

    -- The peer dies to our shot: the frag is credited to actor 1 (us).
    mpInject(2, "dm", { t = "die", v = 2, k = 1 })
    step(2)
    note(string.format("dm frags: mine=%s peerDead=%s (expect 1, true)",
        tostring(dm.frags[1]), tostring(dm.pawns[2] and dm.pawns[2].dead)))

elseif scenario == "hands" then
    -- Hand aim, hand gestures, the weapon in the hand and the crosshair.
    local V3 = CS.UnityEngine.Vector3
    local function resetHands()
        hands.head.x, hands.head.y, hands.head.z = 0.0, 1.6, 0.0
        hands.head.qx, hands.head.qy, hands.head.qz, hands.head.qw = 0.0, 0.0, 0.0, 1.0
        for _, side in ipairs({ "left", "right" }) do
            local h = hands[side]
            h.tracked, h.gesture, h.pinch = false, "", 0.0
            h.x, h.y, h.z = 0.0, 0.0, 0.0
        end
    end
    resetHands()

    -- The ninth option is the aim mode: default hand, takes a toggle.
    note("aim default=" .. tostring(SET.aim) .. " labels=" .. #SET.labels() ..
         " row9='" .. tostring(SET.labels()[9]) .. "'")
    tap("Vertical", -1)                        -- OPTIONS
    A()
    for _ = 1, 8 do tap("Vertical", -1) end
    note("aim row selected=" .. VR.menu:Selected() ..
         " label='" .. tostring(VR.menu:Label(VR.menu:Selected())) .. "'")
    A()
    note("aim toggled -> " .. tostring(SET.aim) ..
         " label='" .. tostring(VR.menu:Label(VR.menu:Selected())) .. "'")
    A()
    note("aim restored -> " .. tostring(SET.aim))
    tap("Vertical", -1)                        -- gestures row (10th setting)
    note("gestures row selected=" .. VR.menu:Selected() ..
         " label='" .. tostring(VR.menu:Label(VR.menu:Selected())) .. "'")
    A()
    note("gestures toggled -> " .. tostring(SET.gestures) ..
         " label='" .. tostring(VR.menu:Label(VR.menu:Selected())) .. "'")
    A()
    note("gestures toggled -> " .. tostring(SET.gestures))
    A()
    note("gestures restored -> " .. tostring(SET.gestures))
    B()                                        -- options -> main
    step(1)
    local at = VR.menu:Selected()
    for _ = 1, at do tap("Vertical", 1) end
    note("after options: menu=" .. tostring(VR.menu:IsOpen()) ..
         " selected=" .. tostring(VR.menu:Selected()))
    A()                                        -- New Game
    A()                                        -- first map
    step(24)

    local world = upvalue(env.onDestroy, "world")
    local player = world and world.transform:Find("Player")
    local runTic = upvalue(env.update, "runTic")
    local MON = runTic and upvalue(runTic, "MON")
    local fireWeapon = runTic and upvalue(runTic, "fireWeapon")
    local selectWeapon = upvalue(env.update, "selectWeapon")
    if world == nil or player == nil or MON == nil or fireWeapon == nil or selectWeapon == nil then
        return table.concat(out, "\n") .. "\nhands: missing world/player/MON/fireWeapon"
    end
    local ammo = upvalue(fireWeapon, "ammo")
    local weapons = upvalue(selectWeapon, "weapons")
    local function weaponNow() return upvalue(fireWeapon, "currentWeapon") end
    local function hudPlane() return CS.UnityEngine.Shader.GetGlobalVector("_HudClipPlane") end
    weapons[2], weapons[3] = true, true
    ammo.bullets = 50
    selectWeapon(2)
    step(30)
    note("in game: menu=" .. tostring(VR.menu:IsOpen()) ..
         " paused=" .. tostring(upvalue(env.update, "paused")) ..
         " weapon=" .. tostring(weaponNow()) .. " flat=" .. tostring(VR.flat))

    -- Without a tracked hand the gun lies on the HUD and the reticle sits in
    -- the middle of the view.
    step(2)
    local wTf, cross = VR.weaponsTf, VR.crossGo
    local d = VR.k.hudDistance
    local p0 = wTf.localPosition
    local c0 = cross.transform.localPosition
    note(string.format("no hand: handAim=%s handWeapon=%s weaponPos=(%.3f,%.3f,%.3f) cross active=%s at (%.3f,%.3f,%.3f)",
        tostring(VR.handAim()), tostring(VR.handWeapon), p0.x, p0.y, p0.z,
        tostring(cross.activeSelf), c0.x, c0.y, c0.z))

    -- One monster 4 m ahead where the view is open, as the combat probe does,
    -- so a pinch-driven shot can be seen landing along the hand's aim.
    local probe = nil
    for _, mm in ipairs(MON.list) do
        if not (mm.dead or mm.dying) and not mm.stats.barrel then probe = mm break end
    end
    local controller = upvalue(runTic, "controller")
    local function clearLine(from, point, mon)
        local delta = point - from
        local len = delta.magnitude
        if len < 0.2 then return true end
        local hits = CS.UnityEngine.Physics.RaycastAll(from, delta / len, len - 0.05)
        for i = 0, hits.Length - 1 do
            local hit = hits[i]
            if hit.collider ~= controller and (mon == nil or hit.collider.gameObject ~= mon.go) then
                return false
            end
        end
        return true
    end
    local function placeProbe(dist)
        if probe == nil then return nil end
        local origin = V3(0.0, 0.0, 0.0)
        for i = 0, 31 do
            local a = i * math.pi / 16
            local dx, dz = math.cos(a), math.sin(a)
            local px, pz = dx * dist, dz * dist
            probe.tf.position = V3(px, player.position.y, pz)
            local floor = MON.floorAt(probe, px, pz)
            if floor ~= nil then
                local centre = V3(px, floor + probe.height * 0.5, pz)
                if clearLine(origin, centre, probe) then
                    probe.tf.position = V3(px, floor, pz)
                    probe.health = 1000
                    probe.awake, probe.dying, probe.dead = true, false, false
                    probe.mode, probe.cooldown, probe.losTic = "attack", 999, -100
                    probe.anim = nil
                    probe.tf.gameObject:SetActive(true)
                    return probe, centre
                end
            end
        end
        return nil
    end

    local mon = placeProbe(4.0)
    if mon == nil then
        note("hand aim: no open 4 m spot")
    else
        resetHands()
        local from = V3(0.0, 0.0, 0.0)
        local target = mon.tf.position + V3(0.0, mon.height * 0.5, 0.0)
        local delta = target - from
        local dist = delta.magnitude
        local dir = delta / dist
        local seen = MON.ray(from, dir, dist + 1.0)
        local seenMon = (seen ~= nil and seen.mon == mon)
        local hs = hands.right
        hs.tracked, hs.gesture, hs.pinch = true, "Point", 0.0
        hs.x, hs.y, hs.z = hands.head.x + dir.x * 0.5, hands.head.y + dir.y * 0.5,
                           hands.head.z + dir.z * 0.5
        step(1)
        local aim = VR.aimDir()
        local aimDot = aim.x * dir.x + aim.y * dir.y + aim.z * dir.z
        local wp = wTf.localPosition
        local rot = wTf.localRotation
        local c = VR.weaponCenter
        local s = VR.k.handScale
        local ox, oy, oz = VR.qrotate(rot.x, rot.y, rot.z, rot.w, c.x * s, c.y * s, 0.0)
        local mot = VR.weaponMotion
        local pxu = VR.k.hudPx
        local ex = dir.x * 0.5 + mot.x * pxu
        local ey = dir.y * 0.5 - mot.y * pxu
        local ez = dir.z * 0.5 - d
        local errPos = math.sqrt((wp.x - (ex - ox)) ^ 2 + (wp.y - (ey - oy)) ^ 2 + (wp.z - (ez - oz)) ^ 2)
        local fx = 2.0 * (rot.x * rot.z + rot.w * rot.y)
        local fy = 2.0 * (rot.y * rot.z - rot.w * rot.x)
        local fz = 1.0 - 2.0 * (rot.x * rot.x + rot.y * rot.y)
        local faceDot = fx * dir.x + fy * dir.y + fz * dir.z
        local cp = cross.transform.localPosition
        local crossErr = math.sqrt((cp.x - dir.x * d) ^ 2 + (cp.y - dir.y * d) ^ 2 +
                                   (cp.z - (dir.z * d - d)) ^ 2)
        local qp = hudPlane()
        note(string.format(
            "hand aim: handAim=%s seen==mon=%s dirDot=%.3f aimDir=(%.3f,%.3f,%.3f) gunPosErr=%.4f gunFace=%.3f scale=%.2f cross=%s crossErr=%.4f clipW=%.1f",
            tostring(VR.handAim()), tostring(seenMon), aimDot, aim.x, aim.y, aim.z,
            errPos, faceDot, wTf.localScale.x, tostring(cross.activeSelf), crossErr, qp.w))

        local hp0, b0, s0 = mon.health, ammo.bullets, #audioPaths
        hs.gesture, hs.pinch = "Pinch", 0.0
        step(1)
        hs.gesture = "Point"
        step(8)
        local shots, snd = 0, "none"
        for i = s0 + 1, #audioPaths do
            if tostring(audioPaths[i]):find("dspistol") then shots = shots + 1; snd = audioPaths[i] end
        end
        note(string.format("pinch fire along hand: dmg=%d bullets %d->%d pistolSounds=%d snd=%s weapon=%s",
            hp0 - mon.health, b0, ammo.bullets, shots, snd, tostring(weaponNow())))

        -- The reticle hides while the pause menu is up and comes back after.
        press(6)
        step(1)
        note("paused: menu=" .. tostring(VR.menu:IsOpen()) ..
             " cross active=" .. tostring(cross.activeSelf))
        press(6)
        step(2)
        note("resumed: menu=" .. tostring(VR.menu:IsOpen()) ..
             " cross active=" .. tostring(cross.activeSelf))

        -- An open palm pushed ahead walks; stretched out it runs.
        resetHands()
        local left = hands.left
        left.tracked, left.gesture = true, "Five"
        left.x, left.y, left.z = hands.head.x, hands.head.y, hands.head.z + 0.30
        step(1)
        local walkFlag, runFlag = VR.hs.walk, VR.hs.run
        local startPos = player.localPosition
        step(10)
        local afterPos = player.localPosition
        local moved = (afterPos - startPos).magnitude
        left.x, left.y, left.z = hands.head.x, hands.head.y, hands.head.z + 0.50
        step(1)
        local runAhead = VR.hs.run
        note(string.format("walk gesture: walk=%.1f run=%s moved10=%.3f runAhead=%s",
            walkFlag, tostring(runFlag), moved, tostring(runAhead)))

        -- A thumbs-up cycles the weapon (pistol 2 -> shotgun 3, both granted).
        resetHands()
        local before = weaponNow()
        local h2 = hands.right
        h2.tracked, h2.gesture = true, "Like"
        h2.x, h2.y, h2.z = hands.head.x + 0.2, hands.head.y - 0.1, hands.head.z + 0.4
        step(1)
        h2.gesture = "Point"
        step(40)
        note("like gesture: weapon " .. tostring(before) .. " -> " .. tostring(weaponNow()))

        -- The platform reliably tells apart only fist / palm / OK: a right
        -- PALM is the aiming hand at rest and must not walk; both fists
        -- together cycle the weapon.
        resetHands()
        local before2 = weaponNow()
        local hr = hands.right
        hr.tracked, hr.gesture = true, "Five"
        hr.x, hr.y, hr.z = hands.head.x, hands.head.y, hands.head.z + 0.5
        step(1)
        local walkR = VR.hs.walk
        hr.gesture = "Fist"
        hr.x, hr.y, hr.z = hands.head.x + 0.2, hands.head.y - 0.1, hands.head.z + 0.4
        local hl = hands.left
        hl.tracked, hl.gesture = true, "Fist"
        hl.x, hl.y, hl.z = hands.head.x - 0.2, hands.head.y - 0.1, hands.head.z + 0.4
        step(1)
        hr.gesture, hl.gesture = "Point", "Point"
        step(40)
        note(string.format("palm/fists: rightPalmWalk=%.1f weapon %s -> %s (expect 0.0, changed)",
            walkR, tostring(before2), tostring(weaponNow())))

        -- One-handed play: a lowered right palm walks (left hand untracked),
        -- and holding OK cycles the weapon.
        resetHands()
        local before3 = weaponNow()
        local h1 = hands.right
        h1.tracked, h1.gesture = true, "Five"
        h1.x, h1.y, h1.z = hands.head.x, hands.head.y - 0.4, hands.head.z + 0.3
        step(1)
        local walk1 = VR.hs.walk
        h1.gesture = "OK"
        step(55)
        h1.gesture = "Point"
        step(40)
        note(string.format("one hand: lowPalmWalk=%.1f weapon %s -> %s (expect 1.0, changed)",
            walk1, tostring(before3), tostring(weaponNow())))

        -- OK is the hand's A button: it confirms the selected menu row.
        resetHands()
        press(6)
        step(1)
        local open0, rows0 = VR.menu:IsOpen(), VR.menu:Count()
        -- An OK shown the instant the menu opens must not confirm Resume
        -- (that slammed the menu shut): stable-hold plus a settle grace.
        local h0 = hands.right
        h0.tracked, h0.gesture = true, "OK"
        h0.x, h0.y, h0.z = hands.head.x + 0.2, hands.head.y - 0.1, hands.head.z + 0.4
        step(3)
        note("ok instantly after open: menu still open=" .. tostring(VR.menu:IsOpen()) .. " (expect true)")
        h0.gesture = "Point"
        step(1)
        tap("Vertical", -1)                    -- Resume -> New Game
        tap("Vertical", -1)                    -- New Game -> Options
        local sel = VR.menu:Selected()
        local h3 = hands.right
        h3.tracked, h3.gesture = true, "OK"
        h3.x, h3.y, h3.z = hands.head.x + 0.2, hands.head.y - 0.1, hands.head.z + 0.4
        step(32)                               -- held steady past the settle grace
        h3.gesture = "Point"
        step(2)
        note("ok gesture in menu: open=" .. tostring(open0) ..
             " rows " .. tostring(rows0) .. " -> " .. tostring(VR.menu:Count()) ..
             " row=" .. tostring(sel) .. " label0='" .. tostring(VR.menu:Label(0)) .. "'")
        B()                                    -- options -> pause
        step(1)
        press(6)                               -- close pause
        step(2)
        note("after ok menu: menu=" .. tostring(VR.menu:IsOpen()) ..
             " paused=" .. tostring(upvalue(env.update, "paused")))

        -- Menu gestures: left palm/fist scroll the pause list, Like goes back.
        press(6)
        step(1)
        local gsel0 = VR.menu:Selected()
        local gl = hands.left
        gl.tracked, gl.gesture = true, "Five"
        gl.x, gl.y, gl.z = hands.head.x - 0.2, hands.head.y - 0.1, hands.head.z + 0.4
        step(6)
        local gsel1 = VR.menu:Selected()
        gl.gesture = "Fist"
        step(16)
        local gsel2 = VR.menu:Selected()
        gl.gesture, gl.tracked = "Like", true
        step(8)
        gl.gesture, gl.tracked = "Point", false
        step(2)
        note(string.format("menu gestures: sel %s -> palm %s -> fist %s open=%s (expect moved, moved, false)",
            tostring(gsel0), tostring(gsel1), tostring(gsel2), tostring(VR.menu:IsOpen())))

        -- Aim-only mode: the right hand still aims, but its fist/pinched pose
        -- no longer fires and the left palm no longer walks (Joy-Con play).
        SET.gestures = "aim"
        resetHands()
        local ha = hands.right
        ha.tracked, ha.gesture = true, "Fist"
        ha.x, ha.y, ha.z = hands.head.x + 0.2, hands.head.y - 0.1, hands.head.z + 0.4
        local hb = hands.left
        hb.tracked, hb.gesture = true, "Five"
        hb.x, hb.y, hb.z = hands.head.x - 0.2, hands.head.y - 0.1, hands.head.z + 0.4
        step(1)
        note(string.format("aim only: handAim=%s fire=%s walk=%.1f use=%s (expect true, false, 0.0, false)",
            tostring(VR.handAim()), tostring(VR.hs.fire), VR.hs.walk, tostring(VR.hs.use)))
        -- Gestures off: the hands are not read at all, so hand aim turns off too.
        SET.gestures = "off"
        step(1)
        note(string.format("gestures off: handAim=%s rightTracked=%s (expect false, false)",
            tostring(VR.handAim()), tostring(VR.hs.right.tracked)))
        SET.gestures = "all"
        step(1)
        note("gestures restored for the next run: " .. tostring(SET.gestures) ..
             " handAim=" .. tostring(VR.handAim()))

        -- Head aim ignores the tracked hand: the gun goes back to the HUD and
        -- the shot follows the camera again.
        SET.aim = "head"
        step(1)
        local cam = CS.UnityEngine.Camera.main
        local fwd = cam.transform.forward
        local ad = VR.aimDir()
        local hd = ad.x * fwd.x + ad.y * fwd.y + ad.z * fwd.z
        local hp = wTf.localPosition
        local cp2 = cross.transform.localPosition
        local qp2 = hudPlane()
        note(string.format(
            "head aim: handAim=%s dirDotCam=%.3f handWeapon=%s weaponPos=(%.3f,%.3f,%.3f) scale=%.2f rotW=%.2f crossAt=(%.3f,%.3f,%.3f) clipW=%.1f",
            tostring(VR.handAim()), hd, tostring(VR.handWeapon), hp.x, hp.y, hp.z,
            wTf.localScale.x, wTf.localRotation.w, cp2.x, cp2.y, cp2.z, qp2.w))
        SET.aim = "hand"
        step(1)
        note("aim restored for the next run: " .. tostring(SET.aim))
    end
end

note("audio calls=" .. audioCalls .. " [" .. table.concat(audioPaths, ", ") .. "]")

-- In 2D mode the level is drawn on a quad, not around the head: report what
-- that quad ended up being, and where the world went.
if LAUNCH_MODE == "flat" then
    local mode = upvalue(env.update, "VR")
    local w = upvalue(env.onDestroy, "world")
    if mode ~= nil then
        local cam0 = CS.UnityEngine.Camera.main
        note(string.format("flat: screen=%s go=%s ownRt=%s mode=%s dist=%.2f width=%.2f",
            tostring(mode.screen), tostring(mode.screenGo ~= nil),
            tostring(mode.screenRt ~= nil), tostring(mode.mode),
            mode.k.screenDistance, mode.k.screenWidth))
        if cam0 ~= nil and not cam0:Equals(nil) then
            local cp = cam0.transform.position
            note(string.format("  cam: %s at (%.2f, %.2f, %.2f) yaw=%.1f",
                cam0.name, cp.x, cp.y, cp.z, cam0.transform.eulerAngles.y))
        end
        if mode.screenGo ~= nil then
            local r = mode.screenGo:GetComponent("MeshRenderer")
            note(string.format("  quad: active=%s tex=%s scale=(%.2f, %.2f) pos=(%.2f, %.2f, %.2f)",
                tostring(mode.screenGo.activeSelf),
                tostring(r ~= nil and r.material.mainTexture ~= nil),
                mode.screenGo.transform.localScale.x, mode.screenGo.transform.localScale.y,
                mode.screenGo.transform.position.x, mode.screenGo.transform.position.y,
                mode.screenGo.transform.position.z))
        end
        if mode.screenGo ~= nil then
            local head = CS.UnityEngine.Camera.main
            local p0 = mode.screenGo.transform.position
            if head ~= nil and not head:Equals(nil) then
                head.transform.position = CS.UnityEngine.Vector3(6.0, 0.0, -4.0)
                step(1)
                local p1 = mode.screenGo.transform.position
                note(string.format("  screen static=%s at (%.2f, %.2f, %.2f)",
                    tostring(p0.x == p1.x and p0.y == p1.y and p0.z == p1.z),
                    p1.x, p1.y, p1.z))
                head.transform.position = CS.UnityEngine.Vector3(0.0, 0.0, 0.0)
                step(1)
            end
        end
        for _, name in ipairs({ "hudGo", "menuGo" }) do
            local go = mode[name]
            if go ~= nil then
                note(string.format("  %s: scale=(%.2f, %.2f) pos=(%.2f, %.2f, %.2f)", name,
                    go.transform.localScale.x, go.transform.localScale.y,
                    go.transform.position.x, go.transform.position.y, go.transform.position.z))
            end
        end
    end
    if w ~= nil then note(string.format("world y=%.1f", w.transform.position.y)) end
end

env.onDestroy()
return table.concat(out, "\n")
