-- ETMR · Оконное приложение «Счётчик»
-- Window-режим: UI собран в Unity, Lua = только логика.
--
-- self = текущий LuaBehaviour (как this в C# MonoBehaviour)
-- self.gameObject, self.transform — стандартные Unity-свойства
-- self:GetComponent("TypeName") — как в C#
--
-- ИНЪЕКЦИИ (вкладка Injections на LuaBehaviour):
--   Инъекции = как public поля в C#. Перетаскиваешь объекты в инспекторе,
--   в Lua они доступны как переменные по имени.
--
--   valueText : GameObject с TextMeshProUGUI (большое число)
--   autoText  : GameObject с TextMeshProUGUI (подпись кнопки Auto)
--
-- КНОПКИ (на каждой компонент LuaUIButton → Function / Argument):
--   [ + ]   Function=onChange      Argument=1
--   [ - ]   Function=onChange      Argument=-1
--   [Reset] Function=onReset
--   [Auto]  Function=onToggleAuto

local count   = 0
local autoOn  = false
local timerId = nil

-- Кэш компонентов (как GetComponent<T> в Start() в C#)
local valueTMP
local autoTMP

local function render()
    valueTMP.text = tostring(count)
    autoTMP.text = autoOn and "Auto: ON" or "Auto: OFF"
end

-- Вызывается при инициализации (как Start в C#)
function start()
    -- Получаем TMP-компоненты через GetComponent, как в C#
    valueTMP = valueText:GetComponent("TextMeshProUGUI")
    autoTMP  = autoText:GetComponent("TextMeshProUGUI")

    count, autoOn = 0, false
    render()
    EMRAPI:Log("[Counter] started")
end

-- +1 / -1 (arg приходит строкой из LuaUIButton)
function onChange(arg)
    count = count + (tonumber(arg) or 0)
    render()
end

function onReset()
    count = 0
    render()
end

function onToggleAuto()
    autoOn = not autoOn
    if autoOn then
        -- EMRAPI.Timer — методы через ДВОЕТОЧИЕ ":"
        timerId = EMRAPI.Timer:Repeat(1.0, function()
            count = count + 1
            render()
        end)
    elseif timerId then
        EMRAPI.Timer:Cancel(timerId)
        timerId = nil
    end
    render()
end

-- Вызывается при закрытии (как OnDestroy в C#)
function onDestroy()
    if timerId then EMRAPI.Timer:Cancel(timerId); timerId = nil end
    EMRAPI:Log("[Counter] closed")
end