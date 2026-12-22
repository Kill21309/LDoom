-- Runtime WAD reader: a WAD held in one Lua string, and the map lumps of one
-- level parsed into plain tables.
--
-- This is the Lua twin of Editor/Wad/WadFile.cs and DoomMap.cs, kept apart from
-- anything Unity so it can run in the editor against the C# parser and be
-- compared with it number for number. The whole file is a Lua string because
-- File.ReadAllBytes hands a byte[] to Lua as a string (byte-safe), and string.unpack
-- then reads fields at native speed.
--
-- Every function that takes `wad` takes the table returned by open().

local M = {}

local unpack = string.unpack
local sub = string.sub

local function name8(raw)
    -- A lump or texture name: up to 8 bytes, NUL padded, compared upper case.
    local z = raw:find("\0", 1, true)
    if z then raw = raw:sub(1, z - 1) end
    return (raw:gsub("%s+$", ""):upper())
end
M.name8 = name8

function M.open(data)
    if #data < 12 then error("file too small to be a WAD") end
    local ident, count, dirOffset = unpack("<c4i4i4", data)
    if ident ~= "IWAD" and ident ~= "PWAD" then
        error("not a WAD (magic '" .. ident .. "')")
    end
    if count < 0 or count > 100000 or dirOffset < 0 or dirOffset + count * 16 > #data then
        error("WAD directory out of bounds")
    end

    local wad = {
        data = data, ident = ident, count = count,
        names = {}, offsets = {}, sizes = {}, byName = {},
    }
    for i = 1, count do
        local off, size, raw = unpack("<i4i4c8", data, dirOffset + (i - 1) * 16 + 1)
        local name = name8(raw)
        wad.names[i], wad.offsets[i], wad.sizes[i] = name, off, size
        wad.byName[name] = i                -- the last lump of a name wins
    end
    return wad
end

-- Index of the last lump with this name, or nil.
function M.find(wad, name)
    return wad.byName[name]
end

function M.has(wad, name)
    return wad.byName[name] ~= nil
end

function M.readIndex(wad, i)
    if wad.stacked then
        local ref = wad.ofLayer[i]
        if ref == nil then return "" end
        return M.readIndex(ref.w, ref.index)
    end
    local size = wad.sizes[i]
    if size == 0 then return "" end
    local off = wad.offsets[i]
    return sub(wad.data, off + 1, off + size)
end

-- The bytes of a lump by name, or nil.
function M.read(wad, name)
    local i = wad.byName[name]
    if i == nil then return nil end
    return M.readIndex(wad, i)
end

-- A layered view over several WADs: wherever two layers carry the same lump
-- name the later one wins, which is how Doom itself loads an IWAD and the
-- PWADs stacked on it. Map data comes from the last layer that has the map, so
-- a mod that only replaces a map's lumps is seen even when the map itself came
-- from the IWAD. Every function here takes the result exactly like one WAD.
function M.stack(layers)
    local s = { stacked = true, layers = layers, count = 0,
                names = {}, offsets = {}, sizes = {}, byName = {},
                ofLayer = {}, base = {} }
    for li, w in ipairs(layers) do
        s.base[li] = s.count
        for i = 1, w.count do
            local n = w.names[i]
            if n ~= "" then
                s.count = s.count + 1
                s.names[s.count], s.sizes[s.count], s.offsets[s.count] = n, w.sizes[i], 0
                s.ofLayer[s.count] = { w = w, index = i }
                s.byName[n] = s.count
            end
        end
    end
    return s
end

-- ExMy and MAPxx, as WadFile.IsMapMarker has them.
function M.isMapMarker(name)
    if #name == 4 and name:match("^E%dM%d$") then return true end
    if #name == 5 and name:match("^MAP%d%d$") then return true end
    return false
end

local MAP_LUMPS = {
    THINGS = true, LINEDEFS = true, SIDEDEFS = true, VERTEXES = true, SEGS = true,
    SSECTORS = true, NODES = true, SECTORS = true, REJECT = true, BLOCKMAP = true,
    BEHAVIOR = true,
}

-- Map names in directory order; a marker only counts when map data follows it.
function M.mapNames(wad)
    local maps = {}
    if wad.stacked then
        local seen = {}
        for li = 1, #wad.layers do
            for _, n in ipairs(M.mapNames(wad.layers[li])) do
                if not seen[n] then seen[n] = true maps[#maps + 1] = n end
            end
        end
        return maps
    end
    for i = 1, wad.count do
        local n = wad.names[i]
        if M.isMapMarker(n) and i < wad.count and MAP_LUMPS[wad.names[i + 1]] then
            -- A BEHAVIOR lump marks a Hexen-format map, whose linedefs and things
            -- are laid out differently and would parse as garbage.
            local hexen = false
            local j = i + 1
            while j <= wad.count and MAP_LUMPS[wad.names[j]] do
                if wad.names[j] == "BEHAVIOR" then hexen = true end
                j = j + 1
            end
            if not hexen then maps[#maps + 1] = n end
        end
    end
    return maps
end

-- Index of a data lump of one map, searching forward from the marker to the next one.
function M.findMapLump(wad, mapName, lumpName)
    if wad.stacked then
        for li = #wad.layers, 1, -1 do
            local idx = M.findMapLump(wad.layers[li], mapName, lumpName)
            if idx ~= nil then return wad.base[li] + idx end
        end
        return nil
    end
    local marker
    for i = 1, wad.count do
        if wad.names[i] == mapName then marker = i break end
    end
    if marker == nil then return nil end
    for i = marker + 1, wad.count do
        local n = wad.names[i]
        if M.isMapMarker(n) then break end
        if n == lumpName then return i end
    end
    return nil
end

-- Lump indices between a START and END marker, nested sub-markers and empty
-- lumps skipped, as WadFile.GetNamespace does.
function M.namespace(wad, startMarker, endMarker)
    if wad.stacked then
        -- The union of every layer, each name taken from where it wins.
        local seen, result = {}, {}
        for li = 1, #wad.layers do
            local layer = wad.layers[li]
            for _, i in ipairs(M.namespace(layer, startMarker, endMarker)) do
                seen[layer.names[i]] = true
            end
        end
        for n in pairs(seen) do
            local i = wad.byName[n]
            if i ~= nil then result[#result + 1] = i end
        end
        return result
    end
    local start
    for i = 1, wad.count do
        if wad.names[i] == startMarker then start = i break end
    end
    if start == nil then
        for i = 1, wad.count do
            if wad.names[i] == "P" .. startMarker then start = i break end
        end
    end
    local result = {}
    if start == nil then return result end
    for i = start + 1, wad.count do
        local n = wad.names[i]
        if n == endMarker then break end
        if not (n:match("_START$") or n:match("_END$")) and wad.sizes[i] ~= 0 then
            result[#result + 1] = i
        end
    end
    return result
end

----------------------------------------------------------------------
-- one map
----------------------------------------------------------------------

local function lumpOf(wad, mapName, lumpName, optional)
    local i = M.findMapLump(wad, mapName, lumpName)
    if i == nil then
        if optional then return "" end
        error("map " .. mapName .. " is missing " .. lumpName)
    end
    return M.readIndex(wad, i)
end

-- Parses one map into arrays. Indices are 0-based, as in the WAD, so that every
-- number in the data (a vertex number, a sidedef number) can be used unchanged
-- through the arrays' [i] field; counts are in .nVertices etc.
-- Vertex, linedef and the like are returned as parallel field arrays rather than
-- a table per record: a map has thousands, and parallel arrays are what the
-- geometry code walks anyway.
function M.loadMap(wad, mapName)
    mapName = mapName:upper()
    if M.findMapLump(wad, mapName, "VERTEXES") == nil then
        error("map " .. mapName .. " not found")
    end

    local map = { name = mapName }

    local s = lumpOf(wad, mapName, "VERTEXES")
    local n = #s // 4
    local vx, vy = {}, {}
    for i = 0, n - 1 do vx[i], vy[i] = unpack("<i2i2", s, i * 4 + 1) end
    map.vx, map.vy, map.nVertices = vx, vy, n

    s = lumpOf(wad, mapName, "LINEDEFS")
    n = #s // 14
    local l = { v1 = {}, v2 = {}, flags = {}, special = {}, tag = {}, right = {}, left = {} }
    for i = 0, n - 1 do
        l.v1[i], l.v2[i], l.flags[i], l.special[i], l.tag[i], l.right[i], l.left[i] =
            unpack("<I2I2I2I2I2I2I2", s, i * 14 + 1)
    end
    map.line, map.nLines = l, n

    s = lumpOf(wad, mapName, "SIDEDEFS")
    n = #s // 30
    local sd = { ox = {}, oy = {}, upper = {}, lower = {}, middle = {}, sector = {} }
    for i = 0, n - 1 do
        local ox, oy, up, lo, mid, sec = unpack("<i2i2c8c8c8I2", s, i * 30 + 1)
        sd.ox[i], sd.oy[i] = ox, oy
        sd.upper[i], sd.lower[i], sd.middle[i] = name8(up), name8(lo), name8(mid)
        sd.sector[i] = sec
    end
    map.side, map.nSides = sd, n

    s = lumpOf(wad, mapName, "SECTORS")
    n = #s // 26
    local sc = { floor = {}, ceiling = {}, floorTex = {}, ceilTex = {}, light = {}, special = {}, tag = {} }
    for i = 0, n - 1 do
        local fh, ch, ft, ct, light, special, tag = unpack("<i2i2c8c8i2I2I2", s, i * 26 + 1)
        sc.floor[i], sc.ceiling[i] = fh, ch
        sc.floorTex[i], sc.ceilTex[i] = name8(ft), name8(ct)
        sc.light[i], sc.special[i], sc.tag[i] = light, special, tag
    end
    map.sector, map.nSectors = sc, n

    s = lumpOf(wad, mapName, "THINGS")
    n = #s // 10
    local th = { x = {}, y = {}, angle = {}, type = {}, flags = {} }
    for i = 0, n - 1 do
        th.x[i], th.y[i], th.angle[i], th.type[i], th.flags[i] = unpack("<i2i2i2I2I2", s, i * 10 + 1)
    end
    map.thing, map.nThings = th, n

    s = lumpOf(wad, mapName, "SEGS", true)
    n = #s // 12
    local sg = { v1 = {}, v2 = {}, angle = {}, line = {}, side = {}, offset = {} }
    for i = 0, n - 1 do
        sg.v1[i], sg.v2[i], sg.angle[i], sg.line[i], sg.side[i], sg.offset[i] =
            unpack("<I2I2i2I2I2i2", s, i * 12 + 1)
    end
    map.seg, map.nSegs = sg, n

    s = lumpOf(wad, mapName, "SSECTORS", true)
    n = #s // 4
    local ss = { count = {}, first = {} }
    for i = 0, n - 1 do ss.count[i], ss.first[i] = unpack("<I2I2", s, i * 4 + 1) end
    map.sub, map.nSubs = ss, n

    s = lumpOf(wad, mapName, "NODES", true)
    n = #s // 28
    local nd = { x = {}, y = {}, dx = {}, dy = {}, right = {}, left = {} }
    for i = 0, n - 1 do
        local x, y, dx, dy = unpack("<i2i2i2i2", s, i * 28 + 1)
        nd.x[i], nd.y[i], nd.dx[i], nd.dy[i] = x, y, dx, dy
        -- 8 int16 of bounding boxes follow, then the two children
        nd.right[i], nd.left[i] = unpack("<I2I2", s, i * 28 + 25)
    end
    map.node, map.nNodes = nd, n

    -- Sanity: the same cross-checks DoomMap.Validate makes.
    for i = 0, map.nLines - 1 do
        if l.v1[i] >= map.nVertices or l.v2[i] >= map.nVertices then
            error("linedef " .. i .. " references a vertex out of range")
        end
        if l.right[i] ~= 0xFFFF and l.right[i] >= map.nSides then
            error("linedef " .. i .. " right sidedef out of range")
        end
        if l.left[i] ~= 0xFFFF and l.left[i] >= map.nSides then
            error("linedef " .. i .. " left sidedef out of range")
        end
    end
    for i = 0, map.nSides - 1 do
        if sd.sector[i] >= map.nSectors then error("sidedef " .. i .. " sector out of range") end
    end

    return map
end

M.NO_SIDE = 0xFFFF

-- The sector a subsector belongs to, through its first seg, or -1.
function M.subSectorSector(map, ssi)
    if map.sub.count[ssi] == 0 then return -1 end
    local seg = map.sub.first[ssi]
    local ld = map.seg.line[seg]
    local sdi = (map.seg.side[seg] == 0) and map.line.right[ld] or map.line.left[ld]
    if sdi == 0xFFFF then return -1 end
    return map.side.sector[sdi]
end

function M.bounds(map)
    if map.nVertices == 0 then return 0, 0, 0, 0 end
    local minX, minY, maxX, maxY = math.huge, math.huge, -math.huge, -math.huge
    for i = 0, map.nVertices - 1 do
        local x, y = map.vx[i], map.vy[i]
        if x < minX then minX = x end
        if y < minY then minY = y end
        if x > maxX then maxX = x end
        if y > maxY then maxY = y end
    end
    return minX, minY, maxX, maxY
end

return M
