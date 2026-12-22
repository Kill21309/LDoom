# ETMR · Оконное приложение «Счётчик» — ПОЛНЫЙ ГАЙД от пустой сцены

Ты делаешь **интерфейс руками в Unity** (префаб UI). Lua — только логика.
Окно (плашку, заголовок, кнопку ×, позицию перед камерой) рисует сам хост —
твой префаб просто растягивается внутри окна (видимая зона ~490×350).

================================================================
ЧАСТЬ 0. Подготовка (один раз)
================================================================
1. File → Build Settings → платформа **iOS** (как в основном проекте).
2. Меню **XLua → Generate Code** (генерирует обёртки для всех типов
   из EMRAPIXLuaConfig — без этого на устройстве будут краши).

================================================================
ЧАСТЬ 1. Сцена-песочница для авторинга
================================================================
Префаб можно собирать в любой сцене — она в бандл НЕ попадёт, нужна только
чтобы видеть UI.

1. File → New Scene → Basic (URP/Built-in) → сохрани как
   Assets/ETMR/DevApp/WindowApp/_AuthorScene.unity
2. В сцене уже есть Camera. Если нет Canvas — создадим свой ниже.

================================================================
ЧАСТЬ 2. Рисуем UI-префаб (ВРУЧНУЮ, мышкой)
================================================================
Корень префаба — это объект с RectTransform. Удобно собирать под временным Canvas.

A. Временный Canvas для сборки:
   - Hierarchy → правой кнопкой → UI → Canvas (появится Canvas + EventSystem).

B. Корень приложения:
   - На Canvas → правой → UI → **Panel**. Переименуй в **CounterRoot**.
   - (Panel = полупрозрачный фон + RectTransform. Цвет/прозрачность — на вкус.)

C. Наполни CounterRoot элементами (правой на CounterRoot → UI → ...):
   1) **Text - TextMeshPro** → назови **Value**.
      - текст «0», Font Size ~120, Alignment по центру, растяни на верх-центр.
      - (если попросит импортировать TMP Essentials — соглашайся.)
   2) **Button - TextMeshPro** → **PlusBtn**, подпись «+».
   3) **Button - TextMeshPro** → **MinusBtn**, подпись «−».
   4) **Button - TextMeshPro** → **ResetBtn**, подпись «Reset».
   5) **Button - TextMeshPro** → **AutoBtn**. Внутри у неё уже есть Text (TMP) —
      назови этот дочерний текст **AutoLabel**, подпись «Auto: OFF».
   Разложи кнопки как нравится (под зону ~490×350).

D. Логика — компонент LuaBehaviour:
   - Выдели **CounterRoot** → Add Component → **Lua Behaviour**.
   - Поле **Lua Script** → перетащи **counter.lua**
     (он уже импортируется как TextAsset благодаря нашему импортёру).
   - Разверни **Injections**, нажми **+** дважды:
       • name = `valueText`  value = перетащи объект **Value**
       • name = `autoText`   value = перетащи объект **AutoLabel**

   **Инъекции = public поля в C#.** Перетаскиваешь объекты в инспекторе,
   в Lua они доступны как переменные по имени (`valueText`, `autoText`).

E. Кнопки → Lua (компонент LuaUIButton):
   - **PlusBtn**  → Add Component → **Lua UI Button**: Function=`onChange`  Argument=`1`
   - **MinusBtn** → Lua UI Button: Function=`onChange`  Argument=`-1`
   - **ResetBtn** → Lua UI Button: Function=`onReset`
   - **AutoBtn**  → Lua UI Button: Function=`onToggleAuto`
   (Target оставь пустым — найдётся CounterRoot автоматически.)

F. Сохрани как префаб:
   - Перетащи **CounterRoot** из Hierarchy в папку
     Assets/ETMR/DevApp/WindowApp/ → получится **CounterRoot.prefab**.
   - Можешь удалить CounterRoot из сцены (префаб сохранён).

================================================================
ЧАСТЬ 3. Тест в Play-Mode (симулятор) — без основного проекта
================================================================
1. В сцене: пустой объект → Add Component → **Etmr Simulator Host**.
2. В инспекторе симулятора:
   - **Window Mode** = вкл (галка)
   - **Preview Entry Prefab** = перетащи **CounterRoot.prefab**
   - **Log Api Calls** = вкл (по желанию, видеть вызовы в консоли)
3. Жми **Play**. Откроется плашка-превью со счётчиком.
   Проверь: +, −, Reset, Auto (число само растёт +1/сек).

⚠️ Симулятор использует МОК EMRAPI и «прощает» ошибки/опечатки.
   Финальную проверку делай в реальном приложении (Часть 5).

================================================================
ЧАСТЬ 4. Сборка бандла
================================================================
Меню **ETMR → Build App Bundle**:
   - **Entry Prefab**   = CounterRoot.prefab
   - **Display Mode**   = window
   - **App Id**         = com.zhes.counter
   - **Name**           = Counter
   - **Icon**           = (по желанию PNG)
   - **Permissions**    = ничего не отмечай (счётчику не нужно)
   - **Output Folder**  = <ЭТОТ проект>/TestApps
     ВАЖНО: именно /Users/zhes/Desktop/MyProjects/vvht/TestApps — её сканирует
     редактор. Проверь, что путь в окне подтверждения НЕ ведёт в backup-папку!
   - **Build**.

Получишь TestApps/com.zhes.counter/ : bundle + app.json (+ icon.png).

================================================================
ЧАСТЬ 5. Запуск в основном приложении
================================================================
1. Открой основную сцену с AppSystem, нажми Play.
2. Открой меню приложений → должен появиться **Counter**.
3. Запусти → откроется системное ОКНО со счётчиком, перед камерой,
   с заголовком и кнопкой ×.
4. Потыкай +/−/Reset/Auto. Закрой через ×.

================================================================
ШПАРГАЛКА API (counter.lua)
================================================================

КОНЦЕПЦИЯ:
- self = this (как в C# MonoBehaviour)
- Инъекции = public поля (переменные по имени: valueText, autoText)
- self:GetComponent("TypeName") — как GetComponent<T> в C#

ЖИЗНЕННЫЙ ЦИКЛ (нижний регистр, как в Unity):
- start()           — аналог Start()
- update()          — аналог Update()
- fixedUpdate()     — аналог FixedUpdate()
- lateUpdate()      — аналог LateUpdate()
- onEnable()        — аналог OnEnable()
- onDisable()       — аналог OnDisable()
- onDestroy()       — аналог OnDestroy()

РАБОТА С КОМПОНЕНТАМИ (как в C#):
- local tmp = valueText:GetComponent("TextMeshProUGUI")
  tmp.text = "привет"                -- прямой доступ к свойству
- local rb = self:GetComponent("Rigidbody")
  rb.mass = 5
- self.transform.localPosition = CS.UnityEngine.Vector3(0, 1, 0)

ХЕЛПЕРЫ (шорткаты, не обязательно — можно через GetComponent):
- self:SetText(valueText, count)     -- установить .text (TMP/Text)
- self:GetText(valueText)            -- прочитать .text
- self:SetActive(valueText, false)   -- включить/выключить объект

EMRAPI:
- EMRAPI:Log(msg)
- EMRAPI.Timer:Repeat(сек, fn) / EMRAPI.Timer:Cancel(id)
- EMRAPI.Scene:CreatePrimitive("cube") / SetPosition / SetColor
- Все методы — через ДВОЕТОЧИЕ ":"

================================================================
ЧАСТЫЕ ОШИБКИ
================================================================
- "attempt to call a nil value (method 'X')" → забыл XLua → Generate Code
  после добавления метода в C#-API, ИЛИ позвал через точку вместо двоеточия.
- GetComponent возвращает nil → неверное имя типа (регистр имеет значение!).
  "TextMeshProUGUI", не "textmeshprougui" и не "TMP_Text".
- Текст не меняется → инъекция указывает не на тот объект.
  Проверь что valueText в Injections → объект Value.
- Приложение не появилось в меню → бандл собран не в <проект>/TestApps.
