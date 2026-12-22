# ETMR App SDK

Набор для авторинга **scene-приложений** (Unity-режим) под EnjoyTheMR (ETMR).
Разработчик собирает префаб с логикой на `LuaBehaviour`, тестирует в Play-Mode
симуляторе и пакует в AssetBundle. Боевая среда оживляет тот же контент в общем
`LuaEnv` с настоящим `EMRAPI` и хенд-трекингом.

## Состав

### Runtime (`AppSDK/Runtime/`)
- **LuaBehaviour** — мост Unity↔Lua: lifecycle (`OnInit/OnUpdate/OnDestroy`),
  инъекции объектов, метод `Call(fn, args...)`. Берёт общий `LuaEnv` у хоста.
- **IEtmrHost / EtmrHost** — контракт и глобальная точка доступа к хосту
  (`Env`, `IsReady`, `ResolveLuaSource`). Хост поднимают: в бою — адаптер
  `LuaAppRuntime`, в редакторе — `EtmrSimulatorHost`.
- **LuaBehaviourRegistry / Injection** — поиск компонентов по id и система инъекций.
- **HandGesture / HandStateProxy / IHandStateProvider / EtmrHandState** —
  лёгкая прослойка жестов. SDK не тащит тяжёлый хенд-трекинг; провайдера
  реальных данных подключает основной проект (`EtmrHandStateProvider`).
  В симуляторе есть клавиатурный эмулятор жестов.
- **EtmrSimulatorHost** *(только редактор)* — Play-Mode хост. Поднимает `LuaEnv`,
  ставит МОК `EMRAPI` (любой `EMRAPI.<Sub>.<Method>(...)` логируется и не падает),
  и будит `LuaBehaviour` на сцене.

### Editor (`AppSDK/Editor/`)
- **EtmrBundleBuilder** — меню `ETMR → Build App Bundle`. Собирает entry-префаб
  в AssetBundle + пишет `app.json` (id/name/version/author + `display:"scene"`,
  `entryPrefab`, версии Unity/SDK, buildTarget). **Без EMR-шифрования** — выдаёт
  обычную папку приложения; упаковку в .emr делают отдельно.
  - **Мультиплеер:** галка `multiplayer` добавляет право в `permissions` и поля
    `photonAppId` (Realtime), `photonVoiceAppId` (Voice, опц.) и `photonRegion`
    в app.json. AppId берутся в dashboard.photonengine.com (Create App →
    Realtime и Voice — это два РАЗНЫХ приложения).

## Быстрый старт

1. Создай префаб приложения, повесь на него `LuaBehaviour`.
   - Либо задай `TextAsset` со скриптом, либо имя скрипта (его подтянет
     `ResolveLuaSource`).
2. **Тест в редакторе:** на пустой сцене создай GameObject, повесь
   `EtmrSimulatorHost` (поле `luaSourcesFolder` = папка с .lua, по умолчанию
   `ETMR/DevApp/Lua`). Перетащи префаб на сцену → **Play**.
   - В консоли увидишь `[ETMR-SIM]` логи вызовов EMRAPI; lifecycle и твоя
     Unity-логика работают по-настоящему.
3. **Сборка:** `ETMR → Build App Bundle`, укажи entry-префаб и метаданные → получишь
   папку `<id>/` с файлами `bundle` и `app.json`.
4. Положи папку в каталог приложений основного проекта (`AppsProduct/`) → запуск
   кнопкой как обычно. `LuaAppRuntime` зарегистрирует хост, загрузит бандл и
   **автоматически заинстанцирует entryPrefab** под `sceneRoot`.

## Контракт жизненного цикла Lua

```lua
function OnInit(self)   end   -- self.gameObject / self.transform доступны
function OnUpdate(self, dt) end
function OnDestroy(self) end
```

Пример — `Assets/ETMR/DevApp/Lua/main.lua`.

## Экспорт SDK как .unitypackage

Чтобы раздавать SDK друзьям/разработчикам:
`Assets → Export Package…` → выбери папку `Assets/ETMR/AppSDK`
(папку `DevApp` можно включить как пример). Снять галку «Include dependencies»,
если XLua уже есть у получателя. Полученный `.unitypackage` импортируется в любой
проект с XLua.

> **Важно:** EMR-шифрование в SDK не входит специально — из редактора выходят
> только обычные бандлы. Это исключает утечку схемы шифрования через раздаваемый SDK.
