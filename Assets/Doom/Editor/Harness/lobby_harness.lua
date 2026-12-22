-- Lobby harness: runs the real launcher.lua in the editor, with a Lua stand-in
-- for the platform, so the room, the panel and the handover to the game can be
-- checked without a phone. It is a test tool; nothing here ships.
--
-- Globals set from C#: SRC (the launcher TextAsset), HEAD (a camera at the
-- origin), __inst(name) -> GameObject, __prim(kind) -> GameObject,
-- __color(go, r, g, b, a), __log(text), __shot(name).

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
local fakeObject = setmetatable({ Destroy = function(o) realUE.Object.DestroyImmediate(o) end },
                               { __index = realUE.Object })
local fakeUE = setmetatable({ Input = fakeInput, Object = fakeObject }, { __index = realUE })
local fakeCS = setmetatable({ UnityEngine = fakeUE }, { __index = CS })

-- ---- the platform --------------------------------------------------------
local emr = {
    App = { RequestExit = function() note("quit requested") end },
    System = { GetPlatform = function() return "ios" end },
    Audio = { Play = function() end },
    Scene = {
        CreatePrimitive = function(self, kind) return __prim(kind) end,
        AttachToHeadAt = function(self, go, x, y, z)
            go.transform:SetParent(HEAD.transform, false)
            go.transform.localPosition = realUE.Vector3(x, y, z)
        end,
        SetColor = function(self, go, r, g, b, a) __color(go, r, g, b, a) end,
    },
    Bundle = { Instantiate = function(self, name) return __inst(name) end },
    Log = function(self, text) __log(text) end,
    LogWarning = function(self, text) __log("WARN " .. text) end,
    LogError = function(self, text) __log("ERROR " .. text) end,
}

-- ---- the script, in an environment of its own ----------------------------
-- LuaBehaviour hands the script its own transform; the launcher looks its
-- material donor up there, so the harness gives it a root with the same Kit.
local root = CS.UnityEngine.GameObject("LauncherRoot")
local kit = CS.UnityEngine.GameObject("Kit")
kit.transform:SetParent(root.transform, false)
kit:AddComponent(typeof(CS.UnityEngine.MeshFilter))
kit:AddComponent(typeof(CS.UnityEngine.MeshRenderer))
__kit(kit)
kit:SetActive(false)

local env = setmetatable({ CS = fakeCS, EMRAPI = emr, transform = root.transform },
                         { __index = _G })
local chunk, err = load(SRC.launcher.text, "launcher", "t", env)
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

local L = upvalue(env.update, "L")
if L == nil then return "the launcher has no state table" end

env.start()

local roomBoxes = 0
if L.room ~= nil then
    for _ = 0, L.room.transform.childCount - 1 do roomBoxes = roomBoxes + 1 end
end
note(string.format("started: mode=%s selected=%d rows=%d panel=%s room boxes=%d page=%s lang=%s",
    L.mode, L.selected, L.rows, tostring(L.panel ~= nil), roomBoxes, L.page, L.lang))
__shot("lobby")

-- The gamepad card is the first page: the mode row is hidden until it is read.
local function rowShown(row)
    return row ~= nil and row.activeSelf
end
note("notice up=" .. tostring(rowShown(L.panel.notice)) ..
     " mode row shown=" .. tostring(rowShown(L.panel.modeVr)) ..
     " start row shown=" .. tostring(rowShown(L.panel.startRow)))

-- A held at launch must not dismiss it; a fresh press must.
pad.keys.JoystickButton14 = true
env.update()
note("held A: page=" .. L.page)
pad.keys.JoystickButton14 = nil
env.update()
pad.keys.JoystickButton14 = true
env.update()
pad.keys.JoystickButton14 = nil
env.update()
note("after reading: page=" .. L.page ..
     " notice shown=" .. tostring(rowShown(L.panel.notice)) ..
     " mode row shown=" .. tostring(rowShown(L.panel.modeVr)))
__shot("lobby_notice")

-- One row down: the stick's -1 is "next", as in a menu.
pad.axes.Vertical = -1
env.update()
env.update()
pad.axes.Vertical = 0
env.update()
note("after stick down: selected=" .. L.selected .. " (1 = START)")

-- Flat mode is watched from the hub, so the room must stay visible after the
-- handover; only VR hides it.
L.mode = "flat"

-- A on iOS is 14. It should hand over to the game and keep the room.
pad.keys.JoystickButton14 = true
env.update()
pad.keys.JoystickButton14 = nil
env.update()
note("after A: started=" .. tostring(L.started) .. " room hidden=" ..
     tostring(L.room == nil or not L.room.activeSelf))
__shot("lobby_started")

-- The mode toggle: back to the top row in a fresh run would be enough, but the
-- state is where it is, so the mode is checked directly.
note("mode handed over: " .. L.mode)

-- Quit inside the game calls this shared callback instead of asking the
-- platform to exit: the launcher destroys the game prefab and brings its room
-- and panel back, so the bundle is never unloaded (the pink window and room).
local back = _G.DOOM_RETURN_TO_LOBBY
note("return callback=" .. tostring(type(back)))
if type(back) == "function" then
    back()
    note("after return: started=" .. tostring(L.started) ..
         " game=" .. tostring(L.game) ..
         " panel shown=" .. tostring(L.panel ~= nil and L.panel.root.activeSelf) ..
         " room shown=" .. tostring(L.room ~= nil and L.room.activeSelf))
    __shot("lobby_returned")
end

return table.concat(out, "\n")
