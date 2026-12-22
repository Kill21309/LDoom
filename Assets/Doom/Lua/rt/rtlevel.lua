-- Runtime level data: what the baker works out from a map, in Lua.
--
-- The twin of Editor/Wad/LineSpecials.cs (the special table and the movers),
-- ThingCatalog.cs (the items) and GeometryBuilder.cs (walls, floors and ceilings),
-- and, like them, free of Unity so the result can be compared with the C# bake
-- number for number.
--
-- Two things come out of it:
--   * `level`, the table doom.lua calls LEVEL: movers, action lines, switches,
--     things and damage sectors;
--   * `geo`, the geometry grouped by owner object and texture, as plain arrays
--     of numbers, which rtbuild.lua turns into meshes.
--
-- Map units are converted at the end of each vertex: Doom (x, y, height) becomes
-- Unity (x, height, y) at 1/32 metre per unit, as DoomScale.ToUnity does.

local M = {}

local SCALE = 1.0 / 32.0
local floor, abs, sqrt, min, max = math.floor, math.abs, math.sqrt, math.min, math.max

local NO_SIDE = 0xFFFF
local FLAG_IMPASSABLE, FLAG_TWOSIDED = 0x0001, 0x0004
local FLAG_UPPER_UNPEGGED, FLAG_LOWER_UNPEGGED = 0x0008, 0x0010

----------------------------------------------------------------------
-- the line special table (LineSpecials.cs)
----------------------------------------------------------------------

local DOOR_SPEED, DOOR_SPEED_FAST = 2.0, 4.0
local FLOOR_SPEED = 1.0
local LIFT_SPEED, LIFT_SPEED_FAST = 4.0, 8.0
local DOOR_WAIT, LIFT_WAIT = 150, 105

local KEY_NONE, KEY_BLUE, KEY_YELLOW, KEY_RED = 0, 1, 2, 3

local SPECIALS = {}

local function door(id, trig, rep, manual, kind, speed, key)
    SPECIALS[id] = { kind = kind, trig = trig, rep = rep, manual = manual,
                     target = "doorOpenHeight", speed = speed,
                     wait = (kind == "doorRaise") and DOOR_WAIT or 0, key = key }
end
local function closeDoor(id, trig, rep, speed)
    SPECIALS[id] = { kind = "doorClose", trig = trig, rep = rep, manual = false,
                     target = "ownFloor", speed = speed, wait = 0, key = KEY_NONE }
end
local function lift(id, trig, rep, speed)
    SPECIALS[id] = { kind = "lift", trig = trig, rep = rep, manual = false,
                     target = "lowestNeighbourFloor", speed = speed, wait = LIFT_WAIT, key = KEY_NONE }
end
local function floorSpecial(id, trig, rep, kind, target, speed)
    SPECIALS[id] = { kind = kind, trig = trig, rep = rep, manual = false,
                     target = target, speed = speed or FLOOR_SPEED, wait = 0, key = KEY_NONE }
end
local function ceilingSpecial(id, trig, rep, kind, target)
    SPECIALS[id] = { kind = kind, trig = trig, rep = rep, manual = false,
                     target = target, speed = FLOOR_SPEED, wait = 0, key = KEY_NONE }
end
local function exitSpecial(id, trig)
    SPECIALS[id] = { kind = "exit", trig = trig, rep = false, manual = false,
                     target = "none", speed = 0.0, wait = 0, key = KEY_NONE }
end

-- manual doors: acted on by using the line itself
door(1, "use", true, true, "doorRaise", DOOR_SPEED, KEY_NONE)
door(26, "use", true, true, "doorRaise", DOOR_SPEED, KEY_BLUE)
door(27, "use", true, true, "doorRaise", DOOR_SPEED, KEY_YELLOW)
door(28, "use", true, true, "doorRaise", DOOR_SPEED, KEY_RED)
door(31, "use", false, true, "doorOpen", DOOR_SPEED, KEY_NONE)
door(32, "use", false, true, "doorOpen", DOOR_SPEED, KEY_BLUE)
door(33, "use", false, true, "doorOpen", DOOR_SPEED, KEY_RED)
door(34, "use", false, true, "doorOpen", DOOR_SPEED, KEY_YELLOW)
door(117, "use", true, true, "doorRaise", DOOR_SPEED_FAST, KEY_NONE)
door(118, "use", false, true, "doorOpen", DOOR_SPEED_FAST, KEY_NONE)

-- tagged doors
door(4, "walk", false, false, "doorRaise", DOOR_SPEED, KEY_NONE)
door(29, "use", false, false, "doorRaise", DOOR_SPEED, KEY_NONE)
door(63, "use", true, false, "doorRaise", DOOR_SPEED, KEY_NONE)
door(90, "walk", true, false, "doorRaise", DOOR_SPEED, KEY_NONE)
door(105, "walk", true, false, "doorRaise", DOOR_SPEED_FAST, KEY_NONE)
door(108, "walk", false, false, "doorRaise", DOOR_SPEED_FAST, KEY_NONE)
door(111, "use", false, false, "doorRaise", DOOR_SPEED_FAST, KEY_NONE)
door(114, "use", true, false, "doorRaise", DOOR_SPEED_FAST, KEY_NONE)

door(2, "walk", false, false, "doorOpen", DOOR_SPEED, KEY_NONE)
door(46, "gun", true, false, "doorOpen", DOOR_SPEED, KEY_NONE)
door(61, "use", true, false, "doorOpen", DOOR_SPEED, KEY_NONE)
door(86, "walk", true, false, "doorOpen", DOOR_SPEED, KEY_NONE)
door(103, "use", false, false, "doorOpen", DOOR_SPEED, KEY_NONE)
door(106, "walk", true, false, "doorOpen", DOOR_SPEED_FAST, KEY_NONE)
door(109, "walk", false, false, "doorOpen", DOOR_SPEED_FAST, KEY_NONE)
door(112, "use", false, false, "doorOpen", DOOR_SPEED_FAST, KEY_NONE)
door(115, "use", true, false, "doorOpen", DOOR_SPEED_FAST, KEY_NONE)
door(133, "use", false, false, "doorOpen", DOOR_SPEED_FAST, KEY_BLUE)
door(135, "use", false, false, "doorOpen", DOOR_SPEED_FAST, KEY_RED)
door(137, "use", false, false, "doorOpen", DOOR_SPEED_FAST, KEY_YELLOW)
door(99, "use", true, false, "doorOpen", DOOR_SPEED_FAST, KEY_BLUE)
door(134, "use", true, false, "doorOpen", DOOR_SPEED_FAST, KEY_RED)
door(136, "use", true, false, "doorOpen", DOOR_SPEED_FAST, KEY_YELLOW)

-- closing doors travel down to their own floor
closeDoor(3, "walk", false, DOOR_SPEED)
closeDoor(42, "use", true, DOOR_SPEED)
closeDoor(50, "use", false, DOOR_SPEED)
closeDoor(75, "walk", true, DOOR_SPEED)
closeDoor(107, "walk", true, DOOR_SPEED_FAST)
closeDoor(110, "walk", false, DOOR_SPEED_FAST)
closeDoor(113, "use", false, DOOR_SPEED_FAST)
closeDoor(116, "use", true, DOOR_SPEED_FAST)

-- lifts
lift(10, "walk", false, LIFT_SPEED)
lift(21, "use", false, LIFT_SPEED)
lift(62, "use", true, LIFT_SPEED)
lift(88, "walk", true, LIFT_SPEED)
lift(120, "walk", true, LIFT_SPEED_FAST)
lift(121, "walk", false, LIFT_SPEED_FAST)
lift(122, "use", false, LIFT_SPEED_FAST)
lift(123, "use", true, LIFT_SPEED_FAST)

-- floors up
floorSpecial(5, "walk", false, "floorRaise", "lowestNeighbourCeiling")
floorSpecial(24, "gun", false, "floorRaise", "lowestNeighbourCeiling")
floorSpecial(64, "use", true, "floorRaise", "lowestNeighbourCeiling")
floorSpecial(91, "walk", true, "floorRaise", "lowestNeighbourCeiling")
floorSpecial(101, "use", false, "floorRaise", "lowestNeighbourCeiling")

floorSpecial(18, "use", false, "floorRaise", "nextHigherFloor")
floorSpecial(69, "use", true, "floorRaise", "nextHigherFloor")
floorSpecial(119, "walk", false, "floorRaise", "nextHigherFloor")
floorSpecial(128, "walk", true, "floorRaise", "nextHigherFloor")
floorSpecial(20, "use", false, "floorRaise", "nextHigherFloor")
floorSpecial(22, "walk", false, "floorRaise", "nextHigherFloor")
floorSpecial(68, "use", true, "floorRaise", "nextHigherFloor")
floorSpecial(95, "walk", true, "floorRaise", "nextHigherFloor")
floorSpecial(129, "walk", true, "floorRaise", "nextHigherFloor", FLOOR_SPEED * 4.0)
floorSpecial(130, "walk", false, "floorRaise", "nextHigherFloor", FLOOR_SPEED * 4.0)
floorSpecial(131, "use", false, "floorRaise", "nextHigherFloor", FLOOR_SPEED * 4.0)
floorSpecial(132, "use", true, "floorRaise", "nextHigherFloor", FLOOR_SPEED * 4.0)

floorSpecial(55, "use", false, "floorRaise", "eightBelowLowestCeiling")
floorSpecial(56, "walk", false, "floorRaise", "eightBelowLowestCeiling")
floorSpecial(65, "use", true, "floorRaise", "eightBelowLowestCeiling")
floorSpecial(94, "walk", true, "floorRaise", "eightBelowLowestCeiling")

floorSpecial(58, "walk", false, "floorRaise", "floorPlus24")
floorSpecial(92, "walk", true, "floorRaise", "floorPlus24")
floorSpecial(15, "use", false, "floorRaise", "floorPlus24")
floorSpecial(66, "use", true, "floorRaise", "floorPlus24")
floorSpecial(59, "walk", false, "floorRaise", "floorPlus24")
floorSpecial(93, "walk", true, "floorRaise", "floorPlus24")
floorSpecial(14, "use", false, "floorRaise", "floorPlus32")
floorSpecial(67, "use", true, "floorRaise", "floorPlus32")

-- floors down
floorSpecial(19, "walk", false, "floorLower", "highestNeighbourFloor")
floorSpecial(45, "use", true, "floorLower", "highestNeighbourFloor")
floorSpecial(83, "walk", true, "floorLower", "highestNeighbourFloor")
floorSpecial(102, "use", false, "floorLower", "highestNeighbourFloor")

floorSpecial(23, "use", false, "floorLower", "lowestNeighbourFloor")
floorSpecial(38, "walk", false, "floorLower", "lowestNeighbourFloor")
floorSpecial(60, "use", true, "floorLower", "lowestNeighbourFloor")
floorSpecial(82, "walk", true, "floorLower", "lowestNeighbourFloor")
floorSpecial(37, "walk", false, "floorLower", "lowestNeighbourFloor")
floorSpecial(84, "walk", true, "floorLower", "lowestNeighbourFloor")

floorSpecial(36, "walk", false, "floorLower", "eightAboveHighestFloor", FLOOR_SPEED * 4.0)
floorSpecial(70, "use", true, "floorLower", "eightAboveHighestFloor", FLOOR_SPEED * 4.0)
floorSpecial(71, "use", false, "floorLower", "eightAboveHighestFloor", FLOOR_SPEED * 4.0)
floorSpecial(98, "walk", true, "floorLower", "eightAboveHighestFloor", FLOOR_SPEED * 4.0)

-- ceilings
ceilingSpecial(40, "walk", false, "ceilRaise", "highestNeighbourCeiling")
ceilingSpecial(41, "use", false, "ceilLower", "ownFloor")
ceilingSpecial(43, "use", true, "ceilLower", "ownFloor")
ceilingSpecial(44, "walk", false, "ceilLower", "eightAboveOwnFloor")
ceilingSpecial(49, "use", false, "ceilLower", "eightAboveOwnFloor")
ceilingSpecial(72, "walk", true, "ceilLower", "eightAboveOwnFloor")

-- level exit
exitSpecial(11, "use")
exitSpecial(51, "use")
exitSpecial(52, "walk")
exitSpecial(124, "walk")

local CEILING_KINDS = {
    doorRaise = true, doorOpen = true, doorClose = true, ceilRaise = true, ceilLower = true,
}

----------------------------------------------------------------------
-- things (ThingCatalog.cs)
----------------------------------------------------------------------

local ITEMS = {
    -- 2005 is the chainsaw: slot 8, no ammo, and it must be here or a map
    -- parsed at runtime (custom WAD) loses it while the baked one keeps it.
    [2005] = { kind = "weapon", sprite = "CSAWA0", weapon = 8, ammo = "", amount = 0, name = "chainsaw" },
    [2001] = { kind = "weapon", sprite = "SHOTA0", weapon = 3, ammo = "shells", amount = 8, name = "shotgun" },
    [2002] = { kind = "weapon", sprite = "MGUNA0", weapon = 4, ammo = "bullets", amount = 20, name = "chaingun" },
    [2003] = { kind = "weapon", sprite = "MISLA0", weapon = 5, ammo = "rockets", amount = 2, name = "rocket launcher" },
    [2004] = { kind = "weapon", sprite = "PLASA0", weapon = 6, ammo = "cells", amount = 40, name = "plasma gun" },
    [2006] = { kind = "weapon", sprite = "BFUGA0", weapon = 7, ammo = "cells", amount = 40, name = "BFG9000" },

    [2007] = { kind = "ammo", sprite = "CLIPA0", ammo = "bullets", amount = 10, name = "clip" },
    [2048] = { kind = "ammo", sprite = "AMMOA0", ammo = "bullets", amount = 50, name = "box of bullets" },
    [2008] = { kind = "ammo", sprite = "SHELA0", ammo = "shells", amount = 4, name = "4 shotgun shells" },
    [2049] = { kind = "ammo", sprite = "SBOXA0", ammo = "shells", amount = 20, name = "box of shells" },
    [2010] = { kind = "ammo", sprite = "CELLA0", ammo = "cells", amount = 20, name = "cell charge" },
    [2047] = { kind = "ammo", sprite = "CELPA0", ammo = "cells", amount = 100, name = "cell pack" },
    [2046] = { kind = "ammo", sprite = "ROCKA0", ammo = "rockets", amount = 1, name = "rocket" },

    [2011] = { kind = "health", sprite = "STIMA0", amount = 10, name = "stimpack" },
    [2012] = { kind = "health", sprite = "MEDIA0", amount = 25, name = "medikit" },
    [2013] = { kind = "health", sprite = "SOULA0", amount = 100, name = "supercharge" },
    [2014] = { kind = "health", sprite = "BON1A0", amount = 1, name = "health bonus" },
    [2023] = { kind = "health", sprite = "PSTRA0", amount = 100, name = "berserk" },

    [2015] = { kind = "armor", sprite = "BON2A0", amount = 1, name = "armor bonus" },
    [2018] = { kind = "armor", sprite = "ARM1A0", amount = 100, name = "green armor" },
    [2019] = { kind = "armor", sprite = "ARM2A0", amount = 200, name = "blue armor" },

    [5] = { kind = "key", sprite = "BKEYA0", key = 0, name = "blue keycard" },
    [6] = { kind = "key", sprite = "YKEYA0", key = 1, name = "yellow keycard" },
    [13] = { kind = "key", sprite = "RKEYA0", key = 2, name = "red keycard" },
    [40] = { kind = "key", sprite = "BSKUA0", key = 0, name = "blue skull key" },
    [39] = { kind = "key", sprite = "YSKUA0", key = 1, name = "yellow skull key" },
    [38] = { kind = "key", sprite = "RSKUA0", key = 2, name = "red skull key" },

    [8] = { kind = "backpack", sprite = "BPAKA0", name = "backpack" },
    [2022] = { kind = "powerup", sprite = "PINSA0", name = "invulnerability" },
    [2024] = { kind = "powerup", sprite = "PINSB0", name = "invisibility" },
    [2025] = { kind = "powerup", sprite = "SUITA0", name = "radiation suit" },
    [2026] = { kind = "powerup", sprite = "PMAPA0", name = "computer map" },
}
M.ITEMS = ITEMS

-- Monsters the runtime builder spawns as animated billboards. Counts follow
-- the Doom state table, exactly like MonsterCatalog.cs in the editor: A.. walk,
-- then attack frames, one pain frame, then the death frames (suffix 0).
local MONSTERS = {
    [3004] = { prefix = "POSS", walk = 4, attack = 2, pain = 1, death = 5, radius = 20, height = 56 },
    [9]    = { prefix = "SPOS", walk = 4, attack = 2, pain = 1, death = 5, radius = 20, height = 56 },
    [3001] = { prefix = "TROO", walk = 4, attack = 3, pain = 1, death = 5, radius = 20, height = 56 },
    -- 3002 is the demon (Pinky): SARG walks A-D, bites on E-G, flinches on H
    -- and dies I-N. The chaingunner is type 65 (CPOS) and may be absent.
    [3002] = { prefix = "SARG", walk = 4, attack = 3, pain = 1, death = 6, radius = 30, height = 56 },
    [65]   = { prefix = "CPOS", walk = 4, attack = 2, pain = 1, death = 7, radius = 20, height = 56 },
    -- 2035 is the explosive barrel: BAR1A0 idle, BAR1B0 blast. Barrel frames
    -- have no rotation, hence rot = "0" (every other monster uses "1").
    [2035] = { prefix = "BAR1", walk = 1, attack = 0, pain = 0, death = 1, radius = 13, height = 42, rot = "0" },
}
M.MONSTERS = MONSTERS

-- Frame names and 1-based state lists, the same shape the baker writes.
local function monsterData(def)
    local frames, walk, attack, pain, death = {}, {}, {}, {}, {}
    local letter = 65
    local rot = def.rot or "1"
    local function add(dst, suffix)
        frames[#frames + 1] = def.prefix .. string.char(letter) .. suffix
        dst[#dst + 1] = #frames
        letter = letter + 1
    end
    for _ = 1, def.walk do add(walk, rot) end
    for _ = 1, def.attack do add(attack, rot) end
    for _ = 1, def.pain do add(pain, rot) end
    for _ = 1, def.death do add(death, "0") end
    return frames, walk, attack, pain, death
end

local DAMAGE_SECTORS = { [5] = 10, [7] = 5, [16] = 20, [11] = 20 }

----------------------------------------------------------------------
-- actions: movers and the lines that drive them (LevelActions)
----------------------------------------------------------------------

local function buildNeighbours(map)
    local nb = {}
    local sets = {}
    for i = 0, map.nSectors - 1 do nb[i], sets[i] = {}, {} end
    local L, SD = map.line, map.side
    for i = 0, map.nLines - 1 do
        local r, l = L.right[i], L.left[i]
        if r ~= NO_SIDE and l ~= NO_SIDE then
            local a, b = SD.sector[r], SD.sector[l]
            if a ~= b and a < map.nSectors and b < map.nSectors then
                if not sets[a][b] then sets[a][b] = true nb[a][#nb[a] + 1] = b end
                if not sets[b][a] then sets[b][a] = true nb[b][#nb[b] + 1] = a end
            end
        end
    end
    return nb
end

function M.buildActions(map)
    local S = map.sector
    local nb = buildNeighbours(map)
    local actions = { lines = {}, movers = {}, moverList = {}, skippedUnknown = 0, skippedNoTarget = 0 }

    local function lowestNeighbourFloor(s)
        local h = S.floor[s]
        for _, n in ipairs(nb[s]) do if S.floor[n] < h then h = S.floor[n] end end
        return h
    end
    local function highestNeighbourFloor(s)
        local h = -500
        for _, n in ipairs(nb[s]) do if S.floor[n] > h then h = S.floor[n] end end
        return #nb[s] > 0 and h or S.floor[s]
    end
    local function nextHigherFloor(s, current)
        local best
        for _, n in ipairs(nb[s]) do
            local f = S.floor[n]
            if f > current and (best == nil or f < best) then best = f end
        end
        return best or current
    end
    local function lowestNeighbourCeiling(s)
        local h
        for _, n in ipairs(nb[s]) do if h == nil or S.ceiling[n] < h then h = S.ceiling[n] end end
        return h or S.ceiling[s]
    end
    local function highestNeighbourCeiling(s)
        local h = 0
        for _, n in ipairs(nb[s]) do if S.ceiling[n] > h then h = S.ceiling[n] end end
        return #nb[s] > 0 and h or S.ceiling[s]
    end

    local function resolveHeight(s, def, start)
        local t = def.target
        if t == "lowestNeighbourFloor" then return lowestNeighbourFloor(s)
        elseif t == "highestNeighbourFloor" then return highestNeighbourFloor(s)
        elseif t == "nextHigherFloor" then return nextHigherFloor(s, start)
        elseif t == "eightAboveHighestFloor" then return highestNeighbourFloor(s) + 8
        elseif t == "lowestNeighbourCeiling" then return lowestNeighbourCeiling(s)
        elseif t == "eightBelowLowestCeiling" then return lowestNeighbourCeiling(s) - 8
        elseif t == "highestNeighbourCeiling" then return highestNeighbourCeiling(s)
        elseif t == "ownFloor" then return S.floor[s]
        elseif t == "eightAboveOwnFloor" then return S.floor[s] + 8
        elseif t == "doorOpenHeight" then return lowestNeighbourCeiling(s) - 4
        elseif t == "floorPlus24" then return S.floor[s] + 24
        elseif t == "floorPlus32" then return S.floor[s] + 32
        end
        return start
    end

    local function addTarget(line, s, def)
        if s < 0 or s >= map.nSectors then return end
        local ceiling = CEILING_KINDS[def.kind] == true
        local start = ceiling and S.ceiling[s] or S.floor[s]
        local dest = resolveHeight(s, def, start)
        local ret = start

        -- A plane that would not actually travel is not worth a mover.
        if dest == start and def.kind ~= "doorRaise" and def.kind ~= "lift" then return end

        line.targets[#line.targets + 1] = { sector = s, ceiling = ceiling, dest = dest, ret = ret }

        local mover = actions.movers[s]
        if mover == nil then
            mover = { sector = s, movesFloor = false, movesCeiling = false,
                      minFloor = S.floor[s], maxFloor = S.floor[s],
                      minCeiling = S.ceiling[s], maxCeiling = S.ceiling[s] }
            actions.movers[s] = mover
            actions.moverList[#actions.moverList + 1] = mover
        end
        if ceiling then
            mover.movesCeiling = true
            mover.minCeiling = min(mover.minCeiling, min(dest, ret))
            mover.maxCeiling = max(mover.maxCeiling, max(dest, ret))
        else
            mover.movesFloor = true
            mover.minFloor = min(mover.minFloor, min(dest, ret))
            mover.maxFloor = max(mover.maxFloor, max(dest, ret))
        end
    end

    local L, SD = map.line, map.side
    for i = 0, map.nLines - 1 do
        local special = L.special[i]
        if special ~= 0 then
            local def = SPECIALS[special]
            if def == nil then
                actions.skippedUnknown = actions.skippedUnknown + 1
            else
                local line = {
                    index = i, def = def, tag = L.tag[i], targets = {},
                    x1 = map.vx[L.v1[i]], y1 = map.vy[L.v1[i]],
                    x2 = map.vx[L.v2[i]], y2 = map.vy[L.v2[i]],
                }
                if def.kind == "exit" then
                    actions.lines[#actions.lines + 1] = line
                else
                    if def.manual then
                        -- The player stands on the front side, so the door is behind.
                        if L.left[i] ~= NO_SIDE then
                            addTarget(line, SD.sector[L.left[i]], def)
                        end
                    elseif L.tag[i] ~= 0 then
                        for s = 0, map.nSectors - 1 do
                            if S.tag[s] == L.tag[i] then addTarget(line, s, def) end
                        end
                    end
                    if #line.targets == 0 then
                        actions.skippedNoTarget = actions.skippedNoTarget + 1
                    else
                        actions.lines[#actions.lines + 1] = line
                    end
                end
            end
        end
    end

    -- Resting heights and each mover's horizontal extent.
    for _, m in ipairs(actions.moverList) do
        m.startFloor, m.startCeiling = S.floor[m.sector], S.ceiling[m.sector]
        local minX, minY, maxX, maxY = math.huge, math.huge, -math.huge, -math.huge
        for i = 0, map.nLines - 1 do
            local touches = false
            if L.right[i] ~= NO_SIDE and SD.sector[L.right[i]] == m.sector then touches = true end
            if L.left[i] ~= NO_SIDE and SD.sector[L.left[i]] == m.sector then touches = true end
            if touches then
                for _, v in ipairs({ L.v1[i], L.v2[i] }) do
                    local x, y = map.vx[v], map.vy[v]
                    if x < minX then minX = x end
                    if x > maxX then maxX = x end
                    if y < minY then minY = y end
                    if y > maxY then maxY = y end
                end
            end
        end
        if minX == math.huge then minX, minY, maxX, maxY = 0, 0, 0, 0 end
        m.minX, m.minY, m.maxX, m.maxY = minX, minY, maxX, maxY
    end

    return actions
end

----------------------------------------------------------------------
-- geometry (GeometryBuilder.cs)
----------------------------------------------------------------------

local function roundHalfEven(x)
    local f = floor(x)
    local d = x - f
    if d > 0.5 then return f + 1 end
    if d < 0.5 then return f end
    return (f % 2 == 0) and f or f + 1
end

-- Sector light level to a grey vertex colour: a mild curve so dark rooms do not
-- turn pure black.
local function lightValue(level)
    local l = level / 255.0
    if l < 0 then l = 0 elseif l > 1 then l = 1 end
    l = 0.12 + (1.0 - 0.12) * (l ^ 0.85)
    return roundHalfEven(l * 255.0)
end

local function newGeo(mapName)
    return {
        mapName = mapName, groups = {}, groupOrder = {}, switches = {},
        wallQuads = 0, maskedMiddles = 0, floorTriangles = 0, ceilingTriangles = 0,
        skippedDegenerate = 0, skippedMissingTexture = 0, skippedSkyCeilings = 0,
        openSubSectors = 0, movingWalls = 0, stretchedWalls = 0, invisibleBlockers = 0,
        subPolys = {}, subPolyOrder = {},
    }
end

-- Groups are keyed by owner, texture and surface class.
local function getGroup(geo, owner, texName, isFlat, isMasked)
    local key = owner .. "|" .. (isFlat and "F:" or (isMasked and "M:" or "W:")) .. texName
    local g = geo.groups[key]
    if g == nil then
        g = { key = key, owner = owner, tex = texName, isFlat = isFlat or false, masked = isMasked or false,
              n = 0, vx = {}, vy = {}, vz = {}, u = {}, v = {}, c = {}, tris = {} }
        geo.groups[key] = g
        geo.groupOrder[#geo.groupOrder + 1] = key
    end
    return g
end

local function addVertex(g, x, y, z, u, v, c)
    local i = g.n
    g.vx[i], g.vy[i], g.vz[i], g.u[i], g.v[i], g.c[i] = x, y, z, u, v, c
    g.n = i + 1
    return i
end

-- Appends a triangle wound so its geometric normal agrees with the expected one:
-- Doom's left/right sidedef convention flips handedness when Y maps to Z.
local function addTriangle(g, a, b, c, ex, ey, ez)
    local vx, vy, vz = g.vx, g.vy, g.vz
    local ax, ay, az = vx[a], vy[a], vz[a]
    local ux, uy, uz = vx[b] - ax, vy[b] - ay, vz[b] - az
    local wx, wy, wz = vx[c] - ax, vy[c] - ay, vz[c] - az
    local nx = uy * wz - uz * wy
    local ny = uz * wx - ux * wz
    local nz = ux * wy - uy * wx
    local t = g.tris
    local n = #t
    t[n + 1] = a
    if nx * ex + ny * ey + nz * ez < 0 then
        t[n + 2] = c
        t[n + 3] = b
    else
        t[n + 2] = b
        t[n + 3] = c
    end
end

-- Quad corners bl, br, tl, tr in Doom (x, y) plus heights, as two triangles.
local function addQuad(g, x1, y1, x2, y2, zBottom, zTop, u0, u1, vBottom, vTop, col, fx, fy, fz)
    local i0 = addVertex(g, x1 * SCALE, zBottom * SCALE, y1 * SCALE, u0, vBottom, col)
    local i1 = addVertex(g, x2 * SCALE, zBottom * SCALE, y2 * SCALE, u1, vBottom, col)
    local i2 = addVertex(g, x2 * SCALE, zTop * SCALE, y2 * SCALE, u1, vTop, col)
    local i3 = addVertex(g, x1 * SCALE, zTop * SCALE, y1 * SCALE, u0, vTop, col)
    addTriangle(g, i0, i1, i2, fx, fy, fz)
    addTriangle(g, i0, i2, i3, fx, fy, fz)
end

-- A thin closed box for an impassable masked middle, so the CharacterController
-- cannot step-tunnel through a zero-thickness plane.
local function addSolidSlab(g, x1, y1, x2, y2, zBottom, zTop, fx, fy, fz, u0, u1, vBottom, vTop, col)
    local half = SCALE * 4.0 * 0.5
    local bx1, by1 = x1 * SCALE, y1 * SCALE
    local bx2, by2 = x2 * SCALE, y2 * SCALE
    local yb, yt = zBottom * SCALE, zTop * SCALE
    -- facing is (fx, 0, fz) in Unity space
    local nx, nz = fx, fz

    -- direction along the wall in the horizontal plane
    local ax, az = bx2 - bx1, by2 - by1
    local alen = sqrt(ax * ax + az * az)
    if alen > 1e-4 then ax, az = ax / alen, az / alen end

    local aBLB = addVertex(g, bx1 - nx * half, yb, by1 - nz * half, u0, vBottom, col)
    local aBRB = addVertex(g, bx2 - nx * half, yb, by2 - nz * half, u1, vBottom, col)
    local aTLB = addVertex(g, bx1 - nx * half, yt, by1 - nz * half, u0, vTop, col)
    local aTRB = addVertex(g, bx2 - nx * half, yt, by2 - nz * half, u1, vTop, col)
    local aBLF = addVertex(g, bx1 + nx * half, yb, by1 + nz * half, u0, vBottom, col)
    local aBRF = addVertex(g, bx2 + nx * half, yb, by2 + nz * half, u1, vBottom, col)
    local aTLF = addVertex(g, bx1 + nx * half, yt, by1 + nz * half, u0, vTop, col)
    local aTRF = addVertex(g, bx2 + nx * half, yt, by2 + nz * half, u1, vTop, col)

    -- front and back faces carry the texture
    addTriangle(g, aBLF, aBRF, aTRF, nx, 0, nz)
    addTriangle(g, aBLF, aTRF, aTLF, nx, 0, nz)
    addTriangle(g, aBRB, aBLB, aTLB, -nx, 0, -nz)
    addTriangle(g, aBRB, aTLB, aTRB, -nx, 0, -nz)
    -- top and bottom rims
    addTriangle(g, aTLB, aTRB, aTRF, 0, 1, 0)
    addTriangle(g, aTLB, aTRF, aTLF, 0, 1, 0)
    addTriangle(g, aBLB, aBRB, aBRF, 0, -1, 0)
    addTriangle(g, aBLB, aBRF, aBLF, 0, -1, 0)
    -- end rims
    addTriangle(g, aBLB, aBLF, aTLF, -ax, 0, -az)
    addTriangle(g, aBLB, aTLF, aTLB, -ax, 0, -az)
    addTriangle(g, aBRB, aBRF, aTRF, ax, 0, az)
    addTriangle(g, aBRB, aTRF, aTRB, ax, 0, az)
end

-- ---- BSP leaf polygons ------------------------------------------------

-- A polygon is a flat array {x1, y1, x2, y2, ...} with its point count in .n.
local function clipHalfPlane(poly, a, b, c)
    local len = sqrt(a * a + b * b)
    if len < 1e-6 then return poly end
    a, b, c = a / len, b / len, c / len

    local EPS = 0.02
    local n = poly.n
    local out = { n = 0 }
    local on = 0
    local function addUnique(x, y)
        if on > 0 then
            local lx, ly = out[on * 2 - 1], out[on * 2]
            if abs(lx - x) < 0.01 and abs(ly - y) < 0.01 then return end
        end
        on = on + 1
        out[on * 2 - 1], out[on * 2] = x, y
    end

    for i = 1, n do
        local px, py = poly[i * 2 - 1], poly[i * 2]
        local j = (i % n) + 1
        local qx, qy = poly[j * 2 - 1], poly[j * 2]
        local sp = a * px + b * py + c
        local sq = a * qx + b * qy + c
        local inP, inQ = sp >= -EPS, sq >= -EPS

        if inP then addUnique(px, py) end
        if inP ~= inQ then
            local denom = sp - sq
            if abs(denom) > 1e-9 then
                local t = sp / denom
                if t > 0 and t < 1 then addUnique(px + (qx - px) * t, py + (qy - py) * t) end
            end
        end
    end
    out.n = on
    return out
end

local function polygonArea(poly)
    local sum = 0
    local n = poly.n
    for i = 1, n do
        local j = (i % n) + 1
        sum = sum + poly[i * 2 - 1] * poly[j * 2] - poly[j * 2 - 1] * poly[i * 2]
    end
    return abs(sum) * 0.5
end

local function clipBySegs(map, poly, ssi)
    local count, first = map.sub.count[ssi], map.sub.first[ssi]
    for i = 0, count - 1 do
        if poly == nil or poly.n < 3 then return poly end
        local seg = first + i
        local v1, v2 = map.seg.v1[seg], map.seg.v2[seg]
        local x1, y1, x2, y2 = map.vx[v1], map.vy[v1], map.vx[v2], map.vy[v2]
        local dx, dy = x2 - x1, y2 - y1
        if not (dx == 0 and dy == 0) then
            poly = clipHalfPlane(poly, dy, -dx, dx * y1 - dy * x1)
        end
    end
    return poly
end

local function buildSubSectorPolygons(map, geo)
    local minX, minY, maxX, maxY = math.huge, math.huge, -math.huge, -math.huge
    for i = 0, map.nVertices - 1 do
        local x, y = map.vx[i], map.vy[i]
        if x < minX then minX = x end
        if y < minY then minY = y end
        if x > maxX then maxX = x end
        if y > maxY then maxY = y end
    end
    if map.nVertices == 0 then minX, minY, maxX, maxY = 0, 0, 0, 0 end
    local pad = 256
    local start = { n = 4, minX - pad, minY - pad, maxX + pad, minY - pad,
                    maxX + pad, maxY + pad, minX - pad, maxY + pad }

    local function keep(ssi, poly)
        if poly ~= nil and poly.n >= 3 and polygonArea(poly) > 1.0 then
            if geo.subPolys[ssi] == nil then geo.subPolyOrder[#geo.subPolyOrder + 1] = ssi end
            geo.subPolys[ssi] = poly
        end
    end

    if map.nNodes == 0 then
        -- No BSP: every subsector is closed by its own segs.
        for ssi = 0, map.nSubs - 1 do keep(ssi, clipBySegs(map, start, ssi)) end
        return
    end

    local descend
    local function handleChild(child, poly, depth)
        if poly == nil or poly.n < 3 then return end
        if child & 0x8000 ~= 0 then
            local ssi = child & 0x7FFF
            if ssi < map.nSubs then keep(ssi, clipBySegs(map, poly, ssi)) end
        else
            descend(child & 0x7FFF, poly, depth + 1)
        end
    end
    descend = function(nodeIndex, poly, depth)
        if poly == nil or poly.n < 3 then return end
        if depth > 512 then return end
        if nodeIndex < 0 or nodeIndex >= map.nNodes then return end
        local nd = map.node
        local a = nd.dy[nodeIndex]
        local b = -nd.dx[nodeIndex]
        local c = nd.dx[nodeIndex] * nd.y[nodeIndex] - nd.dy[nodeIndex] * nd.x[nodeIndex]
        handleChild(nd.right[nodeIndex], clipHalfPlane(poly, a, b, c), depth)
        handleChild(nd.left[nodeIndex], clipHalfPlane(poly, -a, -b, -c), depth)
    end
    descend(map.nNodes - 1, start, 0)
end

local function pointInConvex(poly, x, y)
    if poly == nil or poly.n < 3 then return false end
    local n = poly.n
    for i = 1, n do
        local j = (i % n) + 1
        local px, py = poly[i * 2 - 1], poly[i * 2]
        local qx, qy = poly[j * 2 - 1], poly[j * 2]
        local cross = (qx - px) * (y - py) - (qy - py) * (x - px)
        if cross < -0.05 then return false end
    end
    return true
end
M.pointInConvex = pointInConvex

-- ---- walls -----------------------------------------------------------

function M.buildGeometry(map, gfx, GFX, actions, WADMOD)
    local geo = newGeo(map.name)
    local L, SD, S = map.line, map.side, map.sector

    local subSectorSector = WADMOD.subSectorSector

    -- SW1xxx / SW2xxx pairs from the WAD's own texture set.
    local switchPairs = {}
    for name in pairs(gfx.defs) do
        if name:sub(1, 3) == "SW1" and #name >= 4 then
            local on = "SW2" .. name:sub(4)
            if gfx.defs[on] ~= nil then switchPairs[name] = on end
        end
    end

    local function ceilingMover(s)
        local m = actions.movers[s]
        return (m ~= nil and m.movesCeiling) and m or nil
    end
    local function floorMover(s)
        local m = actions.movers[s]
        return (m ~= nil and m.movesFloor) and m or nil
    end

    local function addWall(owner, texName, x1, y1, x2, y2, length, zBottom, zTop,
                           sdi, lineIndex, part, fx, fz, sector, other)
        if texName == nil or texName == "" or texName == "-" then return end
        if zTop <= zBottom then geo.skippedDegenerate = geo.skippedDegenerate + 1 return end

        local def = gfx.defs[texName]
        if def == nil or def.w <= 0 or def.h <= 0 then
            geo.skippedMissingTexture = geo.skippedMissingTexture + 1
            return
        end

        -- A switch texture on an action line becomes its own per-linedef object.
        local groupOwner = owner
        if owner == "Static" and L.special[lineIndex] ~= 0 and switchPairs[texName] ~= nil then
            groupOwner = "SW" .. lineIndex
        end
        local g = getGroup(geo, groupOwner, texName, false, false)
        if groupOwner ~= owner and g.switchPair == nil then g.switchPair = switchPairs[texName] end

        local texW, texH = def.w, def.h
        local ox, oy = SD.ox[sdi], SD.oy[sdi]
        local u0 = ox / texW
        local u1 = (ox + length) / texW

        -- Texture Y at the top edge, measured downward from the top of the image.
        local flags = L.flags[lineIndex]
        local lowerUnpegged = (flags & FLAG_LOWER_UNPEGGED) ~= 0
        local upperUnpegged = (flags & FLAG_UPPER_UNPEGGED) ~= 0
        local height = zTop - zBottom
        local tyTop
        if part == "upper" then
            tyTop = upperUnpegged and 0.0 or (texH - height)
        elseif part == "lower" then
            tyTop = lowerUnpegged and (S.ceiling[sector] - zTop) or 0.0
        else
            tyTop = lowerUnpegged and (texH - height) or 0.0
        end
        tyTop = tyTop + oy

        local vTop = 1.0 - tyTop / texH
        local vBottom = 1.0 - (tyTop + height) / texH

        addQuad(g, x1, y1, x2, y2, zBottom, zTop, u0, u1, vBottom, vTop,
                lightValue(S.light[sector]), fx, 0, fz)
        geo.wallQuads = geo.wallQuads + 1
    end

    local function addBlocker(x1, y1, x2, y2, fx, fz, zBottom, zTop)
        local g = getGroup(geo, "Blocker", "\1BLOCK", false, true)
        addSolidSlab(g, x1, y1, x2, y2, zBottom, zTop, fx, 0, fz, 0, 1, 0, 1, 255)
        geo.invisibleBlockers = geo.invisibleBlockers + 1
    end

    local function addMaskedMiddle(texName, x1, y1, x2, y2, length, zBottom, zTop,
                                   sdi, lineIndex, fx, fz, sector)
        local def = gfx.defs[texName]
        if def == nil or def.w <= 0 or def.h <= 0 then
            geo.skippedMissingTexture = geo.skippedMissingTexture + 1
            return
        end
        local texW, texH = def.w, def.h
        local lowerUnpegged = (L.flags[lineIndex] & FLAG_LOWER_UNPEGGED) ~= 0
        local oy = SD.oy[sdi]

        local texTop, texBottom
        if lowerUnpegged then
            texBottom = zBottom + oy
            texTop = texBottom + texH
        else
            texTop = zTop + oy
            texBottom = texTop - texH
        end

        local drawTop = min(texTop, zTop)
        local drawBottom = max(texBottom, zBottom)
        if drawTop - drawBottom < 0.01 then geo.skippedDegenerate = geo.skippedDegenerate + 1 return end

        local vTop = (drawTop - texBottom) / texH
        local vBottom = (drawBottom - texBottom) / texH
        local ox = SD.ox[sdi]
        local u0 = ox / texW
        local u1 = (ox + length) / texW

        local blocks = (L.flags[lineIndex] & FLAG_IMPASSABLE) ~= 0 or L.left[lineIndex] == NO_SIDE
                       or L.right[lineIndex] == NO_SIDE
        local owner = blocks and "MaskedSolid" or "Masked"
        local g = getGroup(geo, owner, texName, false, true)
        local col = lightValue(S.light[sector])

        if owner == "MaskedSolid" then
            addSolidSlab(g, x1, y1, x2, y2, drawBottom, drawTop, fx, 0, fz, u0, u1, vBottom, vTop, col)
        else
            addQuad(g, x1, y1, x2, y2, drawBottom, drawTop, u0, u1, vBottom, vTop, col, fx, 0, fz)
        end
        geo.maskedMiddles = geo.maskedMiddles + 1
    end

    local function hasMiddle(sdi)
        local m = SD.middle[sdi]
        return m ~= "" and m ~= "-"
    end

    local function buildSide(lineIndex, x1, y1, x2, y2, length, fx, fz, isRight)
        local sdi = isRight and L.right[lineIndex] or L.left[lineIndex]
        local sector = SD.sector[sdi]
        local twoSided = L.right[lineIndex] ~= NO_SIDE and L.left[lineIndex] ~= NO_SIDE

        if not twoSided then
            -- Solid wall: the middle texture spans the whole sector height, and
            -- stretches to cover a moving floor or ceiling.
            local bottom, top = S.floor[sector], S.ceiling[sector]
            local fm = floorMover(sector)
            if fm ~= nil then bottom = min(bottom, fm.minFloor) geo.stretchedWalls = geo.stretchedWalls + 1 end
            local cm = ceilingMover(sector)
            if cm ~= nil then top = max(top, cm.maxCeiling) geo.stretchedWalls = geo.stretchedWalls + 1 end
            addWall("Static", SD.middle[sdi], x1, y1, x2, y2, length, bottom, top,
                    sdi, lineIndex, "middle", fx, fz, sector, sector)
            return
        end

        local otherSdi = isRight and L.left[lineIndex] or L.right[lineIndex]
        local otherSector = SD.sector[otherSdi]

        -- Upper step: this ceiling is higher than the neighbour's.
        if S.ceiling[sector] > S.ceiling[otherSector] then
            local sky = S.ceilTex[sector] == "F_SKY1" and S.ceilTex[otherSector] == "F_SKY1"
            if not sky then
                local owner = "Static"
                local bottom, top = S.ceiling[otherSector], S.ceiling[sector]
                local otherCm, ownCm = ceilingMover(otherSector), ceilingMover(sector)
                if otherCm ~= nil then
                    owner = "C" .. otherSector
                    geo.movingWalls = geo.movingWalls + 1
                elseif ownCm ~= nil then
                    top = max(top, ownCm.maxCeiling)
                    geo.stretchedWalls = geo.stretchedWalls + 1
                end
                addWall(owner, SD.upper[sdi], x1, y1, x2, y2, length, bottom, top,
                        sdi, lineIndex, "upper", fx, fz, sector, otherSector)
            end
        end

        -- Lower step, with the lift cases the C# builder explains at length.
        do
            local ownFm, otherFm = floorMover(sector), floorMover(otherSector)
            local ownRest = S.floor[sector]
            local ownLow = ownFm ~= nil and min(ownRest, ownFm.minFloor) or ownRest

            if ownFm ~= nil and otherFm == nil and S.floor[otherSector] < ownRest then
                if S.floor[otherSector] > ownLow then
                    addWall("Static", SD.lower[sdi], x1, y1, x2, y2, length, ownLow, S.floor[otherSector],
                            sdi, lineIndex, "lower", fx, fz, sector, otherSector)
                    geo.stretchedWalls = geo.stretchedWalls + 1
                end
                local travelBottom = max(S.floor[otherSector], ownLow)
                if ownRest > travelBottom then
                    addWall("F" .. sector, SD.lower[sdi], x1, y1, x2, y2, length, travelBottom, ownRest,
                            sdi, lineIndex, "lower", fx, fz, sector, otherSector)
                    geo.movingWalls = geo.movingWalls + 1
                end
            elseif ownFm == nil and otherFm ~= nil and S.floor[otherSector] > ownRest then
                addWall("F" .. otherSector, SD.lower[sdi], x1, y1, x2, y2, length, ownRest, S.floor[otherSector],
                        sdi, lineIndex, "lower", fx, fz, sector, otherSector)
                geo.movingWalls = geo.movingWalls + 1
            else
                local bottom, top = ownLow, S.floor[otherSector]
                if ownFm ~= nil and bottom < ownRest then geo.stretchedWalls = geo.stretchedWalls + 1 end
                if top > bottom then
                    addWall("Static", SD.lower[sdi], x1, y1, x2, y2, length, bottom, top,
                            sdi, lineIndex, "lower", fx, fz, sector, otherSector)
                end
            end
        end

        -- Middle texture on a portal: grates, fences, vines. Emitted once, from
        -- the right side, unless only the left side carries a texture.
        local otherHasMiddle = hasMiddle(otherSdi)
        if (isRight or not otherHasMiddle) and hasMiddle(sdi) then
            local bottom = max(S.floor[sector], S.floor[otherSector])
            local top = min(S.ceiling[sector], S.ceiling[otherSector])
            if top > bottom then
                addMaskedMiddle(SD.middle[sdi], x1, y1, x2, y2, length, bottom, top,
                                sdi, lineIndex, fx, fz, sector)
            end
        end

        -- An impassable two-sided line with no middle texture is an invisible wall.
        local blocks = (L.flags[lineIndex] & FLAG_IMPASSABLE) ~= 0
        if blocks and not hasMiddle(sdi) and not otherHasMiddle then
            local bottom = max(S.floor[sector], S.floor[otherSector])
            local top = min(S.ceiling[sector], S.ceiling[otherSector])
            if top > bottom then addBlocker(x1, y1, x2, y2, fx, fz, bottom, top) end
        end
    end

    for i = 0, map.nLines - 1 do
        local x1, y1 = map.vx[L.v1[i]], map.vy[L.v1[i]]
        local x2, y2 = map.vx[L.v2[i]], map.vy[L.v2[i]]
        local dx, dy = x2 - x1, y2 - y1
        local length = sqrt(dx * dx + dy * dy)
        if length < 0.01 then
            geo.skippedDegenerate = geo.skippedDegenerate + 1
        else
            -- Right side faces along (dy, -dx), which is (dy, 0, -dx) in Unity space.
            local fx, fz = dy / length, -dx / length
            if L.right[i] ~= NO_SIDE then buildSide(i, x1, y1, x2, y2, length, fx, fz, true) end
            if L.left[i] ~= NO_SIDE then buildSide(i, x2, y2, x1, y1, length, -fx, -fz, false) end
        end
    end

    -- ---- floors and ceilings ----
    if map.nSubs > 0 then
        buildSubSectorPolygons(map, geo)

        local function addFlat(owner, poly, height, flatName, ny, col, isFloor)
            if flatName == "" or flatName == "-" or flatName == "F_SKY1" then return end
            if not GFX.hasFlat(gfx, flatName) then geo.skippedMissingTexture = geo.skippedMissingTexture + 1 return end
            local g = getGroup(geo, owner, flatName, true, false)
            local base = g.n
            for i = 1, poly.n do
                local px, py = poly[i * 2 - 1], poly[i * 2]
                addVertex(g, px * SCALE, height * SCALE, py * SCALE, px / 64.0, py / 64.0, col)
            end
            for i = 1, poly.n - 2 do
                addTriangle(g, base, base + i, base + i + 1, 0, ny, 0)
                if isFloor then geo.floorTriangles = geo.floorTriangles + 1
                else geo.ceilingTriangles = geo.ceilingTriangles + 1 end
            end
        end

        for ssi = 0, map.nSubs - 1 do
            local poly = geo.subPolys[ssi]
            if poly == nil or poly.n < 3 then
                geo.openSubSectors = geo.openSubSectors + 1
            else
                local sector = subSectorSector(map, ssi)
                if sector >= 0 and sector < map.nSectors then
                    local col = lightValue(S.light[sector])
                    local floorOwner = floorMover(sector) ~= nil and ("F" .. sector) or "Static"
                    addFlat(floorOwner, poly, S.floor[sector], S.floorTex[sector], 1, col, true)

                    if S.ceilTex[sector] == "F_SKY1" then
                        geo.skippedSkyCeilings = geo.skippedSkyCeilings + 1
                    else
                        local ceilOwner = ceilingMover(sector) ~= nil and ("C" .. sector) or "Static"
                        addFlat(ceilOwner, poly, S.ceiling[sector], S.ceilTex[sector], -1, col, false)
                    end
                end
            end
        end
    end

    -- Switch walls, one entry per linedef whose wall carries a switch texture.
    for _, key in ipairs(geo.groupOrder) do
        local g = geo.groups[key]
        if g.owner:sub(1, 2) == "SW" and g.owner:match("^SW%d+$") and switchPairs[g.tex] ~= nil then
            geo.switches[#geo.switches + 1] = {
                line = tonumber(g.owner:sub(3)), off = g.tex, on = switchPairs[g.tex],
            }
        end
    end
    table.sort(geo.switches, function(a, b) return a.line < b.line end)

    -- The player's start: the first thing of type 1, eye height 41 over its floor.
    local th = map.thing
    for i = 0, map.nThings - 1 do
        if th.type[i] == 1 then
            local x, y = th.x[i], th.y[i]
            local sec = -1
            for _, ssi in ipairs(geo.subPolyOrder) do
                if pointInConvex(geo.subPolys[ssi], x, y) then
                    local s = subSectorSector(map, ssi)
                    if s >= 0 then sec = s break end
                end
            end
            local floorHeight = sec >= 0 and S.floor[sec] or 0
            geo.playerStart = { x * SCALE, (floorHeight + 41) * SCALE, y * SCALE }
            geo.playerAngle = th.angle[i]
            break
        end
    end

    return geo
end

----------------------------------------------------------------------
-- LEVEL: the table doom.lua runs on (LevelActions.EmitLua + MapBaker.BuildGameplayLua)
----------------------------------------------------------------------

function M.buildLevel(map, gfx, GFX, actions, geo, WADMOD)
    local level = { movers = {}, lines = {}, switches = {}, things = {}, damage = {} }

    for _, m in ipairs(actions.moverList) do
        if m.movesFloor then
            level.movers[#level.movers + 1] = { obj = "F" .. m.sector, start = m.startFloor,
                min = m.minFloor, max = m.maxFloor, x1 = m.minX, y1 = m.minY, x2 = m.maxX, y2 = m.maxY }
        end
        if m.movesCeiling then
            level.movers[#level.movers + 1] = { obj = "C" .. m.sector, start = m.startCeiling,
                min = m.minCeiling, max = m.maxCeiling, x1 = m.minX, y1 = m.minY, x2 = m.maxX, y2 = m.maxY }
        end
    end

    for _, l in ipairs(actions.lines) do
        local t = {}
        for _, tg in ipairs(l.targets) do
            t[#t + 1] = { obj = (tg.ceiling and "C" or "F") .. tg.sector, dest = tg.dest, ret = tg.ret }
        end
        level.lines[#level.lines + 1] = {
            line = l.index, x1 = l.x1, y1 = l.y1, x2 = l.x2, y2 = l.y2,
            kind = l.def.kind, trig = l.def.trig, rep = l.def.rep, key = l.def.key,
            speed = l.def.speed, wait = l.def.wait, t = t,
        }
    end

    for _, s in ipairs(geo.switches) do
        level.switches[#level.switches + 1] = { line = s.line, obj = "SW" .. s.line, sub = 1, off = s.off, on = s.on }
    end

    -- Items: every THINGS entry the catalog knows and the WAD has a sprite for.
    local th = map.thing
    local S = map.sector
    for i = 0, map.nThings - 1 do
        -- Single-player, skill 3 ("Hurt me plenty", the original's default),
        -- the same rule DoomMap.IsOnSkill uses when baking. Without it a user
        -- WAD built at runtime carried the deathmatch and easy/hard things:
        -- extra shotguns, armour, ammo and monsters.
        local flags = th.flags[i]
        if (flags & 0x0010) == 0 and (flags & 0x0002) ~= 0 then
        local x, y = th.x[i], th.y[i]
        local floorZ = 0
        for _, ssi in ipairs(geo.subPolyOrder) do
            if pointInConvex(geo.subPolys[ssi], x, y) then
                local sec = WADMOD.subSectorSector(map, ssi)
                if sec >= 0 then floorZ = S.floor[sec] break end
            end
        end

        local md = MONSTERS[th.type[i]]
        if md ~= nil and GFX.hasSprite(gfx, md.prefix .. "A" .. (md.rot or "1")) then
            local frames, walk, attack, pain, death = monsterData(md)
            level.things[#level.things + 1] = {
                obj = "T" .. i, kind = "monster", sprite = md.prefix,
                type = th.type[i], angle = th.angle[i],
                radius = md.radius, height = md.height,
                x = x, y = y, floorZ = floorZ,
                frames = frames, walk = walk, attack = attack, pain = pain, death = death,
            }
        else
            local def = ITEMS[th.type[i]]
            if def ~= nil and GFX.hasSprite(gfx, def.sprite) then
                level.things[#level.things + 1] = {
                    obj = "T" .. i, kind = def.kind, name = def.name, amount = def.amount or 0,
                    weapon = def.weapon or 0, ammo = def.ammo or "",
                    key = (def.kind == "key") and def.key or -1, x = x, y = y,
                    -- for the builder
                    sprite = def.sprite, floorZ = floorZ,
                }
            end
        end
        end
    end

    -- Drop templates: a monster leaves the weapon its sprite carries even when
    -- this map has no such pickup. Freedoom's E1M1 on HMP has no shotgun at
    -- all, so the shotgun guy used to fall back to the zombie's clip.
    local dropKit = { 2007, 2001, 2002 }   -- clip, shotgun, chaingun
    for _, dropType in ipairs(dropKit) do
        local def = ITEMS[dropType]
        local have = false
        for _, t in ipairs(level.things) do
            if t.name == def.name then have = true break end
        end
        if not have and GFX.hasSprite(gfx, def.sprite) then
            level.things[#level.things + 1] = {
                obj = "D" .. dropType, kind = def.kind, name = def.name,
                amount = def.amount or 0, weapon = def.weapon or 0,
                ammo = def.ammo or "", key = -1, x = 0, y = 0,
                sprite = def.sprite, floorZ = -10000, dropOnly = true,
            }
        end
    end

    for _, ssi in ipairs(geo.subPolyOrder) do
        local sec = WADMOD.subSectorSector(map, ssi)
        if sec >= 0 then
            local dmg = DAMAGE_SECTORS[S.special[sec]]
            local poly = geo.subPolys[ssi]
            if dmg ~= nil and poly ~= nil and poly.n >= 3 then
                local flat = {}
                for i = 1, poly.n * 2 do flat[i] = poly[i] end
                level.damage[#level.damage + 1] = { dmg = dmg, poly = flat }
            end
        end
    end

    return level
end

return M
