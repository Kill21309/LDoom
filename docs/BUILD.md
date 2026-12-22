# Сборка LDoom

Авторы: **kill21309, Muse, Claude, DeepSeek**.

Как собрать проект от WAD до готового пакета `.emrd`. Устройство кода — в
[`ARCHITECTURE.md`](ARCHITECTURE.md).

## 0. Предпосылки

- Unity **2022.3.62f3** (проект собран на нём), открыть папку проекта.
- `DoomWads/freedoom-0.13.0/freedoom1.wad` уже в репозитории. Свой WAD для
  запекания/тестов — туда же.
- Перед запеканием **выйти из Play**: запекание пишет ассеты.

## 1. Порядок шагов (обязателен)

```csharp
// 1. Запечь уровни (данные — в doomlevel_<ключ>.lua)
MapBaker.Bake(@"DoomWads\freedoom-0.13.0\freedoom1.wad", "E1M1", true);
MapBaker.Bake(@"DoomWads\freedm-0.13.0\freedm.wad", "MAP01", @"DoomWads\freedoom-0.13.0\freedoom2.wad", true); // DM-арена FreeDM (графика — freedoom2)
TestMapBuilder.Bake();   // MAP01: генерирует doomtest.wad, графика — из freedoom1.wad
// 2. HUD и меню (до окна: окно вкладывает их внутрь)
HudBuilder.Build(@"DoomWads\freedoom-0.13.0\freedoom1.wad", "FREEDOOM1");
MenuBuilder.Build(@"DoomWads\freedoom-0.13.0\freedoom1.wad", "FREEDOOM1");
// 3. Оба мира и окно (ОБЯЗАТЕЛЬНО после Bake: пересоздаёт файл мешей)
WindowPrefabBuilder.BuildApp();
// 4. Квады VR: HUD (с прицелом Crosshair), меню, шрифт, шаблоны, эффекты
VrHudBuilder.Build(HudBuilder.DefaultWadPath, HudBuilder.DefaultWadKey);
RtTemplateBuilder.Build();
VrFxBuilder.Build(HudBuilder.DefaultWadPath, HudBuilder.DefaultWadKey);
// 5. Лобби: комната из WAD, панель, 2D-экран, префаб DoomLauncher (+ музыка)
LauncherBuilder.Build();
// 6. Один пакет на платформу (Pack сам вызывает Build)
LauncherBuilder.Pack(@"EtmrApps\build", LauncherBuilder.AndroidAppId, BuildTarget.Android);
LauncherBuilder.Pack(@"EtmrApps\build", LauncherBuilder.IosAppId, BuildTarget.iOS);
```

Шаги 1–3 делает один пункт меню **Doom / Bake All**. Шаг 4 — **Doom / VR / Bake
VR HUD**, **… / Bake Runtime Templates**, **… / Bake VR Effects**; шаг 5 —
**Doom / Launcher / Bake Launcher**; шаг 6 — **Doom / Launcher / Build Package
(Android)** и **(iOS)**.

Перед упаковкой проверьте, что `doom.lua` и `launcher.lua` компилируются
(`load`), а в главном чанке `doom.lua` не больше 200 локалов — см. AI.md.

## 2. Готовый пакет `.emrd`

`LauncherBuilder.Pack(outputRoot, appId, buildTarget)` кладёт в
`EtmrApps/build/<appId>/`:

| Файл | Что |
|---|---|
| `app.json` | `id`, `name: "LDoom"`, `display: "scene"`, `entryPrefab: "DoomLauncher"`, `buildTarget`, права `scene/input/audio/unsafe_execution` |
| `bundle` | ассет-бандл: лаунчер+панель+2D-экран, `DoomHub`, оба мира, `DoomVrHud`, `DoomVrMenu`, `DoomVrFont`, рантайм-шаблоны, эффекты и префабы музыки E1M1–E1M9 (FM и soft) |
| `doom.lua`, `launcher.lua` | скрипты игры и лобби |
| `sounds/` | WAV из ламп `DS*` |

Отдельной папки `music/` в пакете нет: музыка едет в бандле префабами
`AudioSource`. Музыка из пользовательского WAD синтезируется на устройстве из
MIDI/MUS — в пакет она не попадает и попасть не может.

**Zip в корень архива, имена записей — с прямым слэшем `/`** (Windows пишет
обратные, и на устройстве это окажется файл в корне, а не папка `sounds/`):

```powershell
Add-Type -AssemblyName System.IO.Compression.FileSystem
foreach ($app in @("com.kill21309.doom", "com.kill21309.doom_ios")) {
  $src = (Resolve-Path ("EtmrApps\build\" + $app)).Path
  $dst = (Resolve-Path "EtmrApps\dist").Path + "\" + $app + ".emrd"
  if (Test-Path $dst) { Remove-Item $dst -Force }
  $zip = [System.IO.Compression.ZipFile]::Open($dst, 'Create')
  Get-ChildItem $src -Recurse -File | ForEach-Object {
    $rel = $_.FullName.Substring($src.Length + 1).Replace('\','/')
    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
      $zip, $_.FullName, $rel, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
  }
  $zip.Dispose()
}
```

Поставка — два пакета одного продукта: `com.kill21309.doom` (Android) и
`com.kill21309.doom_ios` (iOS). Отличаются `id` и платформенным бандлом;
собирать под неактивный таргет можно — переключать платформу не нужно.

**Deathmatch (Photon).** DM-арена — FreeDM MAP01 (печётся в шаге 1).
Для онлайна нужен бесплатный **Photon AppId**: dashboard.photonengine.com →
Create a New App → тип **Realtime** → скопировать App ID → вставить в
`LauncherBuilder.PhotonAppId` и пересобрать пакет (поле `photonAppId` и право
`multiplayer` появятся в `app.json` сами). **В публичном репозитории эта
константа намеренно пустая** — у каждого свой AppId своего приложения;
без него DM офлайн.

## 3. Запуск в редакторе

1. **Doom / Setup Test Scene** — создать тестовую сцену.
2. Play. Мир работает на `DoomTestHost` (тот же `EMRAPI`, что на устройстве,
   плюс `EMRAPI.Debug` и клавиатурный ввод).
3. Игра открывается главным меню; NEW GAME — список уровней, Esc/Start — пауза.

## 4. Чеклист после сборки

- [ ] Запекание без ошибок; в отчёте `BakeResult` — ожидаемые числа объектов,
      муверов, вещей, монстров. Для E1M1 ориентир: 20 муверов, 42 линии
      действий, 2 свитча, ~131 вещь, 51 монстр.
- [ ] В Play: карточка предупреждения → главное меню (7 пунктов, OPTIONS —
      10 строк, включая `AIM: HAND|HEAD` и `MIDI: FM|SOFT`) → уровень, HUD,
      оружие не заходит под статус-бар.
- [ ] Дверь открывается по use, лифт едет, свитч-выход срабатывает.
- [ ] `doom.lua`/`launcher.lua` компилируются (`load`), в главном чанке
      `doom.lua` ≤ 200 локалов.
- [ ] Headless: `Doom / VR / Run Headless Test` и сценарии `combat`/`hands`/
      `demondoor` зелёные (см. [AI.md](AI.md)).
- [ ] `.emrd`: `app.json`, `bundle`, `doom.lua`, `launcher.lua`, `sounds/`;
      папки `music/` нет; записи — с `/`, не с `\`; в архиве 29 записей,
      из них 25 звуков.
- [ ] `Assets/Doom/Generated/` свежий (время = времени запекания).
