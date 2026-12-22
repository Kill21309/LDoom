using XLua;

namespace ETMR.AppSDK
{
    /// <summary>
    /// Контракт «хоста» — среды, в которой живут приложения ETMR.
    /// Реализуется ДВУМЯ сторонами:
    ///   • в основном проекте  — адаптером поверх LuaAppRuntime (реальный EMRAPI, хенд-трекинг);
    ///   • в шаблоне разработчика — моком EMRAPIHost (Play-Mode симулятор).
    /// SDK НИКОГДА не ссылается на типы основного проекта напрямую — только на этот интерфейс.
    /// Поэтому SDK компилируется самостоятельно в пустом шаблоне.
    /// </summary>
    [System.Reflection.Obfuscation(Exclude = true)]
    public interface IEtmrHost
    {
        /// <summary>Общий LuaEnv приложения. Все LuaBehaviour делят его (общий EMRAPI, общение между скриптами).</summary>
        LuaEnv Env { get; }

        /// <summary>Готов ли хост (LuaEnv создан, EMRAPI проинициализирован).</summary>
        bool IsReady { get; }

        /// <summary>
        /// Разрешить исходник Lua по логическому имени (как require), если у LuaBehaviour не задан TextAsset.
        /// Возвращает текст скрипта или null. В основном проекте читает из IAppFileSystem,
        /// в моке — из Resources/папки шаблона.
        /// </summary>
        string ResolveLuaSource(string scriptName);
    }
}
