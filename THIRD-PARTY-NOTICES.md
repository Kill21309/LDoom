# Сторонние компоненты и лицензии

Код проекта LDoom и его документация распространяются по лицензии MIT
(см. [LICENSE](LICENSE)). Авторы — в [AUTHORS.md](AUTHORS.md).

Компоненты ниже принадлежат их правообладателям и распространяются по своим
лицензиям; лицензия MIT проекта на них не распространяется. Их копирайты и
тексты лицензий сохранены в репозитории.

## Freedoom и FreeDM 0.13.0

Уровни, графика, звук и музыка Freedoom 1/2 и арен FreeDM. Не входят в
MIT-лицензию LDoom.

- Copyright © 2001–2024 Contributors to the Freedoom project.
- Лицензия: BSD 3-Clause — полный текст и список условий в
  `DoomWads/freedoom-0.13.0/COPYING.txt` и
  `DoomWads/freedm-0.13.0/COPYING.txt`.
- Авторы и вклады: `DoomWads/freedoom-0.13.0/CREDITS.txt`,
  `DoomWads/freedoom-0.13.0/CREDITS-MUSIC.txt`,
  `DoomWads/freedm-0.13.0/CREDITS.txt`.
- Файлы данных: `DoomWads/freedoom-0.13.0/freedoom1.wad`,
  `DoomWads/freedoom-0.13.0/freedoom2.wad`,
  `DoomWads/freedm-0.13.0/freedm.wad`.

## xLua

Встраивание Lua в Unity: `Assets/XLua/`, `Assets/Plugins/xlua.bundle/`,
`Assets/Plugins/Android/`, `Assets/Plugins/iOS/`, `Assets/Plugins/arm64/`,
`Assets/Plugins/x86_64/`.

- Copyright (C) 2016 THL A29 Limited, a Tencent company. All rights reserved.
- Лицензия: MIT (персональные уведомления — в заголовках файлов `Assets/XLua/Src`).
  Текст лицензии совпадает с [LICENSE](LICENSE), правообладатель — Tencent.

## Шрифт Inter

`Assets/Doom/Fonts/Inter-*.ttf`.

- Copyright (c) 2016–2020 The Inter Project Authors.
- Лицензия: SIL Open Font License 1.1 — полный текст в
  `Assets/Doom/Fonts/Inter-LICENSE.txt`.

## Пакеты NuGet в `Assets/Plugins/NuGet/`

DLL для инструментов редактора и их зависимости (Microsoft.CodeAnalysis /
Roslyn, Microsoft.Extensions.*, ASP.NET Core SignalR, System.*, R3,
McpPlugin, Rql). Каждый пакет распространяется под своей лицензией
(в частности, пакеты .NET Foundation / Microsoft и R3 — MIT; McpPlugin и
Rql — под лицензиями их авторов). Список установленных пакетов и версий —
`Assets/Plugins/NuGet/.nuget-installed.json`. Код LDoom их не перелицензирует.

## EnJoyTheMR SDK

`Assets/ETMR/` — SDK платформы EnJoyTheMR, © его правообладатели. Включён в
репозиторий для сборки проекта под платформу; условия использования
определяются лицензией SDK, а не MIT-лицензией LDoom.

## Unity

Unity Engine и редактор — © Unity Technologies, используются по лицензии
Unity; в репозиторий не входят. Photon — сервис Photon (EnJoyTheMR
Multiplayer); AppId для deathmatch каждый подключает свой
(см. `docs/BUILD.md`).
