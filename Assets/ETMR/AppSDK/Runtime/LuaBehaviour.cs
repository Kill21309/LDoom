using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.Scripting;
using XLua;

namespace ETMR.AppSDK
{
    /// <summary>
    /// Посредник Unity ↔ Lua. Вешается на объект в сцене/префабе. Указываешь Lua-скрипт
    /// (TextAsset или имя) и инъекции — компонент поднимает скрипт в ОБЩЕМ LuaEnv приложения,
    /// в изолированном окружении с доступом к глобалам (EMRAPI). Прокидывает жизненный цикл
    /// и даёт Call() для вызова Lua-функций из C#/других скриптов.
    ///
    /// Самодостаточен: не ссылается на код основного проекта, цепляется к хосту через EtmrHost
    /// в рантайме — поэтому компилируется и в пустом шаблоне разработчика.
    /// </summary>
    [Preserve]
    [System.Reflection.Obfuscation(Exclude = true)]
    [LuaCallCSharp]
    [DisallowMultipleComponent]
    public class LuaBehaviour : MonoBehaviour
    {
        [Header("Скрипт")]
        [Tooltip("Lua-исходник как TextAsset (.lua.txt / .bytes). Приоритетнее, чем имя — автоматически попадает в AssetBundle вместе с префабом.")]
        public TextAsset luaScript;

        [Tooltip("Если TextAsset не задан — имя скрипта, который хост разрешит через ResolveLuaSource (как require).")]
        public string luaScriptName;

        [Tooltip("Идентификатор для поиска этого компонента из других скриптов (EtmrFind). Необязателен.")]
        public string id;

        [Header("Инъекции")]
        [Tooltip("Unity-объекты, видимые в Lua по заданным именам.")]
        public List<Injection> injections = new List<Injection>();

        [Header("Жизненный цикл (какие Lua-функции вызывать)")]
        public bool callUpdate = true;
        public bool callFixedUpdate = false;
        public bool callLateUpdate = false;

        public string Id => id;
        public LuaTable ScriptTable => _scriptEnv;

        private LuaEnv _env;
        private LuaTable _scriptEnv;        // изолированное окружение скрипта
        private bool _started;
        private bool _pending;              // ждём готовности хоста

        // кэш делегатов жизненного цикла
        private Action _luaStart, _luaUpdate, _luaFixedUpdate, _luaLateUpdate, _luaEnable, _luaDisable, _luaDestroy;

        // ---------- Unity lifecycle ----------

        private void OnEnable()
        {
            LuaBehaviourRegistry.Add(this);
            TryInit();
            if (_started) _luaEnable?.Invoke();
        }

        private void TryInit()
        {
            if (_started || _pending) return;
            if (EtmrHost.IsReady) { Init(); }
            else { _pending = true; EtmrHost.Ready += OnHostReady; }
        }

        private void OnHostReady()
        {
            EtmrHost.Ready -= OnHostReady;
            _pending = false;
            if (isActiveAndEnabled) { Init(); _luaEnable?.Invoke(); }
        }

        private void Init()
        {
            if (_started) return;
            var host = EtmrHost.Current;
            if (host == null || host.Env == null)
            {
                Debug.LogError($"[LuaBehaviour:{name}] Хост недоступен — скрипт не запущен.");
                return;
            }
            _env = host.Env;

            string code = ResolveCode(host);
            if (string.IsNullOrEmpty(code))
            {
                Debug.LogError($"[LuaBehaviour:{name}] Не найден Lua-исходник (luaScript / luaScriptName='{luaScriptName}').");
                return;
            }

            // изолированное окружение: __index = глобальный стол (доступ к EMRAPI и т.п.)
            _scriptEnv = _env.NewTable();
            using (var meta = _env.NewTable())
            {
                meta.Set("__index", _env.Global);
                _scriptEnv.SetMetaTable(meta);
            }

            // стандартные ссылки
            _scriptEnv.Set("self", this);
            _scriptEnv.Set("gameObject", gameObject);
            _scriptEnv.Set("transform", transform);

            // инъекции
            if (injections != null)
                foreach (var inj in injections)
                    if (inj != null && !string.IsNullOrEmpty(inj.name))
                        _scriptEnv.Set(inj.name, inj.value);

            string chunkName = luaScript != null ? luaScript.name : (luaScriptName ?? "lua_behaviour");
            try
            {
                _env.DoString(code, "@" + chunkName, _scriptEnv);
            }
            catch (Exception e)
            {
                Debug.LogError($"[LuaBehaviour:{name}] Ошибка выполнения Lua '{chunkName}': {e.Message}");
                return;
            }

            // кэш функций жизненного цикла (имена в стиле Unity, нижний регистр)
            _luaStart       = _scriptEnv.Get<Action>("start");
            _luaUpdate      = _scriptEnv.Get<Action>("update");
            _luaFixedUpdate = _scriptEnv.Get<Action>("fixedUpdate");
            _luaLateUpdate  = _scriptEnv.Get<Action>("lateUpdate");
            _luaEnable      = _scriptEnv.Get<Action>("onEnable");
            _luaDisable     = _scriptEnv.Get<Action>("onDisable");
            _luaDestroy     = _scriptEnv.Get<Action>("onDestroy");

            _started = true;
            _luaStart?.Invoke();
        }

        private string ResolveCode(IEtmrHost host)
        {
            if (luaScript != null) return luaScript.text;
            if (!string.IsNullOrEmpty(luaScriptName)) return host.ResolveLuaSource(luaScriptName);
            return null;
        }

        private void Update()        { if (_started && callUpdate)      _luaUpdate?.Invoke(); }
        private void FixedUpdate()   { if (_started && callFixedUpdate) _luaFixedUpdate?.Invoke(); }
        private void LateUpdate()    { if (_started && callLateUpdate)  _luaLateUpdate?.Invoke(); }

        private void OnDisable()
        {
            if (_started) _luaDisable?.Invoke();
            if (_pending) { EtmrHost.Ready -= OnHostReady; _pending = false; }
            LuaBehaviourRegistry.Remove(this);
        }

        private void OnDestroy()
        {
            if (_started) _luaDestroy?.Invoke();
            // освобождаем lua-объекты (общий env живёт у хоста — его НЕ трогаем)
            _luaStart = _luaUpdate = _luaFixedUpdate = _luaLateUpdate = _luaEnable = _luaDisable = _luaDestroy = null;
            _scriptEnv?.Dispose();
            _scriptEnv = null;
            _started = false;
        }

        // ---------- Публичный API: вызов Lua-функций извне ----------

        /// <summary>Вызвать Lua-функцию из окружения этого компонента (без возвращаемого значения).</summary>
        public void Call(string funcName, params object[] args)
        {
            if (!_started || _scriptEnv == null) return;
            using (var fn = _scriptEnv.Get<LuaFunction>(funcName))
            {
                if (fn == null)
                {
                    Debug.LogWarning($"[LuaBehaviour:{name}] Lua-функция '{funcName}' не найдена.");
                    return;
                }
                fn.Call(args);
            }
        }

        // ---------- Удобные хелперы (iOS-safe, без XLua-генерации TMP) ----------
        // Принимают как string (имя инъекции, backward-compat), так и GameObject напрямую.
        // С регистрацией типов в XLua конфиге разработчик может работать напрямую:
        //   valueText:GetComponent("TextMeshProUGUI").text = "hello"
        // Но хелперы остаются удобными шорткатами.

        /// <summary>Преобразует аргумент (string/GameObject/Component) в GameObject.</summary>
        private GameObject ResolveGameObject(object target)
        {
            if (target is string s) return FindInjection(s);
            if (target is GameObject go) return go;
            if (target is Component c) return c.gameObject;
            return null;
        }

        /// <summary>Вернуть инъекцию по имени как Unity-объект (или null).</summary>
        public UnityEngine.Object Get(string injectionName)
        {
            if (injections == null) return null;
            foreach (var inj in injections)
                if (inj != null && inj.name == injectionName) return inj.value;
            return null;
        }

        /// <summary>Вернуть GameObject инъекции по имени (backward-compat).</summary>
        public GameObject FindInjection(string injectionName)
        {
            var v = Get(injectionName);
            if (v is GameObject go) return go;
            if (v is Component c) return c.gameObject;
            return null;
        }

        /// <summary>Алиас для FindInjection (совместимость со старым кодом).</summary>
        public GameObject Find(string injectionName) => FindInjection(injectionName);

        /// <summary>
        /// Установить текст. Принимает GameObject напрямую или строку (имя инъекции).
        /// В Lua: self:SetText(valueText, count)     -- GameObject из инъекции
        ///        self:SetText("valueText", count)    -- backward-compat, по имени
        /// </summary>
        public void SetText(object target, object value)
        {
            var go = ResolveGameObject(target);
            if (go == null) { Debug.LogWarning($"[LuaBehaviour:{name}] SetText: target не найден (передано: {target})."); return; }
            string s = value == null ? string.Empty : value.ToString();
            foreach (var comp in go.GetComponents<Component>())
            {
                if (comp == null) continue;
                var p = comp.GetType().GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
                if (p != null && p.CanWrite && p.PropertyType == typeof(string)) { p.SetValue(comp, s); return; }
            }
            Debug.LogWarning($"[LuaBehaviour:{name}] SetText: на объекте '{go.name}' нет компонента со свойством text.");
        }

        /// <summary>Прочитать текст. Принимает GameObject или строку.</summary>
        public string GetText(object target)
        {
            var go = ResolveGameObject(target);
            if (go == null) return string.Empty;
            foreach (var comp in go.GetComponents<Component>())
            {
                if (comp == null) continue;
                var p = comp.GetType().GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
                if (p != null && p.CanRead && p.PropertyType == typeof(string)) return (string)p.GetValue(comp);
            }
            return string.Empty;
        }

        /// <summary>Показать/скрыть. Принимает GameObject или строку.</summary>
        public void SetActive(object target, bool active)
        {
            var go = ResolveGameObject(target);
            if (go != null) go.SetActive(active);
        }

        /// <summary>Вызвать Lua-функцию и получить результаты.</summary>
        public object[] CallWithResult(string funcName, params object[] args)
        {
            if (!_started || _scriptEnv == null) return Array.Empty<object>();
            using (var fn = _scriptEnv.Get<LuaFunction>(funcName))
                return fn != null ? fn.Call(args) : Array.Empty<object>();
        }
    }
}