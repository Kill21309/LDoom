-- ETMR DevApp · пример для LuaBehaviour (Scene-режим)
--
-- self = текущий LuaBehaviour (как this в C# MonoBehaviour)
-- self.gameObject, self.transform — доступны
-- self:GetComponent("TypeName") — как в C#
-- EMRAPI — глобальный API платформы
--
-- Жизненный цикл (как в Unity, нижний регистр):
--   start()       — аналог Start()
--   update()      — аналог Update()
--   onDestroy()   — аналог OnDestroy()
--   onEnable()    — аналог OnEnable()
--   onDisable()   — аналог OnDisable()

local cube
local btn
local clicks = 0
local t = 0

function start()
    -- Создаём объекты через EMRAPI (процедурный стиль)
    cube = EMRAPI.Scene:CreatePrimitive("cube")
    EMRAPI.Scene:SetPosition(cube, 0, 1, 3)
    EMRAPI.Scene:SetColor(cube, 0.2, 0.8, 0.4, 1)

    -- UI-кнопка с Lua-коллбэком
    clicks = 0
    btn = EMRAPI.UI:CreateButton(nil, "Tap me", function()
        clicks = clicks + 1
        EMRAPI:Log("[DevApp] clicked x" .. clicks)
        EMRAPI.Scene:SetColor(cube, math.random(), math.random(), math.random(), 1)
    end)

    EMRAPI:Log("[DevApp] started")
end

function update()
    t = t + EMRAPI.System:GetDeltaTime()
    if cube then
        EMRAPI.Scene:SetRotation(cube, 0, t * 30, 0)
    end
end

function onDestroy()
    EMRAPI:Log("[DevApp] destroyed")
end
