-- Doom VR probe (scene mode, 3DoF).
--
-- Not the game: a throwaway script that answers what the platform does in
-- display "scene" before the real port is built on top of it. It loads the
-- same DoomWorld the window build uses, switches the platform's passthrough
-- off, fits the level around the head pose, and walks the player with the
-- gamepad stick along the gaze. A panel glued to the head prints the numbers
-- that matter, because on a phone there is no console to read:
--   * the tracking mode and whether the head position ever changes (3DoF),
--   * where the head, the world root and the platform camera really are,
--   * the frame rate.
--
-- The level is moved, never the viewer: the camera belongs to the platform,
-- so every frame the world root is placed so that the player's eye sits on
-- the head. Walking therefore slides the level past a fixed head.
--
-- Controls: left stick walks (forward and sideways along where you look),
-- A recentres so that the way you face now is the way the player faces.

local Input = CS.UnityEngine.Input
local KeyCode = CS.UnityEngine.KeyCode
local Vector3 = CS.UnityEngine.Vector3
local Physics = CS.UnityEngine.Physics

local DEG = 180.0 / math.pi
local RAD = math.pi / 180.0
local atan2 = math.atan2 or function(y, x) return math.atan(y, x) end

local WORLD_NAME = "DoomWorld"
local MOVE_SPEED = 4.0          -- metres per second at full stick
local DEADZONE = 0.2
local OVERLAY_EVERY = 0.25      -- seconds between text refreshes

-- Where the player's eye is pinned in the platform's tracking space: the
-- middle of the neck-model circle the head position draws (the log shows the
-- head riding a ~0.12 m circle round the origin as the gaze turns). The head
-- itself is NOT used for this: pinning the eye to the head would cancel the
-- platform's own head translation, and a nod would then feel like being pushed
-- back and up, because the parallax a real nod produces never arrives.
local ANCHOR_X, ANCHOR_Y, ANCHOR_Z = 0.0, 0.0, 0.0

local world, playerTf, controller
local eyeBase = 0.0             -- camera height above the capsule centre
local playerYaw = 0.0           -- the player's own heading in the world prefab
local worldYaw = 0.0            -- how far the world root is turned
local calibrated = false
local aWasDown = false

local panel, label, hudGo
local hudClock = 0.0
local overlayClock = 0.0
local fps = 0.0
local trackingMode = "?"
local platform = "?"
local headMoved = false
local firstHead = nil
local headSpan = 0.0

-- Which gamepad buttons are down, to see what the device really reports.
local buttonDown = {}
local function logButtons()
    for i = 0, 19 do
        local down = Input.GetKey(KeyCode.__CastFrom(330 + i))
        if down and not buttonDown[i] then
            EMRAPI:Log("[VrProbe] joystick button " .. i .. " down")
        end
        buttonDown[i] = down
    end
end

-- A missing component comes back as a wrapper, not nil, so both are tested.
local function present(c)
    return c ~= nil and not c:Equals(nil)
end

-- The status bar, menus and effects of the window build are C# components of
-- this project. If the platform's player does not contain them the prefabs
-- load but their scripts never run, so their textures are never assigned.
-- This reports whether the types exist on the device and what the HUD prefab
-- looks like once loaded.
local function probeProjectTypes()
    for _, name in ipairs({ "DoomHud", "DoomMenu", "DoomEffects" }) do
        local ok, res = pcall(function() return CS.DoomEtmr.Runtime[name] end)
        EMRAPI:Log("[VrProbe] type DoomEtmr.Runtime." .. name .. ": " ..
                   (ok and tostring(res) or ("unavailable (" .. tostring(res) .. ")")))
    end

    local ok, err = pcall(function()
        hudGo = EMRAPI.Bundle:Instantiate("DoomHud")
        if hudGo == nil then
            EMRAPI:Log("[VrProbe] DoomHud prefab: not in bundle")
            return
        end
        EMRAPI:Log("[VrProbe] DoomHud prefab loaded; checked again in a moment")
    end)
    if not ok then EMRAPI:LogWarning("[VrProbe] HUD probe failed: " .. tostring(err)) end
end

-- Runs a couple of seconds after start, once Update has had its chances to
-- hand the textures out. GetComponent needs the qualified name: the class
-- sits in a namespace, and a bare name finds nothing even when it is there.
local function checkHud()
    if hudGo == nil then return end
    local ok, err = pcall(function()
        local comp = hudGo:GetComponent("DoomEtmr.Runtime.DoomHud")
        EMRAPI:Log("[VrProbe] DoomHud component present: " .. tostring(present(comp)))

        local raws, withTexture = 0, 0
        local function walk(tf)
            local raw = tf:GetComponent("RawImage")
            if present(raw) then
                raws = raws + 1
                if present(raw.texture) then withTexture = withTexture + 1 end
            end
            for i = 0, tf.childCount - 1 do walk(tf:GetChild(i)) end
        end
        walk(hudGo.transform)
        EMRAPI:Log("[VrProbe] DoomHud RawImages: " .. raws .. ", with a texture: " .. withTexture ..
                   " (38 and 10 are what the prefab holds before any script runs)")
        EMRAPI.Scene:Destroy(hudGo)
    end)
    if not ok then EMRAPI:LogWarning("[VrProbe] HUD check failed: " .. tostring(err)) end
    hudGo = nil
end

local function deadzone(v)
    if v > DEADZONE then
        return (v - DEADZONE) / (1.0 - DEADZONE)
    elseif v < -DEADZONE then
        return (v + DEADZONE) / (1.0 - DEADZONE)
    end
    return 0.0
end

-- Head position and the heading of its gaze. The heading comes from the
-- forward vector of the quaternion, which is all a yaw-only fit needs.
local function readHead()
    local i = EMRAPI.Input
    local px, py, pz = i:GetHeadPositionX(), i:GetHeadPositionY(), i:GetHeadPositionZ()
    local qx, qy, qz, qw = i:GetHeadRotationX(), i:GetHeadRotationY(),
                           i:GetHeadRotationZ(), i:GetHeadRotationW()
    local fx = 2.0 * (qx * qz + qw * qy)
    local fz = 1.0 - 2.0 * (qx * qx + qy * qy)
    return px, py, pz, atan2(fx, fz) * DEG
end

-- Puts the world root where the player's eye lands on the anchor. A turn of
-- worldYaw about the vertical axis turns a local offset (x, z) into
-- (x cos + z sin, -x sin + z cos), which is what Unity does for Euler(0, a, 0).
local function placeWorld(hx, hy, hz)
    local lp = playerTf.localPosition
    local ex, ey, ez = lp.x, lp.y + eyeBase, lp.z
    local a = worldYaw * RAD
    local c, s = math.cos(a), math.sin(a)
    local ox = ex * c + ez * s
    local oz = -ex * s + ez * c

    world.transform.eulerAngles = Vector3(0.0, worldYaw, 0.0)
    world.transform.position = Vector3(hx - ox, hy - ey, hz - oz)
    -- The colliders moved with the root; the physics scene has to hear of it
    -- before the next move, or the capsule collides with where they were.
    Physics.SyncTransforms()
end

local function platformCameraText()
    local ok, text = pcall(function()
        local cam = CS.UnityEngine.Camera.main
        if cam == nil then return "none" end
        local p = cam.transform.position
        return string.format("%.2f %.2f %.2f", p.x, p.y, p.z)
    end)
    if ok then return text end
    return "err"
end

local function makeOverlay()
    if EMRAPI.UI == nil or EMRAPI.Scene == nil then return end
    local ok, err = pcall(function()
        panel = EMRAPI.UI:CreatePanel(0.7, 0.36)
        EMRAPI.UI:SetColor(panel, 0.0, 0.0, 0.0, 0.7)
        label = EMRAPI.UI:CreateText(panel, "vr probe")
        EMRAPI.UI:SetSize(label, 660, 330)
        EMRAPI.Scene:AttachToHeadAt(panel, 0.0, -0.25, 1.1)
    end)
    if not ok then
        EMRAPI:LogWarning("[VrProbe] overlay failed: " .. tostring(err))
        panel, label = nil, nil
    end
end

local function refreshOverlay(hx, hy, hz, hyaw, stickV, stickH)
    local rp = world.transform.position
    local lp = playerTf.localPosition
    local text = string.format(
        "%s  %s  %.0f fps\n" ..
        "head %.2f %.2f %.2f  moved=%s span=%.3f\n" ..
        "gaze yaw %.0f  world yaw %.0f\n" ..
        "root %.2f %.2f %.2f\n" ..
        "cam  %s\n" ..
        "player %.1f %.1f  stick %.2f %.2f",
        trackingMode, platform, fps,
        hx, hy, hz, tostring(headMoved), headSpan,
        hyaw, worldYaw,
        rp.x, rp.y, rp.z,
        platformCameraText(),
        lp.x / (1.0 / 32.0), lp.z / (1.0 / 32.0), stickV, stickH)

    if label ~= nil then
        pcall(function() EMRAPI.UI:SetText(label, text) end)
    end
    EMRAPI:Log("[VrProbe] " .. string.gsub(text, "\n", " | "))
end

function start()
    trackingMode = EMRAPI.System:GetTrackingMode()
    platform = EMRAPI.System:GetPlatform()
    EMRAPI:Log("[VrProbe] tracking=" .. tostring(trackingMode) .. " platform=" .. tostring(platform))

    -- Full immersion: no camera image behind the level. Undone by the
    -- platform when the app closes, and explicitly in onDestroy.
    if EMRAPI.Camera ~= nil then EMRAPI.Camera:SetBackground("hide") end

    world = EMRAPI.Bundle:Instantiate(WORLD_NAME)
    if world == nil then
        EMRAPI:LogError("[VrProbe] prefab missing from bundle: " .. WORLD_NAME)
        return
    end

    local root = world.transform
    EMRAPI:Log("[VrProbe] world parent: " ..
               (root.parent ~= nil and root.parent.name or "none"))

    playerTf = root:Find("Player")
    if playerTf == nil then
        EMRAPI:LogError("[VrProbe] Player not found in " .. WORLD_NAME)
        world = nil
        return
    end
    controller = playerTf:GetComponent("CharacterController")

    -- The world's own camera draws into a RenderTexture meant for the window;
    -- here the platform's camera does the drawing, so this one is switched off.
    local camTf = playerTf:Find("Camera")
    if camTf ~= nil then
        eyeBase = camTf.localPosition.y
        camTf.gameObject:SetActive(false)
    end

    playerYaw = playerTf.localEulerAngles.y
    makeOverlay()
    probeProjectTypes()
    EMRAPI:Log("[VrProbe] ready, player local " .. tostring(playerTf.localPosition))
end

function update()
    if world == nil or playerTf == nil then return end

    local dt = EMRAPI.System:GetDeltaTime()
    if dt > 0.0 then
        local now = 1.0 / dt
        fps = (fps == 0.0) and now or (fps * 0.9 + now * 0.1)
    end

    local hx, hy, hz, hyaw = readHead()

    -- 3DoF should report a head that never leaves its place. Whatever it
    -- reports, the spread from the first sample is shown.
    if firstHead == nil then
        firstHead = { hx, hy, hz }
    else
        local d = math.abs(hx - firstHead[1]) + math.abs(hy - firstHead[2]) +
                  math.abs(hz - firstHead[3])
        if d > headSpan then headSpan = d end
        if d > 0.01 then headMoved = true end
    end

    -- Face the way the player faces on the first frame, and again whenever A
    -- goes down.
    logButtons()
    local aDown = Input.GetKey(KeyCode.__CastFrom(330))
    if not calibrated or (aDown and not aWasDown) then
        worldYaw = hyaw - playerYaw
        calibrated = true
    end
    aWasDown = aDown

    -- The stick walks along the gaze: forward is where the head points,
    -- sideways is to its right, both in world space.
    local v = deadzone(Input.GetAxisRaw("Vertical"))
    local h = deadzone(Input.GetAxisRaw("Horizontal"))
    if controller ~= nil then
        local a = hyaw * RAD
        local vx = (math.sin(a) * v + math.cos(a) * h) * MOVE_SPEED
        local vz = (math.cos(a) * v - math.sin(a) * h) * MOVE_SPEED
        -- SimpleMove applies gravity itself, so a standing player still falls
        -- onto the floor.
        controller:SimpleMove(Vector3(vx, 0.0, vz))
    end

    placeWorld(ANCHOR_X, ANCHOR_Y, ANCHOR_Z)

    if hudGo ~= nil then
        hudClock = hudClock + dt
        if hudClock >= 2.0 then checkHud() end
    end

    overlayClock = overlayClock + dt
    if overlayClock >= OVERLAY_EVERY then
        overlayClock = 0.0
        refreshOverlay(hx, hy, hz, hyaw, v, h)
    end
end

function onDestroy()
    if EMRAPI.Camera ~= nil then EMRAPI.Camera:Reset() end
    if panel ~= nil then pcall(function() EMRAPI.UI:Destroy(panel) end) end
    if world ~= nil then EMRAPI.Scene:Destroy(world) end
    world, playerTf, controller = nil, nil, nil
end
