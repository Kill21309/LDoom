# Памятка для ИИ-ассистента (и человека)

Авторы проекта: **kill21309, Muse, Claude, DeepSeek**. Ниже — правила работы
с этим репозиторием. Сначала прочитайте это и [ARCHITECTURE.md](ARCHITECTURE.md),
потом трогайте код.

## Жёсткие правила

1. **`.cs` писать только через Unity-инструменты редактора** (меню/скрипты
   билдеров), а после правки — дождаться компиляции и проверить консоль.
   Прямая правка файла на диске Unity не подхватит без импорта
   (`AssetDatabase.ImportAsset(..., ForceUpdate)`).
2. **`.lua` писать на диск и импортировать** так же, как в п.1. После импорта
   проверить: чанк компилируется (`load`) и в главном чанке `doom.lua`
   **≤ 200 локалов** (сейчас 192; новые — только на таблицы `VR`/`MON`/`SET`).
3. **`Assets/Doom/Generated/` — результат запекания, руками не править.**
   Перезапекается билдерами из WAD (порядок — в BUILD.md).
4. **Порядок сборки не переставлять**:
   `MapBaker.Bake` → `TestMapBuilder.Bake` → `HudBuilder.Build` →
   `MenuBuilder.Build` → `WindowPrefabBuilder.BuildApp` → `VrHudBuilder.Build`
   → `RtTemplateBuilder.Build` → `VrFxBuilder.Build` → `LauncherBuilder.Build`
   → `LauncherBuilder.Pack(...)` → zip в `.emrd` (имена — с `/`).
5. **Проверять числами, а не глазами**: headless-харнессы печатают измеренные
   величины. Play-режим после проверок останавливать.
6. **Документацию обновлять вместе с кодом**: затронутые файлы в `docs/`
   и `CHANGELOG.md`. В репозиторий не попадают абсолютные пути хоста,
   временные папки и прочие локальные детали — только проектное знание.
7. Авторы везде, где проект их называет: **kill21309, Muse, Claude, DeepSeek**.

## Как проверять

`DoomEtmr.Editor.VrHarness.Run(scenario, folder[, launchMode])`:

- `baked` — запечённый E1M1 + меню/OPTIONS/пауза/выход в лобби;
- `combat` — стрельба, оружие, берсерк (60 с + истечение), пила, монстры;
- `hands` — трекинг рук и жесты (ладонь/`OK`/кулак, одноручный режим, анти-дребезг `OK` в меню, `GESTURES: ALL|AIM ONLY|OFF`, меню жестами);
- `demondoor` — демон открывает дверь по памяти последней позиции;
- `dm` — deathmatch по Photon-стабу: комната, пешка пира, хиты в обе стороны,
  респаун, фраг;
- `open`, `custom`, `freedoom`, `freedoom2`, `mods`, `mods2`, `pk3`,
  `barrel`, `death`, `door`, `quality`, `low`, `medium` — режимы и карты;
  третий аргумент `"flat"` — 2D-режим.

Признаки здорового `hands`: `dirDot=1.000`, `gunPosErr=0.0000`,
`crossErr=0.0000`. Здорового `combat`: `berserk expiry: flag=false tintA=0.00`,
`imp fireball … lost 24 hp`, `restart: berserk=false … health=100`.

## Грабли (короткий список)

- XLua: отсутствующий компонент — не `nil`, а null-обёртка. Сравнивать по
  `GetType().Name` / `:Equals(nil)`.
- `Physics.Raycast` в XLua возвращает только `bool` (не хит) — для хита
  нужен `Physics.RaycastNonAlloc` в переиспользуемый буфер (`MON.nearestHit`);
  `RaycastAll` в тике аллоцирует массив на каждый вызов.
- `EMRAPI.Input` в редакторе подменён `DoomInputApi` (`Runtime/DoomTestHost.cs`):
  руки по умолчанию untracked, сценарии харнесса двигают их таблицей `hands`.
- Трекинг-направление `hand − head` мировое только пока жив инвариант
  `VR.face` (мировой yaw тела = yaw головы). Нужен сдвиг осей — пересчитайте
  через базу, а не «поправьте на глаз».
- Очереди прозрачных квадов задаёт `renderQueue` (см. ARCHITECTURE §6);
  смещение по z прозрачным не помогает.
- `EMRAPI.Scene:Destroy` на устройстве объект не снимает — снимать через
  `CS.UnityEngine.Object.Destroy` (обёртка `VR.discard`).
- Окно `.emrd`: записи с прямым слэшем; бандл платформенно-зависимый —
  Android и iOS пакуются по отдельности.
