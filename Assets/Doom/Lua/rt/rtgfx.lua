-- Runtime graphics: the palette, wall textures built from patches, flats and
-- sprites, all as raw RGBA strings ready for Texture2D.LoadRawTextureData.
--
-- The Lua twin of Editor/Wad/DoomGraphics.cs. Nothing here touches Unity, so the
-- output can be compared byte for byte with what the C# side builds.
--
-- Rows come out bottom-up, as Unity wants them (Doom pictures are top-down), and
-- a pixel no patch covers is fully transparent, exactly as DoomGraphics does it.

local M = {}

local unpack = string.unpack
local byte = string.byte
local concat = table.concat

local TRANSPARENT = "\0\0\0\0"

-- name8 and the WAD helpers are passed in so this file does not need to know
-- where the reader lives. `over` is optional: truecolor images a PK3 mod
-- supplies (see DoomMods), as tables of name -> function returning
-- { w, h, rgba, holes, left, top }. `maxSize` caps a texture's larger side,
-- which is what the low-detail setting uses on a small phone GPU.
function M.new(WAD, wad, over, maxSize)
    local gfx = { WAD = WAD, wad = wad, over = over, maxSize = maxSize,
                  cache = {}, lumps = {} }

    -- PLAYPAL: 14 palettes of 256 RGB triples; palette 0 is the normal one. Each
    -- entry is kept as the four bytes of its pixel.
    local playpal = WAD.read(wad, "PLAYPAL")
    if playpal == nil or #playpal < 768 then error("PLAYPAL missing or too small") end
    local pal = {}
    for i = 0, 255 do
        local r, g, b = byte(playpal, i * 3 + 1, i * 3 + 3)
        pal[i] = string.char(r, g, b, 255)
    end
    gfx.palette = pal

    -- PNAMES: the patch names one WAD's textures refer to by number. A stacked
    -- WAD is read one layer at a time, because a mod's TEXTURE1 numbering is
    -- its own PNAMES and would mean different patches in the IWAD.
    local function patchNamesOf(w)
        local pnames = WAD.read(w, "PNAMES")
        local list = {}
        if pnames ~= nil and #pnames >= 4 then
            local count = unpack("<i4", pnames)
            if count < 0 or 4 + count * 8 > #pnames then error("PNAMES is damaged") end
            for i = 0, count - 1 do
                list[i] = WAD.name8(pnames:sub(5 + i * 8, 12 + i * 8))
            end
        end
        return list
    end

    -- TEXTURE1 then TEXTURE2; a later definition of a name replaces an earlier
    -- one. `keep` means a definition already present stays: the layers are read
    -- from the last (the mod) to the first, so the later file wins.
    local defs = {}
    local defCount = 0
    local function loadDefs(w, lumpName, names, keep)
        local data = WAD.read(w, lumpName)
        if data == nil or #data < 4 then return end
        local num = unpack("<i4", data)
        if num < 0 or 4 + num * 4 > #data then error(lumpName .. " is damaged") end
        for i = 0, num - 1 do
            local off = unpack("<i4", data, 5 + i * 4)
            if off >= 0 and off + 22 <= #data then
                local name = WAD.name8(data:sub(off + 1, off + 8))
                if not keep or defs[name] == nil then
                    local w2, h = unpack("<i2i2", data, off + 13)
                    local patchCount = unpack("<i2", data, off + 21)
                    if patchCount < 0 then patchCount = 0 end
                    local patches = {}
                    for p = 0, patchCount - 1 do
                        local po = off + 22 + p * 10
                        if po + 10 > #data then break end
                        local ox, oy, pi = unpack("<i2i2i2", data, po + 1)
                        local patchName = names[pi & 0xFFFF]
                        if patchName ~= nil then
                            patches[#patches + 1] = { ox, oy, patchName }
                        end
                    end
                    if defs[name] == nil then defCount = defCount + 1 end
                    defs[name] = { name = name, w = w2, h = h, patches = patches }
                end
            end
        end
    end
    if wad.stacked then
        -- Later layers first; inside one, TEXTURE2 wins over TEXTURE1, as it
        -- does when a single WAD is read.
        for li = #wad.layers, 1, -1 do
            local layer = wad.layers[li]
            local names = patchNamesOf(layer)
            loadDefs(layer, "TEXTURE2", names, true)
            loadDefs(layer, "TEXTURE1", names, true)
        end
    else
        local names = patchNamesOf(wad)
        loadDefs(wad, "TEXTURE1", names, false)
        loadDefs(wad, "TEXTURE2", names, false)
    end
    gfx.defs, gfx.defCount = defs, defCount

    local function nameSet(first, last, altFirst, altLast)
        local set, n = {}, 0
        local list = WAD.namespace(wad, first, last)
        if #list == 0 and altFirst then list = WAD.namespace(wad, altFirst, altLast) end
        for _, i in ipairs(list) do set[wad.names[i]] = true n = n + 1 end
        return set, n
    end
    gfx.flats, gfx.flatCount = nameSet("F_START", "F_END", "FF_START", "FF_END")
    gfx.sprites, gfx.spriteCount = nameSet("S_START", "S_END", "SS_START", "SS_END")

    return gfx
end

----------------------------------------------------------------------
-- queries
----------------------------------------------------------------------

function M.hasTexture(gfx, name)
    return name ~= nil and name ~= "" and gfx.defs[name] ~= nil
end

function M.hasFlat(gfx, name)
    return name ~= nil and name ~= "" and gfx.flats[name] == true
end

function M.hasSprite(gfx, name)
    return name ~= nil and name ~= "" and gfx.sprites[name] == true
end

function M.textureDef(gfx, name)
    return gfx.defs[name]
end

----------------------------------------------------------------------
-- pictures
----------------------------------------------------------------------

-- Writes one patch's pixels into a w x h buffer of RGBA strings (or false where
-- nothing has been drawn). The picture format is column major: a table of
-- column offsets, then per column a run of posts
-- (topdelta, length, pad, pixels..., pad) ended by a topdelta of 0xFF.
local function blit(buf, w, h, data, ox, oy, pal)
    if #data < 8 then return end
    local pw, ph = unpack("<i2i2", data)
    if pw <= 0 or ph <= 0 or pw > 4096 or ph > 4096 then return end
    if 8 + pw * 4 > #data then return end

    local size = #data
    for x = 0, pw - 1 do
        local tx = ox + x
        if tx >= 0 and tx < w then
            local p = unpack("<i4", data, 9 + x * 4) + 1
            if p >= 1 and p <= size then
                while p + 1 <= size do
                    local top = byte(data, p)
                    if top == 0xFF then break end
                    local len = byte(data, p + 1)
                    p = p + 3                       -- topdelta, length, pad
                    for i = 0, len - 1 do
                        if p + i > size then break end
                        local py = top + i
                        if py >= 0 and py < ph then
                            local ty = oy + py
                            if ty >= 0 and ty < h then
                                buf[ty * w + tx] = pal[byte(data, p + i)]
                            end
                        end
                    end
                    p = p + len + 1                 -- pixels and trailing pad
                end
            end
        end
    end
end

-- A truecolor patch (a PNG from a PK3) into the same buffer. Its rows are
-- bottom-up from Unity, the buffer is top-down like a Doom picture.
local function blitRGBA(buf, w, h, tex, ox, oy)
    local tw, th = tex.w, tex.h
    for y = 0, th - 1 do
        local ty = oy + y
        if ty >= 0 and ty < h then
            local from = (th - 1 - y) * tw * 4
            for x = 0, tw - 1 do
                local tx = ox + x
                if tx >= 0 and tx < w then
                    local at = from + x * 4
                    local a = byte(tex.rgba, at + 4)
                    if a ~= nil and a > 0 then
                        buf[ty * w + tx] = tex.rgba:sub(at + 1, at + 4)
                    end
                end
            end
        end
    end
end

local function emptyBuffer(w, h)
    local buf = {}
    for i = 0, w * h - 1 do buf[i] = false end
    return buf
end

-- Palette indices to RGBA bytes, bottom row first. Returns the string and
-- whether any pixel was left transparent.
local function toRGBA(gfx, buf, w, h)
    local parts, n = {}, 0
    local holes = false
    for y = h - 1, 0, -1 do
        local row = y * w
        for x = 0, w - 1 do
            local px = buf[row + x]
            n = n + 1
            if px == false or px == nil then
                parts[n] = TRANSPARENT
                holes = true
            else
                parts[n] = px
            end
        end
    end
    return concat(parts), holes
end

-- Nearest-neighbour shrink, so a 256 x 128 wall texture costs a 64 x 32 one on
-- a phone. The rows stay bottom-up, as Unity wants them.
local function limit(gfx, tex)
    local max = gfx.maxSize
    if max == nil or max <= 0 or tex.w <= max and tex.h <= max then return tex end
    local w, h = tex.w, tex.h
    local side = w > h and w or h
    local nw = math.max(1, math.floor(w * max / side + 0.5))
    local nh = math.max(1, math.floor(h * max / side + 0.5))
    local parts, n = {}, 0
    for y = nh - 1, 0, -1 do
        local sy = math.floor((y + 0.5) * h / nh)
        if sy >= h then sy = h - 1 end
        local row = sy * w
        for x = 0, nw - 1 do
            local sx = math.floor((x + 0.5) * w / nw)
            if sx >= w then sx = w - 1 end
            n = n + 1
            local at = (row + sx) * 4
            parts[n] = tex.rgba:sub(at + 1, at + 4)
        end
    end
    -- w0 and h0 are the size in Doom units the picture keeps on screen: a
    -- shrink costs sharpness, not the sprite's size in the world.
    return { w = nw, h = nh, w0 = tex.w0 or w, h0 = tex.h0 or h,
             rgba = concat(parts), holes = tex.holes,
             left = tex.left, top = tex.top }
end


-- A standalone picture lump (a sprite, a menu graphic) as palette indices with
-- its offsets, or nil.
function M.picture(gfx, name)
    local data = M.read(gfx, name)
    if data == nil or #data < 8 then return nil end
    local w, h, left, top = unpack("<i2i2i2i2", data)
    if w <= 0 or h <= 0 or w > 4096 or h > 4096 then return nil end
    local buf = emptyBuffer(w, h)
    blit(buf, w, h, data, 0, 0, gfx.palette)
    return { w = w, h = h, left = left, top = top, buf = buf }
end

-- A lump's bytes, kept: the same patch serves many textures.
function M.read(gfx, name)
    local cached = gfx.lumps[name]
    if cached ~= nil then return cached or nil end

    local wad = gfx.wad
    local i = wad.byName[name]
    if i == nil then
        gfx.lumps[name] = false
        return nil
    end
    local data = gfx.WAD.readIndex(wad, i)
    gfx.lumps[name] = data
    return data
end

----------------------------------------------------------------------
-- textures
----------------------------------------------------------------------

-- A truecolor image a mod supplies under this name, or nil. The providers live
-- in doom.lua (they decode PNGs out of a PK3), so this file stays free of C#.
local function override(gfx, kind, name)
    local list = gfx.over
    if list == nil then return nil end
    local group = list[kind]
    local get = group ~= nil and group[name]
    if get == nil then return nil end
    local ok, tex = pcall(get)
    if not ok or tex == nil then return nil end
    return tex
end

-- A wall texture composed from its patches, or nil for the sky, "-" and a name
-- the WAD does not define. Returns { w, h, rgba, holes }.
function M.wallTexture(gfx, name)
    if name == nil or name == "" or name == "-" or name == "F_SKY1" then return nil end

    local key = "W:" .. name
    local cached = gfx.cache[key]
    if cached ~= nil then return cached or nil end

    -- A PK3 may define the texture itself (textures/<NAME>.png): it then wins
    -- over the patch composition the IWAD's TEXTURE1 describes.
    local over = override(gfx, "textures", name)
    if over ~= nil then
        over = limit(gfx, over)
        gfx.cache[key] = over
        return over
    end

    local def = gfx.defs[name]
    if def == nil or def.w <= 0 or def.h <= 0 then
        gfx.cache[key] = false
        return nil
    end

    local w, h = def.w, def.h
    local buf = emptyBuffer(w, h)
    for _, p in ipairs(def.patches) do
        local patchName = p[3]
        if patchName ~= nil then
            local patch = override(gfx, "patches", patchName)
            if patch ~= nil then
                blitRGBA(buf, w, h, patch, p[1], p[2])
            else
                local data = M.read(gfx, patchName)
                if data ~= nil then blit(buf, w, h, data, p[1], p[2], gfx.palette) end
            end
        end
    end

    local rgba, holes = toRGBA(gfx, buf, w, h)
    local tex = limit(gfx, { w = w, h = h, rgba = rgba, holes = holes })
    gfx.cache[key] = tex
    return tex
end

-- A 64 x 64 flat: raw palette indices with no header.
function M.flat(gfx, name)
    if name == nil or name == "" or name == "-" or name == "F_SKY1" then return nil end

    local key = "F:" .. name
    local cached = gfx.cache[key]
    if cached ~= nil then return cached or nil end

    local over = override(gfx, "flats", name)
    if over ~= nil then
        over = limit(gfx, over)
        gfx.cache[key] = over
        return over
    end

    local data = M.read(gfx, name)
    if data == nil or #data < 4096 then
        gfx.cache[key] = false
        return nil
    end

    local buf = {}
    for i = 0, 4095 do buf[i] = gfx.palette[byte(data, i + 1)] end
    local rgba, holes = toRGBA(gfx, buf, 64, 64)
    local tex = limit(gfx, { w = 64, h = 64, rgba = rgba, holes = holes })
    gfx.cache[key] = tex
    return tex
end

-- A sprite or other picture lump as a texture, with its placement offsets.
function M.sprite(gfx, name)
    if name == nil or name == "" then return nil end

    local key = "S:" .. name
    local cached = gfx.cache[key]
    if cached ~= nil then return cached or nil end

    local over = override(gfx, "sprites", name)
    if over ~= nil then
        over = limit(gfx, over)
        gfx.cache[key] = over
        return over
    end

    local pic = M.picture(gfx, name)
    if pic == nil then
        gfx.cache[key] = false
        return nil
    end
    local rgba, holes = toRGBA(gfx, pic.buf, pic.w, pic.h)
    local tex = limit(gfx, { w = pic.w, h = pic.h, rgba = rgba, holes = holes,
                             left = pic.left, top = pic.top })
    gfx.cache[key] = tex
    return tex
end

return M
