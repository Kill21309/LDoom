-- ETMR Sandbox · спавнер физических кубиков
-- Вешается как TextAsset на LuaBehaviour (поле "Lua Script").
--
-- Инъекция на LuaBehaviour (вкладка Injections в инспекторе):
--   cubePrefab : GameObject  — префаб кубика с Rigidbody + Collider + материалом.
--                              ВСЯ физика и вид настраиваются в Unity, не в коде!
--
-- Скрипт только клонирует готовый префаб и роняет его. Падение/столкновения
-- считает физический движок Unity — то, что чисто скриптом делать мучительно.

-- ВАЖНО (XLua): методы объектов EMRAPI вызываются через ДВОЕТОЧИЕ ":",
-- напр. EMRAPI.Timer:Repeat(...), EMRAPI.Scene:SpawnAt(...). Точка "." не
-- передаёт self и даёт NullReferenceException.

local cubes      = {}     -- очередь живых кубиков (для переработки)
local maxCubes   = 40     -- лимит, чтобы сцену не засорять
local spawnEvery = 0.45   -- интервал спавна, сек
local dropHeight = 6.0    -- высота появления над полом
local spread     = 1.5    -- случайный разброс по X/Z

local function spawnOne()
    if cubePrefab == nil then
        print("[Sandbox] cubePrefab не задан — добавь инъекцию на LuaBehaviour")
        return
    end

    local x = (math.random() - 0.5) * spread
    local z = (math.random() - 0.5) * spread
    local cube = EMRAPI.Scene:SpawnAt(cubePrefab, x, dropHeight, z)
    if cube == nil then return end

    -- случайный поворот — кубики падают по-разному
    EMRAPI.Scene:SetRotation(cube, math.random(0, 360), math.random(0, 360), math.random(0, 360))

    table.insert(cubes, cube)
    if #cubes > maxCubes then
        local oldest = table.remove(cubes, 1)
        EMRAPI.Scene:Destroy(oldest)
    end
end

-- Жизненный цикл LuaBehaviour (имена строчными, без аргументов):
function start()
    print("[Sandbox] старт — сыплем кубики каждые " .. spawnEvery .. " c")
    timerId = EMRAPI.Timer:Repeat(spawnEvery, spawnOne)
end

function onDestroy()
    if timerId then EMRAPI.Timer:Cancel(timerId) end
end