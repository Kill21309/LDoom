# LDoom

Порт **Doom** (Freedoom, уровни E1M1–E1M9 и свои WAD-карты) на платформу
**EnJoyTheMR** в Unity `2022.3.62f3`. Игровая логика живёт в Lua (xLua), а сам
уровень запекается редактором Unity из WAD в ассеты. Поставка — один пакет на
платформу: лобби с выбором **VR** или **2D-экрана** вокруг игрока.

Авторы: **kill21309, Muse, Claude, DeepSeek** (подробно — [AUTHORS.md](AUTHORS.md)).

## Быстрый старт

Требования: **Unity 2022.3.62f3 LTS**. Больше ничего ставить не нужно —
EnJoyTheMR SDK уже лежит в `Assets/ETMR`.

1. Откройте папку проекта в Unity Hub (корень репозитория — это корень
   Unity-проекта) и дождитесь первого импорта.
2. **Freedoom уже включён**: `DoomWads/freedoom-0.13.0/freedoom1.wad`
   и `freedoom2.wad` (свободная игра, лицензия — рядом, `COPYING.txt`),
   а также `DoomWads/freedm-0.13.0/freedm.wad` — DM-арена FreeDM (её графика
   берётся из `freedoom2.wad`). Свой WAD кладётся туда же
   или в папку данных приложения (`Application.persistentDataPath`) — он
   появится в списке CUSTOM WAD.
3. Запеките всё одной командой меню: **Doom / Bake All** — либо по шагам из
   [docs/BUILD.md](docs/BUILD.md). Результат появляется в
   `Assets/Doom/Generated/` (в репозиторий не коммитится — это генерируемый код).
4. **Doom / Setup Test Scene** (создаёт тестовую сцену, если её ещё нет) → Play.
   Откроется главное меню игры.
5. Готовый пакет: **Doom / Launcher / Build Package (Android)** или **(iOS)** —
   см. [docs/BUILD.md](docs/BUILD.md). Пакеты ложатся в `EtmrApps/build/<appId>/`,
   поставка — zip в `EtmrApps/dist/<appId>.emrd`.

## Управление

| Действие | Геймпад (iOS-раскладка) | Клавиатура (редактор) | Жесты рук (VR) |
|---|---|---|---|
| ходьба | левый стик | WASD / стрелки | левая ладонь перед собой (с одной рукой — правая ладонь ниже головы) |
| бег | LB | Shift | вытянутая ладонь (≥ 0.42 м) |
| стрейф | B | Alt | — |
| действие / use | A | E / Space | жест `OK` |
| выстрел | X | Ctrl / F | правый кулак |
| смена оружия | Y | Q (и цифры 1–8) | два кулака вместе или удержать `OK` (~0.7 с) |
| пауза | Start | Esc | — |
| перецентровка вида | RB | — | — |
| навигация в меню | левый стик | стрелки | левая ладонь — вверх, левый кулак — вниз |
| выбор в меню | A | Enter | жест `OK` |
| назад в меню | B | Esc | жест `Like` (большой палец вверх) |

Прицеливание: настройка `AIM: HAND|HEAD` в OPTIONS (по умолчанию в VR — рука).
В режиме HAND выстрел идёт через правую ладонь, оружие в руке, прицел на
экране показывает точку попадания. Настройка `GESTURES: ALL|AIM ONLY|OFF`
отделяет прицел от жестов: в `AIM ONLY` рука только целится, а стреляет
геймпад (режим для джойконов), в `OFF` руки не используются вовсе.

Жесты рассчитаны на то, что платформа надёжно различает только ладонь,
`OK` и кулак. Поэтому у рук разные роли: правая ладонь — прицел и никогда
не ходит, левая ладонь — ход и бег, правый кулак — огонь, `OK` — действие
(в меню — подтверждение; долгое удержание `OK` — следующее оружие), два
кулака вместе — следующее оружие. Если рука одна, ходьба работает правой
ладонью, опущенной ниже головы. Меню жестами: левая ладонь/кулак листают
строки, `Like` — назад.

Deathmatch: пункт MULTIPLAYER в главном меню (HOST GAME / JOIN GAME, ник
выбирается строкой NAME), арена — FreeDM MAP01. Онлайн идёт через Photon:
нужен бесплатный AppId типа Realtime с dashboard.photonengine.com — он
вставляется одной константой `LauncherBuilder.PhotonAppId` (в этом
репозитории она пустая, у каждого свой AppId; см. docs/BUILD.md).

## Структура репозитория

```
LDoom/
├── Assets/
│   ├── Doom/
│   │   ├── Lua/            # doom.lua (игра), launcher.lua (лобби), rt/ (рантайм-WAD)
│   │   ├── Editor/Wad/     # запекание уровней, HUD, меню, лобби, упаковка пакетов
│   │   ├── Editor/Harness/ # headless-проверки: vr_harness.lua + VrHarness.cs
│   │   ├── Runtime/        # тестовый хост EMRAPI для редактора (DoomTestHost.cs)
│   │   ├── Shaders/        # DoomHudUnlit и др.
│   │   ├── Fonts/          # шрифт интерфейса (Inter, кириллица)
│   │   └── Generated/      # РЕЗУЛЬТАТ ЗАПЕКАНИЯ — руками не править, в git не держать
│   ├── ETMR/AppSDK/        # EnJoyTheMR SDK (платформенный рантайм)
│   ├── XLua/, Plugins/     # xLua и плагины
│   └── ...
├── DoomWads/               # freedoom1.wad (включён), doomtest.wad генерируется
├── docs/                   # BUILD, ARCHITECTURE, AI, CHANGELOG
├── EtmrApps/               # выходы сборки: build/ и dist/ (.emrd)
├── Packages/, ProjectSettings/
├── AUTHORS.md
└── README.md
```

## Как это устроено (коротко)

- **Способ «Б»**: Unity рендерит настоящий 3D-мир из WAD; Lua двигает игрока,
  монстров, двери и оружие по ванильной физике Doom (35 тиков/с).
- Редакторные билдеры (`Editor/Wad/*Builder.cs`) запекают уровень из WAD:
  геометрию по owner-объектам, спрайты монстров/предметов, HUD- и меню-квады,
  музыку и звуки. Порядок запекания обязателен — см. [docs/BUILD.md](docs/BUILD.md).
- В `display: "scene"` C#-компоненты игры на устройстве не запускаются, поэтому
  весь VR-интерфейс — готовые квады с материалами (`VrHudBuilder`), а Lua только
  включает/выключает нужные и двигает их.
- Подробно: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md). Для ИИ-ассистентов:
  [docs/AI.md](docs/AI.md).

## Проверка без устройства

В редакторе есть headless-харнессы (меню **Doom / VR / Run Headless Test** и код
`DoomEtmr.Editor.VrHarness.Run(scenario, folder[, launchMode])`, сценарии:
`baked`, `combat`, `hands`, `demondoor`, `open`, `custom`, `freedoom`,
`freedoom2`, `mods`, `mods2`, `pk3`, `barrel`, `death`, `door`, `quality`,
`low`, `medium`; `"flat"` третьим аргументом — 2D-режим). Проверять числами,
а не глазами: вывод харнесса печатает измеренные величины с ожидаемыми.

## Лицензии

- **Код проекта и документация LDoom** — MIT, © 2026 kill21309, Muse, Claude,
  DeepSeek: [LICENSE](LICENSE), авторы — [AUTHORS.md](AUTHORS.md).
- **Сторонние компоненты** — по своим лицензиям, с сохранением копирайтов:
  [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Freedoom и FreeDM
  (`freedoom1.wad`, `freedoom2.wad`, `freedm.wad`, их графика и звук) —
  BSD 3-Clause, тексты в `DoomWads/freedoom-0.13.0/COPYING.txt` и
  `DoomWads/freedm-0.13.0/COPYING.txt`, авторы — в `CREDITS.txt` рядом.
  xLua — MIT (Tencent), Inter — SIL OFL 1.1 (`Assets/Doom/Fonts/Inter-LICENSE.txt`),
  пакеты NuGet и SDK EnJoyTheMR (`Assets/ETMR/`) — под лицензиями их
  правообладателей.
