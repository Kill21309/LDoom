-- Runtime level builder: turns the tables rtlevel.lua makes into Unity objects.
--
-- The level comes out shaped like the DoomWorld prefab the baker writes, because
-- doom.lua already knows how to run that: one child per owner object ("Static",
-- "F12", "C34", "SW14", "Masked", ...), item billboards "T<index>", and a
-- "Player" with a CharacterController and a "Camera" child.
--
-- One difference from the prefab: an owner with several textures is an empty
-- parent with one child per texture, rather than one mesh with a submesh per
-- texture. Assigning an array of materials from Lua is not something the device
-- has been shown to do; one mesh and one material per object needs nothing but
-- single assignments, and costs the same draw calls.
--
-- Everything Unity-specific is reached through CS, which a script has under
-- unsafe_execution. Materials are copies of two templates shipped in the bundle,
-- because Shader.Find cannot see the project's own shaders on the device.

local M = {}

local Vector3 = CS.UnityEngine.Vector3
local Vector2 = CS.UnityEngine.Vector2
local Color32 = CS.UnityEngine.Color32

local SCALE = 1.0 / 32.0
local EYE_ABOVE_CENTRE = (41 - 56 * 0.5) * SCALE      -- camera over the capsule's middle
local PLAYER_HEIGHT = 56 * SCALE
local PLAYER_RADIUS = 16 * SCALE

local function log(ctx, text)
    if ctx.log ~= nil then ctx.log(text) end
end

----------------------------------------------------------------------
-- textures and materials
----------------------------------------------------------------------

local function makeTexture(ctx, rgba, w, h)
    local tex = CS.UnityEngine.Texture2D(w, h, CS.UnityEngine.TextureFormat.RGBA32, false)
    tex:LoadRawTextureData(rgba)
    tex:Apply()
    tex.filterMode = CS.UnityEngine.FilterMode.Point
    tex.wrapMode = CS.UnityEngine.TextureWrapMode.Repeat
    return tex
end

-- A material for one texture: a copy of the solid or the cutout template with
-- the texture put on it. Cached, because a map names the same texture often.
local function materialFor(ctx, key, texInfo, cutout)
    local ckey = key .. (cutout and "|cut" or "|solid")
    local mat = ctx.materials[ckey]
    if mat ~= nil then return mat end

    local tex = ctx.textures[key]
    if tex == nil then
        tex = makeTexture(ctx, texInfo.rgba, texInfo.w, texInfo.h)
        ctx.textures[key] = tex
        ctx.owned[#ctx.owned + 1] = tex
    end
    mat = CS.UnityEngine.Material(cutout and ctx.cutoutTemplate or ctx.solidTemplate)
    mat.mainTexture = tex
    ctx.materials[ckey] = mat
    ctx.owned[#ctx.owned + 1] = mat
    return mat
end

-- The texture of a geometry group as { w, h, rgba, holes }, or nil when the WAD
-- has none (the group is then left out, as the baker leaves it out).
local function groupTexture(ctx, GFX, gfx, g)
    if g.tex == "\1BLOCK" then
        -- The invisible blocker slab: a 1x1 transparent image, so the cutout
        -- material draws nothing and the slab exists for its collider alone.
        return { w = 1, h = 1, rgba = "\0\0\0\0", holes = true }, "blocker"
    end
    local info = g.isFlat and GFX.flat(gfx, g.tex) or GFX.wallTexture(gfx, g.tex)
    if info == nil then return nil end
    return info, (g.isFlat and "F:" or "W:") .. g.tex
end

----------------------------------------------------------------------
-- meshes
----------------------------------------------------------------------

-- Triangles that are not slivers (cross product squared, in metres, as the baker
-- tests them), as a flat 0-based index table.
local function liveTriangles(g)
    local vx, vy, vz, t = g.vx, g.vy, g.vz, g.tris
    local out, n = {}, 0
    for i = 1, #t, 3 do
        local a, b, c = t[i], t[i + 1], t[i + 2]
        local ux, uy, uz = vx[b] - vx[a], vy[b] - vy[a], vz[b] - vz[a]
        local wx, wy, wz = vx[c] - vx[a], vy[c] - vy[a], vz[c] - vz[a]
        local cx, cy, cz = uy * wz - uz * wy, uz * wx - ux * wz, ux * wy - uy * wx
        if cx * cx + cy * cy + cz * cz >= 1e-10 then
            out[n + 1], out[n + 2], out[n + 3] = a, b, c
            n = n + 3
        end
    end
    return out, n // 3
end

-- Sets one array property from a table. Which spelling the device accepts is not
-- known in advance, so each option is tried once and the first that works is
-- remembered.
local function assignColors(ctx, mesh, g)
    local n = g.n
    if ctx.colorMode == "none" then return end

    local function colors32()
        local list = {}
        for i = 0, n - 1 do local c = g.c[i] list[i + 1] = Color32(c, c, c, 255) end
        mesh.colors32 = list
    end
    local function colors()
        local list = {}
        for i = 0, n - 1 do local c = g.c[i] / 255.0 list[i + 1] = CS.UnityEngine.Color(c, c, c, 1.0) end
        mesh.colors = list
    end

    if ctx.colorMode == "colors32" then colors32() return end
    if ctx.colorMode == "colors" then colors() return end

    local ok = pcall(colors32)
    if ok then ctx.colorMode = "colors32" return end
    ok = pcall(colors)
    if ok then ctx.colorMode = "colors" return end
    ctx.colorMode = "none"
    log(ctx, "vertex colours could not be set; the level will be drawn at full brightness")
end

local function buildMesh(ctx, g, tris)
    local n = g.n
    local mesh = CS.UnityEngine.Mesh()
    mesh.name = g.key

    local verts, uvs = {}, {}
    for i = 0, n - 1 do
        verts[i + 1] = Vector3(g.vx[i], g.vy[i], g.vz[i])
        uvs[i + 1] = Vector2(g.u[i], g.v[i])
    end
    if n > 65535 then mesh.indexFormat = CS.UnityEngine.Rendering.IndexFormat.UInt32 end
    mesh.vertices = verts
    mesh.uv = uvs
    assignColors(ctx, mesh, g)
    mesh.triangles = tris
    mesh:RecalculateBounds()
    ctx.owned[#ctx.owned + 1] = mesh
    return mesh
end

local function addRenderer(go, mesh, mat, solid)
    local filter = go:AddComponent(typeof(CS.UnityEngine.MeshFilter))
    filter.sharedMesh = mesh
    local renderer = go:AddComponent(typeof(CS.UnityEngine.MeshRenderer))
    renderer.sharedMaterial = mat
    renderer.shadowCastingMode = CS.UnityEngine.Rendering.ShadowCastingMode.Off
    renderer.receiveShadows = false
    if solid then
        local collider = go:AddComponent(typeof(CS.UnityEngine.MeshCollider))
        collider.sharedMesh = mesh
    end
end

----------------------------------------------------------------------
-- the whole level
----------------------------------------------------------------------

-- ctx: { solidTemplate, cutoutTemplate, log = function(text) }
-- Returns the root GameObject and a summary table.
function M.build(ctx, GFX, gfx, map, geo, level, name)
    ctx.textures, ctx.materials, ctx.owned = {}, {}, {}

    local root = CS.UnityEngine.GameObject(name)
    local rootTf = root.transform
    local stats = { owners = 0, groups = 0, triangles = 0, colliders = 0, items = 0 }

    -- Groups by owner, each owner's groups in a fixed order.
    local byOwner, ownerNames = {}, {}
    for _, key in ipairs(geo.groupOrder) do
        local g = geo.groups[key]
        if byOwner[g.owner] == nil then
            byOwner[g.owner] = {}
            ownerNames[#ownerNames + 1] = g.owner
        end
        local list = byOwner[g.owner]
        list[#list + 1] = g
    end
    table.sort(ownerNames)

    for _, owner in ipairs(ownerNames) do
        local parts = {}
        for _, g in ipairs(byOwner[owner]) do
            if #g.tris > 0 then
                local info, tkey = groupTexture(ctx, GFX, gfx, g)
                if info ~= nil then
                    local tris, count = liveTriangles(g)
                    if count > 0 then
                        parts[#parts + 1] = { g = g, info = info, tkey = tkey, tris = tris, count = count }
                    end
                end
            end
        end
        table.sort(parts, function(a, b) return a.g.key < b.g.key end)

        if #parts > 0 then
            stats.owners = stats.owners + 1
            local ownerGo = CS.UnityEngine.GameObject(owner)
            ownerGo.transform:SetParent(rootTf, false)

            -- One texture: the components sit on the owner itself, as they do on
            -- a switch wall, which the script finds by name and recolours.
            local single = (#parts == 1)
            for i, part in ipairs(parts) do
                local g = part.g
                local target = ownerGo
                if not single then
                    target = CS.UnityEngine.GameObject(owner .. "_" .. i)
                    target.transform:SetParent(ownerGo.transform, false)
                end
                local cutout = g.masked or part.info.holes
                local mat = materialFor(ctx, part.tkey, part.info, cutout)
                local mesh = buildMesh(ctx, g, part.tris)
                -- Passable masked middles (vines) are see-through in Doom and
                -- carry no collider; everything else is solid.
                local solid = owner ~= "Masked"
                addRenderer(target, mesh, mat, solid)
                if solid then stats.colliders = stats.colliders + 1 end
                stats.groups = stats.groups + 1
                stats.triangles = stats.triangles + part.count
            end
        end
    end

    -- The switch walls need to know their pressed texture's material, because the
    -- baked prefab carries it on a second submesh and this build does not.
    for _, s in ipairs(level.switches) do
        local tf = rootTf:Find(s.obj)
        if tf ~= nil and not tf:Equals(nil) then
            local onInfo = GFX.wallTexture(gfx, s.on)
            if onInfo ~= nil then
                s.onMaterial = materialFor(ctx, "W:" .. s.on, onInfo, onInfo.holes)
            end
        end
    end

    -- Items and monsters: a crossed pair of quads per thing, scaled to its
    -- sprite. A monster carries one child quad per animation frame and starts
    -- on the first; the script switches children as it moves and fights.
    if #level.things > 0 then
        local quad = M.thingQuad(ctx)
        local mquad = M.monsterQuad(ctx)
        for _, t in ipairs(level.things) do
            if t.kind == "monster" and t.frames ~= nil then
                local go = CS.UnityEngine.GameObject(t.obj)
                go.transform:SetParent(rootTf, false)
                go.transform.localPosition = Vector3(t.x * SCALE, t.floorZ * SCALE, t.y * SCALE)

                local cap = go:AddComponent(typeof(CS.UnityEngine.CapsuleCollider))
                cap.radius = (t.radius or 20) * SCALE
                cap.height = (t.height or 56) * SCALE
                cap.center = Vector3(0, cap.height * 0.5, 0)

                local shown = 0
                for f = 1, #t.frames do
                    local name = t.frames[f]
                    local info = GFX.sprite(gfx, name)
                    if info ~= nil then
                        local part = CS.UnityEngine.GameObject(name)
                        part.transform:SetParent(go.transform, false)
                        -- Anchor the sprite's own pixel (left, top) on the body
                        -- origin instead of centring the texture: CPOS walk
                        -- frames carry the body ~8 units off-centre, which made
                        -- the model jump sideways between walk/attack/death.
                        local w0, h0 = info.w0 or info.w, info.h0 or info.h
                        local kx = w0 / math.max(1, info.w or w0)
                        local ky = h0 / math.max(1, info.h or h0)
                        part.transform.localPosition = Vector3(
                            (w0 * 0.5 - (info.left or 0) * kx) * SCALE,
                            -(h0 - (info.top or 0) * ky) * SCALE, 0.0)
                        part.transform.localScale = Vector3(w0 * SCALE, h0 * SCALE, w0 * SCALE)
                        part:AddComponent(typeof(CS.UnityEngine.MeshFilter)).sharedMesh = mquad
                        local pr = part:AddComponent(typeof(CS.UnityEngine.MeshRenderer))
                        pr.sharedMaterial = materialFor(ctx, "S:" .. name, info, true)
                        pr.shadowCastingMode = CS.UnityEngine.Rendering.ShadowCastingMode.Off
                        pr.receiveShadows = false
                        shown = shown + 1
                        part:SetActive(shown == 1)
                    end
                end
                stats.monsters = (stats.monsters or 0) + 1
            else
                local info = GFX.sprite(gfx, t.sprite)
                if info ~= nil then
                    local go = CS.UnityEngine.GameObject(t.obj)
                    go.transform:SetParent(rootTf, false)
                    go.transform.localPosition = Vector3(t.x * SCALE, t.floorZ * SCALE, t.y * SCALE)
                    go.transform.localScale = Vector3((info.w0 or info.w) * SCALE,
                                                     (info.h0 or info.h) * SCALE,
                                                     (info.w0 or info.w) * SCALE)
                    local filter = go:AddComponent(typeof(CS.UnityEngine.MeshFilter))
                    filter.sharedMesh = quad
                    local renderer = go:AddComponent(typeof(CS.UnityEngine.MeshRenderer))
                    renderer.sharedMaterial = materialFor(ctx, "S:" .. t.sprite, info, true)
                    renderer.shadowCastingMode = CS.UnityEngine.Rendering.ShadowCastingMode.Off
                    renderer.receiveShadows = false
                    if t.dropOnly then
                        -- Only a template for a dead monster to clone.
                        go:SetActive(false)
                    else
                        stats.items = stats.items + 1
                    end
                end
            end
        end
    end

    -- The player: a capsule at the start, facing where the map says, with an
    -- empty "Camera" child at eye height (the script reads its height).
    local start = geo.playerStart or { 0, 41 * SCALE, 0 }
    local player = CS.UnityEngine.GameObject("Player")
    player.transform:SetParent(rootTf, false)
    player.transform.localPosition = Vector3(start[1], start[2] - EYE_ABOVE_CENTRE, start[3])
    player.transform.localEulerAngles = Vector3(0, 90 - (geo.playerAngle or 0), 0)

    local cc = player:AddComponent(typeof(CS.UnityEngine.CharacterController))
    cc.height = PLAYER_HEIGHT
    cc.radius = PLAYER_RADIUS
    cc.center = Vector3.zero
    cc.stepOffset = 0.0         -- the script steps; Unity's own step probe stops at 64-unit doors
    cc.slopeLimit = 60.0
    cc.skinWidth = PLAYER_RADIUS * 0.08
    cc.minMoveDistance = 0.0

    local cam = CS.UnityEngine.GameObject("Camera")
    cam.transform:SetParent(player.transform, false)
    cam.transform.localPosition = Vector3(0, EYE_ABOVE_CENTRE, 0)

    return root, stats
end

-- One panel standing on its origin, for monsters: the billboard turns the
-- body to the eye every frame, so a crossed partner only showed edge-on -
-- except its ends, which sliced through the wall behind a monster standing
-- close to it. Items keep the cross (they are not billboarded).
function M.monsterQuad(ctx)
    if ctx.mquad ~= nil then return ctx.mquad end
    local mesh = CS.UnityEngine.Mesh()
    mesh.name = "RtMonsterQuad"
    mesh.vertices = {
        Vector3(-0.5, 0, 0), Vector3(0.5, 0, 0), Vector3(0.5, 1, 0), Vector3(-0.5, 1, 0),
    }
    mesh.uv = {
        Vector2(0, 0), Vector2(1, 0), Vector2(1, 1), Vector2(0, 1),
    }
    mesh.triangles = { 0, 1, 2, 0, 2, 3 }
    mesh:RecalculateBounds()
    ctx.mquad = mesh
    ctx.owned[#ctx.owned + 1] = mesh
    return mesh
end

-- A unit crossed pair of quads standing on its origin, shared by every item.
function M.thingQuad(ctx)
    if ctx.quad ~= nil then return ctx.quad end
    local mesh = CS.UnityEngine.Mesh()
    mesh.name = "RtThingQuad"
    mesh.vertices = {
        Vector3(-0.5, 0, 0), Vector3(0.5, 0, 0), Vector3(0.5, 1, 0), Vector3(-0.5, 1, 0),
        Vector3(0, 0, -0.5), Vector3(0, 0, 0.5), Vector3(0, 1, 0.5), Vector3(0, 1, -0.5),
    }
    mesh.uv = {
        Vector2(0, 0), Vector2(1, 0), Vector2(1, 1), Vector2(0, 1),
        Vector2(0, 0), Vector2(1, 0), Vector2(1, 1), Vector2(0, 1),
    }
    mesh.triangles = { 0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7 }
    mesh:RecalculateBounds()
    ctx.quad = mesh
    ctx.owned[#ctx.owned + 1] = mesh
    return mesh
end

-- Hands back every texture, material and mesh a level made. A GameObject going
-- does not take these with it, and a level is rebuilt each time one is chosen.
function M.release(ctx)
    if ctx == nil or ctx.owned == nil then return 0 end
    local n = #ctx.owned
    for i = 1, n do
        pcall(function() CS.UnityEngine.Object.Destroy(ctx.owned[i]) end)
    end
    ctx.owned, ctx.textures, ctx.materials, ctx.quad, ctx.mquad = {}, {}, {}, nil, nil
    return n
end

return M
