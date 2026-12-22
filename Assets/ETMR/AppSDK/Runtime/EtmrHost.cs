using System;

namespace ETMR.AppSDK
{
    /// <summary>
    /// Глобальная точка доступа к текущему хосту. Реализацию устанавливает либо
    /// адаптер LuaAppRuntime (основной проект), либо EMRAPIHost (шаблон/симулятор).
    /// </summary>
    [System.Reflection.Obfuscation(Exclude = true)]
    public static class EtmrHost
    {
        public static IEtmrHost Current { get; private set; }

        /// <summary>Поднимается, когда хост стал доступен И готов (IsReady). LuaBehaviour подписывается на него.</summary>
        public static event Action Ready;

        public static bool IsReady => Current != null && Current.IsReady;

        public static void Register(IEtmrHost host)
        {
            Current = host;
        }

        public static void Unregister(IEtmrHost host)
        {
            if (Current == host) Current = null;
        }

        /// <summary>Хост вызывает это, когда его LuaEnv готов — будит ожидающие LuaBehaviour.</summary>
        public static void NotifyReady()
        {
            Ready?.Invoke();
        }
    }
}
