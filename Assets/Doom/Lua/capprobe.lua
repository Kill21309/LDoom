-- Doom capability probe.
--
-- Not the game. The question it answers: can the app build a level from a WAD
-- file at runtime, on the phone, in Lua? That needs five things that the
-- documentation does not settle, so each is tried and its outcome written to
-- the log (every line starts with [Cap]):
--   1. Where files live: the paths the app can see, and what is in them.
--   2. Reading a file, and how fast a byte can be read from Lua.
--   3. Building a mesh from Lua lists, the way a level's walls would be.
--   4. Giving that mesh a collider, which walking on it needs.
--   5. Building a texture from raw bytes, and finding a shader for it.
-- Every step is guarded, so one failure does not hide the ones after it.

local Vector3 = CS.UnityEngine.Vector3
local Vector2 = CS.UnityEngine.Vector2
local Color = CS.UnityEngine.Color

local function log(text)
    EMRAPI:Log("[Cap] " .. text)
end

-- Runs one step and writes how it went; returns the step's result when it worked.
local function try(label, fn)
    local ok, res = pcall(fn)
    if ok then
        log(label .. ": ok" .. ((res ~= nil) and (" -> " .. tostring(res)) or ""))
        return true, res
    end
    log(label .. ": FAILED -> " .. tostring(res))
    return false, nil
end

local IO = CS.System.IO

----------------------------------------------------------------------
-- 1. paths
----------------------------------------------------------------------

local function listDir(dir, depth, indent)
    local ok, entries = pcall(function() return IO.Directory.GetFileSystemEntries(dir) end)
    if not ok then
        log(indent .. dir .. " (unreadable: " .. tostring(entries) .. ")")
        return
    end
    local n = entries.Length
    for i = 0, math.min(n, 25) - 1 do
        local path = entries[i]
        local isDir = IO.Directory.Exists(path)
        local size = ""
        if not isDir then
            local okSize, len = pcall(function() return IO.FileInfo(path).Length end)
            if okSize then size = " (" .. tostring(len) .. " B)" end
        end
        log(indent .. (isDir and "[dir] " or "") .. path .. size)
        if isDir and depth > 1 then listDir(path, depth - 1, indent .. "  ") end
    end
    if n > 25 then log(indent .. "... and " .. (n - 25) .. " more in " .. dir) end
end

local function testPaths()
    local App = CS.UnityEngine.Application
    local roots = {}
    for _, name in ipairs({ "persistentDataPath", "dataPath", "streamingAssetsPath", "temporaryCachePath" }) do
        local ok, path = pcall(function() return App[name] end)
        log("Application." .. name .. " = " .. (ok and tostring(path) or ("unavailable " .. tostring(path))))
        if ok and path ~= nil then roots[name] = path end
    end

    if roots.persistentDataPath ~= nil then
        log("-- contents of persistentDataPath, two levels")
        listDir(roots.persistentDataPath, 2, "  ")

        -- Where did the platform put this app's own loose files? The sounds
        -- of the game are the same kind of file a WAD would be.
        for _, pattern in ipairs({ "*.wav", "*.wad", "app.json", "*.emrd", "*.lua" }) do
            local ok, found = pcall(function()
                return IO.Directory.GetFiles(roots.persistentDataPath, pattern,
                                             IO.SearchOption.AllDirectories)
            end)
            if ok then
                log("search " .. pattern .. " under persistentDataPath: " .. found.Length .. " found")
                for i = 0, math.min(found.Length, 4) - 1 do log("  " .. found[i]) end
            else
                log("search " .. pattern .. " failed: " .. tostring(found))
            end
        end
    end
    return roots
end

----------------------------------------------------------------------
-- 2. reading a file, and the cost of a byte
----------------------------------------------------------------------

local function testFiles(roots)
    local dir = roots.persistentDataPath or roots.temporaryCachePath
    if dir == nil then log("no writable directory to test in") return end
    local path = IO.Path.Combine(dir, "cap_probe.bin")

    local okWrite = try("write 1 MB test file", function()
        IO.File.WriteAllText(path, string.rep("ABCDEFGH", 131072))
        return IO.FileInfo(path).Length .. " B"
    end)
    if not okWrite then return end

    local okRead, bytes = try("read it back with File.ReadAllBytes", function()
        return IO.File.ReadAllBytes(path).Length .. " bytes"
    end)
    if not okRead then return end

    local data = IO.File.ReadAllBytes(path)

    -- How fast can Lua walk a byte array? A WAD is tens of megabytes, a level
    -- a few hundred kilobytes of it, so this sets what is feasible.
    local t0 = EMRAPI.System:GetTime()
    local sum = 0
    for i = 0, 99999 do sum = sum + data[i] end
    local dt = EMRAPI.System:GetTime() - t0
    log(string.format("data[i] x100000: %.3f s (%.0f bytes/s), sum=%d", dt, dt > 0 and 100000 / dt or 0, sum))

    t0 = EMRAPI.System:GetTime()
    local BC = CS.System.BitConverter
    local acc = 0
    for i = 0, 49999 do acc = acc + BC.ToInt32(data, i * 4) % 7 end
    dt = EMRAPI.System:GetTime() - t0
    log(string.format("BitConverter.ToInt32 x50000: %.3f s (%.0f reads/s)", dt, dt > 0 and 50000 / dt or 0))

    -- Bulk copy into a Lua string would be the fast way for a texture: is
    -- there a route from a byte[] to a Lua string that keeps every byte?
    try("Convert.ToBase64String of 3000 bytes", function()
        return #CS.System.Convert.ToBase64String(data, 0, 3000) .. " chars"
    end)
    -- Bytes above 127 are the problem with a binary format: do they survive
    -- the trip between a Lua string and a byte array?
    local path2 = IO.Path.Combine(dir, "cap_probe2.bin")
    try("WriteAllBytes from a Lua string holding bytes above 127", function()
        IO.File.WriteAllBytes(path2, "\128\255\200\0\1")
        local b = IO.File.ReadAllBytes(path2)
        return b.Length .. " bytes: " .. b[0] .. "," .. b[1] .. "," .. b[2] .. "," .. b[3] .. "," .. b[4]
    end)
    try("Latin1 GetString of those bytes (5 chars in, how many bytes come out)", function()
        local b = IO.File.ReadAllBytes(path2)
        local s = CS.System.Text.Encoding.GetEncoding("iso-8859-1"):GetString(b, 0, 5)
        return #s .. " bytes, first=" .. tostring(s:byte(1)) .. "," .. tostring(s:byte(2))
    end)
    pcall(function() IO.File.Delete(path2) end)

    pcall(function() IO.File.Delete(path) end)
end

----------------------------------------------------------------------
-- 3 and 4. a mesh and its collider
----------------------------------------------------------------------

local function listOf(typeName)
    return CS.System.Collections.Generic["List`1[" .. typeName .. "]"]()
end

local function testMesh()
    local go
    local okGo = try("create a quad object", function()
        go = EMRAPI.Scene:CreatePrimitive("quad")
        EMRAPI.Scene:SetPosition(go, 0, -50, 0)
        return go.name
    end)
    if not okGo then return end

    local mesh
    try("new Mesh()", function()
        mesh = CS.UnityEngine.Mesh()
        return tostring(mesh)
    end)
    if mesh == nil then return end

    -- Two triangles, a floor tile of 2 m.
    local okLists = try("List<Vector3>, List<int>, List<Vector2>, List<Color>", function()
        local verts = listOf("UnityEngine.Vector3")
        verts:Add(Vector3(-1, 0, -1)); verts:Add(Vector3(-1, 0, 1))
        verts:Add(Vector3(1, 0, 1)); verts:Add(Vector3(1, 0, -1))
        local tris = listOf("System.Int32")
        for _, v in ipairs({ 0, 1, 2, 0, 2, 3 }) do tris:Add(v) end
        local uvs = listOf("UnityEngine.Vector2")
        uvs:Add(Vector2(0, 0)); uvs:Add(Vector2(0, 1)); uvs:Add(Vector2(1, 1)); uvs:Add(Vector2(1, 0))
        local cols = listOf("UnityEngine.Color")
        for _ = 1, 4 do cols:Add(Color(1, 1, 1, 1)) end

        mesh:SetVertices(verts)
        mesh:SetTriangles(tris, 0)
        mesh:SetUVs(0, uvs)
        mesh:SetColors(cols)
        mesh:RecalculateBounds()
        mesh:RecalculateNormals()
        return mesh.vertexCount .. " vertices, " .. mesh.triangles.Length .. " triangle indices"
    end)

    -- A second way, if the lists were refused: hand the arrays over directly.
    if not okLists then
        try("mesh.vertices = Lua table", function()
            mesh.vertices = { Vector3(-1, 0, -1), Vector3(-1, 0, 1), Vector3(1, 0, 1), Vector3(1, 0, -1) }
            mesh.triangles = { 0, 1, 2, 0, 2, 3 }
            return mesh.vertexCount .. " vertices"
        end)
    end

    try("assign it to the object's MeshFilter", function()
        local mf = go:GetComponent("MeshFilter")
        mf.sharedMesh = mesh
        return mf.sharedMesh.vertexCount .. " vertices on the filter"
    end)

    -- A collider is what walking on it needs.
    local collider
    try("AddComponent via typeof(MeshCollider)", function()
        collider = go:AddComponent(typeof(CS.UnityEngine.MeshCollider))
        return tostring(collider ~= nil)
    end)
    if collider == nil then
        try("AddComponent via the type table", function()
            collider = go:AddComponent(CS.UnityEngine.MeshCollider)
            return tostring(collider ~= nil)
        end)
    end
    if collider ~= nil then
        try("MeshCollider.sharedMesh = mesh", function()
            collider.sharedMesh = mesh
            return "set"
        end)
        try("a ray down onto the tile hits the collider", function()
            CS.UnityEngine.Physics.SyncTransforms()
            local hits = CS.UnityEngine.Physics.RaycastAll(Vector3(0, -40, 0), Vector3(0, -1, 0), 20.0)
            local mine = false
            for i = 0, hits.Length - 1 do
                if hits[i].collider == collider then mine = true end
            end
            return hits.Length .. " hits, mine=" .. tostring(mine)
        end)
    else
        try("fallback: EMRAPI.Scene:AddBoxCollider", function()
            return tostring(EMRAPI.Scene:AddBoxCollider(go) ~= nil)
        end)
    end

    return go, mesh
end

----------------------------------------------------------------------
-- 5. a texture from bytes, and a shader
----------------------------------------------------------------------

local function testTexture(go)
    local tex
    try("new Texture2D(4, 4, RGBA32)", function()
        tex = CS.UnityEngine.Texture2D(4, 4, CS.UnityEngine.TextureFormat.RGBA32, false)
        return tex.width .. "x" .. tex.height
    end)
    if tex == nil then return end

    try("LoadRawTextureData from a Lua string (64 bytes of opaque red)", function()
        tex:LoadRawTextureData(string.rep("\255\0\0\255", 16))
        tex:Apply()
        return "loaded"
    end)
    try("SetPixel x16 then Apply", function()
        for y = 0, 3 do for x = 0, 3 do tex:SetPixel(x, y, Color(0, 1, 0, 1)) end end
        tex:Apply()
        local p = tex:GetPixel(1, 1)
        return string.format("pixel(1,1)=%.1f,%.1f,%.1f", p.r, p.g, p.b)
    end)
    try("filterMode = Point", function()
        tex.filterMode = CS.UnityEngine.FilterMode.Point
        return tostring(tex.filterMode)
    end)

    -- Which shaders can be found at runtime? Instantiating the bundle's HUD
    -- first loads the materials, and with them their shaders.
    local hud
    try("load DoomVrHud from the bundle (pulls in Doom/HudUnlit)", function()
        hud = EMRAPI.Bundle:Instantiate("DoomVrHud")
        return tostring(hud ~= nil)
    end)
    local world
    try("load DoomWorld from the bundle (pulls in Doom/Unlit)", function()
        world = EMRAPI.Bundle:Instantiate("DoomWorld")
        return tostring(world ~= nil)
    end)
    for _, name in ipairs({ "Doom/Unlit", "Doom/HudUnlit", "Unlit/Texture", "Unlit/Color",
                            "Sprites/Default", "UI/Default", "Standard" }) do
        try("Shader.Find(" .. name .. ")", function()
            local sh = CS.UnityEngine.Shader.Find(name)
            return tostring(sh ~= nil and not sh:Equals(nil))
        end)
    end

    -- The materials the world already carries can be reused as they are:
    -- copying one is enough to put a runtime texture on a runtime mesh.
    if world ~= nil then
        try("copy a baked material and give it the runtime texture", function()
            local src = world.transform:GetChild(0):GetComponent("MeshRenderer").sharedMaterial
            local copy = CS.UnityEngine.Material(src)
            copy.mainTexture = tex
            local r = go:GetComponent("MeshRenderer")
            r.sharedMaterial = copy
            return "assigned, shader=" .. tostring(copy.shader.name)
        end)
    end

    if hud ~= nil then pcall(function() CS.UnityEngine.Object.Destroy(hud) end) end
    if world ~= nil then pcall(function() CS.UnityEngine.Object.Destroy(world) end) end
end

----------------------------------------------------------------------

function start()
    log("capability probe, platform=" .. tostring(EMRAPI.System:GetPlatform()))
    local roots = {}
    try("paths", function() roots = testPaths() return "done" end)
    try("files", function() testFiles(roots) return "done" end)

    local go
    local okMesh = try("mesh", function() go = testMesh() return "done" end)
    if go ~= nil then try("texture", function() testTexture(go) return "done" end) end

    if go ~= nil then pcall(function() CS.UnityEngine.Object.Destroy(go) end) end
    log("probe finished")
end

function update() end

function onDestroy() end
