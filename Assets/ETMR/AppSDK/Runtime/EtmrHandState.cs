using System;

namespace ETMR.AppSDK
{
    /// <summary>
    /// Точка доступа к поставщику жестов. Основной проект регистрирует реальный провайдер;
    /// в шаблоне разработчика провайдера нет — HandStateProxy переходит на клавиатурный симулятор.
    /// </summary>
    [System.Reflection.Obfuscation(Exclude = true)]
    public static class EtmrHandState
    {
        public static IHandStateProvider Provider { get; private set; }
        public static event Action ProviderChanged;

        public static void Register(IHandStateProvider provider)
        {
            Provider = provider;
            ProviderChanged?.Invoke();
        }

        public static void Unregister(IHandStateProvider provider)
        {
            if (Provider == provider) { Provider = null; ProviderChanged?.Invoke(); }
        }
    }
}
