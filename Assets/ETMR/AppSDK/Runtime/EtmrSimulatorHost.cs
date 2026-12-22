#if UNITY_EDITOR
using System;
using System.IO;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;
using XLua;

namespace ETMR.AppSDK
{
    /// <summary>
    /// Play-Mode симулятор для шаблона разработчика.
    /// Повесь на пустой GameObject в тестовой сцене и нажми Play —
    /// поднимется общий LuaEnv, зарегистрируется МОК EMRAPI (любой вызов
    /// EMRAPI.&lt;Sub&gt;.&lt;Method&gt;(...) логируется и не падает), хост станет
    /// готов, и LuaBehaviour на префабах оживут — как в реальном приложении.
    ///
    /// Только редактор (#if UNITY_EDITOR): в плеер-билд не попадает.
    /// В боевой среде роль хоста играет адаптер поверх LuaAppRuntime.
    /// </summary>
    [DefaultExecutionOrder(-10000)] // готов раньше, чем стартуют LuaBehaviour на сцене
    public class EtmrSimulatorHost : MonoBehaviour, IEtmrHost
    {
        [Tooltip("Папка с .lua скриптами (относительно Assets/), откуда ResolveLuaSource берёт исходники по имени, если у LuaBehaviour не задан TextAsset.")]
        public string luaSourcesFolder = "ETMR/DevApp/Lua";

        [Tooltip("Логировать каждый вызов мок-EMRAPI в консоль.")]
        public bool logApiCalls = true;

        [Header("Превью приложения (необязательно)")]
        [Tooltip("Entry-префаб приложения. Если задан — будет автоматически создан при Play, как в бою.")]
        public GameObject previewEntryPrefab;

        [Tooltip("Оконный режим: префаб помещается в рамку окна (≈490×350) и растягивается на неё. Иначе — scene-режим (3D под SceneRoot).")]
        public bool windowMode = false;

        private LuaEnv _env;
        private bool _ready;
        private float _lastGc;
        private Transform _sceneRoot;
        private Transform _uiRoot;
        private SimApi _sim;

        // ---- менеджер таймеров (для EMRAPI.Timer в Play-Mode) ----
        private class TimerEntry { public int id; public float interval; public float accum; public bool repeat; public LuaFunction cb; }
        private readonly System.Collections.Generic.List<TimerEntry> _timers = new System.Collections.Generic.List<TimerEntry>();
        private int _timerSeq = 1;

        public int AddTimer(float interval, LuaFunction cb, bool repeat)
        {
            if (cb == null) return -1;
            var e = new TimerEntry { id = _timerSeq++, interval = Mathf.Max(0.01f, interval), accum = 0f, repeat = repeat, cb = cb };
            _timers.Add(e);
            return e.id;
        }
        public void CancelTimer(int id) { _timers.RemoveAll(t => t.id == id); }
        public void CancelAllTimers() { _timers.Clear(); }

        private void TickTimers(float dt)
        {
            for (int i = _timers.Count - 1; i >= 0; i--)
            {
                var e = _timers[i];
                e.accum += dt;
                if (e.accum >= e.interval)
                {
                    e.accum = 0f;
                    try { e.cb.Call(); } catch (Exception ex) { Debug.LogError("[ETMR-SIM] Timer callback error: " + ex.Message); }
                    if (!e.repeat) _timers.RemoveAt(i);
                }
            }
        }

        public LuaEnv Env => _env;
        public bool IsReady => _ready;

        private void Awake()
        {
            _env = new LuaEnv();
            CreateSimRoots();
            _sim = new SimApi(_sceneRoot, _uiRoot, this);
            InstallMockApi();

            EtmrHost.Register(this);
            _ready = true;
            EtmrHost.NotifyReady();

            Debug.Log("[ETMR-SIM] Симулятор готов. Мок EMRAPI установлен, LuaEnv поднят.");

            InstantiatePreview();
        }

        /// <summary>Создаёт entry-префаб так же, как боевой LuaAppRuntime (scene/window).</summary>
        private void InstantiatePreview()
        {
            if (previewEntryPrefab == null) return;

            var go = Instantiate(previewEntryPrefab);
            go.name = previewEntryPrefab.name;

            if (windowMode)
            {
                go.transform.SetParent(_uiRoot, false);
                var rt = go.transform as RectTransform;
                if (rt != null)
                {
                    rt.anchorMin = Vector2.zero;
                    rt.anchorMax = Vector2.one;
                    rt.offsetMin = Vector2.zero;
                    rt.offsetMax = Vector2.zero;
                }
                else
                {
                    Debug.LogWarning("[ETMR-SIM] windowMode: у entry-префаба нет RectTransform — для окна нужен UI-префаб.");
                }
            }
            else
            {
                go.transform.SetParent(_sceneRoot, false);
            }
        }

        /// <summary>Рекурсивная Lua-заглушка + реальные Scene/UI поверх неё.</summary>
        private void InstallMockApi()
        {
            string log = logApiCalls ? "true" : "false";
            string boot =
                "local LOG = " + log + "\n" +
                "function __mkstub(path)\n" +                              // ГЛОБАЛЬНАЯ — переиспользуем ниже
                "  return setmetatable({}, {\n" +
                "    __index = function(_, k) return __mkstub(path .. '.' .. tostring(k)) end,\n" +
                "    __newindex = function() end,\n" +
                "    __call = function(_, ...)\n" +
                "      if LOG then print('[ETMR-SIM] ' .. path .. '(' .. select('#', ...) .. ' args)') end\n" +
                "      return __mkstub(path .. '()')\n" +
                "    end,\n" +
                "    __tostring = function() return '<etmr-sim-stub ' .. path .. '>' end\n" +
                "  })\n" +
                "end\n" +
                "EMRAPI = __mkstub('EMRAP' .. 'I')\n";
            _env.DoString(boot, "etmr_sim_bootstrap");

            // Прокидываем C#-хелпер в Lua и строим реальные Scene/UI-таблицы.
            _env.Global.Set("__sim", _sim);
            string real =
                // Scene — методы через ДВОЕТОЧИЕ (как реальный C#-API): первый арг self игнорируем
                "local scene = setmetatable({\n" +
                "  GetRoot        = function(_) return __sim:SceneGetRoot() end,\n" +
                "  CreateObject   = function(_,name) return __sim:SceneCreateObject(name) end,\n" +
                "  CreatePrimitive= function(_,t) return __sim:SceneCreatePrimitive(t) end,\n" +
                "  Find           = function(_,name) return __sim:SceneFind(name) end,\n" +
                "  Destroy        = function(_,go) __sim:SceneDestroy(go) end,\n" +
                "  SetPosition    = function(_,go,x,y,z) __sim:SceneSetPosition(go,x,y,z) end,\n" +
                "  SetRotation    = function(_,go,x,y,z) __sim:SceneSetRotation(go,x,y,z) end,\n" +
                "  SetScale       = function(_,go,x,y,z) __sim:SceneSetScale(go,x,y,z) end,\n" +
                "  SetParent      = function(_,c,p) __sim:SceneSetParent(c,p) end,\n" +
                "  SetColor       = function(_,go,r,g,b,a) __sim:SceneSetColor(go,r,g,b,a) end,\n" +
                "  Spawn          = function(_,prefab) return __sim:SceneSpawn(prefab) end,\n" +
                "  SpawnAt        = function(_,prefab,x,y,z) return __sim:SceneSpawnAt(prefab,x,y,z) end,\n" +
                "}, { __index = function(_,k) return __mkstub('EMRAPI.Scene.'..tostring(k)) end })\n" +
                "rawset(EMRAPI, 'Scene', scene)\n" +
                // Timer — методы через ДВОЕТОЧИЕ
                "local timer = setmetatable({\n" +
                "  Repeat   = function(_,interval,cb) return __sim:TimerRepeat(interval,cb) end,\n" +
                "  Delay    = function(_,delay,cb) return __sim:TimerDelay(delay,cb) end,\n" +
                "  Cancel   = function(_,id) __sim:TimerCancel(id) end,\n" +
                "  CancelAll= function(_) __sim:TimerCancelAll() end,\n" +
                "}, { __index = function(_,k) return __mkstub('EMRAPI.Timer.'..tostring(k)) end })\n" +
                "rawset(EMRAPI, 'Timer', timer)\n" +
                // UI — методы через ДВОЕТОЧИЕ
                "local ui = setmetatable({\n" +
                "  CreatePanel  = function(_,w,h) return __sim:UICreatePanel(w,h) end,\n" +
                "  CreateButton = function(_,parent,text,cb) return __sim:UICreateButton(parent,text,cb) end,\n" +
                "  CreateText   = function(_,parent,text) return __sim:UICreateText(parent,text) end,\n" +
                "  SetText      = function(_,el,text) __sim:UISetText(el,text) end,\n" +
                "  SetActive    = function(_,el,a) __sim:UISetActive(el,a) end,\n" +
                "  Destroy      = function(_,el) __sim:SceneDestroy(el) end,\n" +
                "}, { __index = function(_,k) return __mkstub('EMRAPI.UI.'..tostring(k)) end })\n" +
                "rawset(EMRAPI, 'UI', ui)\n";
            _env.DoString(real, "etmr_sim_realapi");
        }

        private void CreateSimRoots()
        {
            var sceneGo = new GameObject("[SIM] SceneRoot");
            _sceneRoot = sceneGo.transform;

            var canvasGo = new GameObject("[SIM] Canvas", typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
            var canvas = canvasGo.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _uiRoot = canvasGo.transform;

            if (windowMode)
            {
                // Рамка окна ≈490×350 по центру — имитирует Content боевого окна.
                var frame = new GameObject("[SIM] WindowFrame", typeof(RectTransform), typeof(Image));
                frame.transform.SetParent(canvasGo.transform, false);
                var frt = (RectTransform)frame.transform;
                frt.sizeDelta = new Vector2(490, 350);
                frt.anchorMin = frt.anchorMax = new Vector2(0.5f, 0.5f);
                frt.anchoredPosition = Vector2.zero;
                frame.GetComponent<Image>().color = new Color(0.12f, 0.12f, 0.14f, 1f);
                _uiRoot = frame.transform; // UI приложения живёт внутри рамки
            }

            if (FindObjectOfType<EventSystem>() == null)
                new GameObject("[SIM] EventSystem", typeof(EventSystem), typeof(StandaloneInputModule));
        }

        public string ResolveLuaSource(string scriptName)
        {
            if (string.IsNullOrEmpty(scriptName)) return null;
            string rel = scriptName.EndsWith(".lua") ? scriptName : scriptName + ".lua";
            string full = Path.Combine(Application.dataPath, luaSourcesFolder, rel);
            if (File.Exists(full)) return File.ReadAllText(full);
            Debug.LogWarning("[ETMR-SIM] ResolveLuaSource: не найден '" + full + "'");
            return null;
        }

        private void Update()
        {
            if (_env == null) return;
            TickTimers(Time.deltaTime);
            if (Time.realtimeSinceStartup - _lastGc > 1f)
            {
                _env.Tick();
                _lastGc = Time.realtimeSinceStartup;
            }
        }

        private void OnDestroy()
        {
            _ready = false;
            EtmrHost.Unregister(this);
            if (_env != null)
            {
                try { _env.Dispose(); } catch { }
                _env = null;
            }
        }
    }

    /// <summary>Лёгкая реальная реализация части EMRAPI для Play-Mode симулятора.</summary>
    public class SimApi
    {
        private readonly Transform _scene;
        private readonly Transform _ui;
        private readonly EtmrSimulatorHost _host;
        public SimApi(Transform scene, Transform ui, EtmrSimulatorHost host) { _scene = scene; _ui = ui; _host = host; }

        // ---- Spawn готового префаба (как боевой EMRAPI.Scene.Spawn) ----
        public GameObject SceneSpawn(GameObject prefab)
        {
            if (prefab == null) { Debug.LogWarning("[ETMR-SIM] Spawn: prefab == null"); return null; }
            var go = UnityEngine.Object.Instantiate(prefab);
            go.transform.SetParent(_scene, false);
            return go;
        }
        public GameObject SceneSpawnAt(GameObject prefab, float x, float y, float z)
        {
            var go = SceneSpawn(prefab);
            if (go != null) go.transform.localPosition = new Vector3(x, y, z);
            return go;
        }

        // ---- Timer (делегирует хосту) ----
        public int  TimerRepeat(float interval, LuaFunction cb) => _host.AddTimer(interval, cb, true);
        public int  TimerDelay(float delay, LuaFunction cb)     => _host.AddTimer(delay, cb, false);
        public void TimerCancel(int id)                          => _host.CancelTimer(id);
        public void TimerCancelAll()                             => _host.CancelAllTimers();

        // ---- Scene ----
        public GameObject SceneGetRoot() => _scene.gameObject;
        public GameObject SceneCreateObject(string name)
        {
            var go = new GameObject(string.IsNullOrEmpty(name) ? "Object" : name);
            go.transform.SetParent(_scene, false);
            return go;
        }
        public GameObject SceneCreatePrimitive(string type)
        {
            var pt = PrimitiveType.Cube;
            switch ((type ?? "cube").ToLowerInvariant())
            {
                case "sphere":   pt = PrimitiveType.Sphere; break;
                case "capsule":  pt = PrimitiveType.Capsule; break;
                case "cylinder": pt = PrimitiveType.Cylinder; break;
                case "plane":    pt = PrimitiveType.Plane; break;
                case "quad":     pt = PrimitiveType.Quad; break;
            }
            var go = GameObject.CreatePrimitive(pt);
            go.transform.SetParent(_scene, false);
            return go;
        }
        public GameObject SceneFind(string name)
        {
            var t = _scene.Find(name);
            return t != null ? t.gameObject : null;
        }
        public void SceneDestroy(GameObject go) { if (go != null) UnityEngine.Object.Destroy(go); }
        public void SceneSetPosition(GameObject go, float x, float y, float z) { if (go) go.transform.localPosition = new Vector3(x, y, z); }
        public void SceneSetRotation(GameObject go, float x, float y, float z) { if (go) go.transform.localEulerAngles = new Vector3(x, y, z); }
        public void SceneSetScale(GameObject go, float x, float y, float z)    { if (go) go.transform.localScale = new Vector3(x, y, z); }
        public void SceneSetParent(GameObject c, GameObject p) { if (c) c.transform.SetParent(p ? p.transform : _scene, false); }
        public void SceneSetColor(GameObject go, float r, float g, float b, float a)
        {
            if (!go) return;
            var rend = go.GetComponent<Renderer>();
            if (rend != null) rend.material.color = new Color(r, g, b, a);
        }

        // ---- UI ----
        public GameObject UICreatePanel(float width, float height)
        {
            var go = new GameObject("Panel", typeof(RectTransform), typeof(Image));
            go.transform.SetParent(_ui, false);
            var rt = (RectTransform)go.transform;
            rt.sizeDelta = new Vector2(width, height);
            go.GetComponent<Image>().color = new Color(0, 0, 0, 0.4f);
            return go;
        }
        public GameObject UICreateButton(GameObject parent, string text, LuaFunction callback)
        {
            var go = new GameObject("Button", typeof(RectTransform), typeof(Image), typeof(Button));
            go.transform.SetParent(parent ? parent.transform : _ui, false);
            ((RectTransform)go.transform).sizeDelta = new Vector2(200, 48);
            go.GetComponent<Image>().color = new Color(0.2f, 0.5f, 0.9f, 1f);
            var label = new GameObject("Text", typeof(RectTransform), typeof(Text));
            label.transform.SetParent(go.transform, false);
            var t = label.GetComponent<Text>();
            t.text = text; t.alignment = TextAnchor.MiddleCenter; t.color = Color.white;
            t.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            ((RectTransform)label.transform).anchorMin = Vector2.zero;
            ((RectTransform)label.transform).anchorMax = Vector2.one;
            ((RectTransform)label.transform).sizeDelta = Vector2.zero;
            if (callback != null)
                go.GetComponent<Button>().onClick.AddListener(() => callback.Call());
            return go;
        }
        public GameObject UICreateText(GameObject parent, string text)
        {
            var go = new GameObject("Text", typeof(RectTransform), typeof(Text));
            go.transform.SetParent(parent ? parent.transform : _ui, false);
            var t = go.GetComponent<Text>();
            t.text = text; t.color = Color.white;
            t.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            ((RectTransform)go.transform).sizeDelta = new Vector2(300, 40);
            return go;
        }
        public void UISetText(GameObject el, string text)
        {
            if (!el) return;
            var t = el.GetComponent<Text>();
            if (t == null) t = el.GetComponentInChildren<Text>();
            if (t != null) t.text = text;
        }
        public void UISetActive(GameObject el, bool active) { if (el) el.SetActive(active); }
    }
}
#endif