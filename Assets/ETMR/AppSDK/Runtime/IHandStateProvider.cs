namespace ETMR.AppSDK
{
    /// <summary>Живая привязка прокси к реальному распознавателю жестов. Снимается при выключении.</summary>
    [System.Reflection.Obfuscation(Exclude = true)]
    public interface IHandStateBinding
    {
        void Unbind();
    }

    /// <summary>
    /// Поставщик распознавания жестов. Реализуется в ОСНОВНОМ проекте поверх ViveHandTracking
    /// (создаёт и настраивает реальный HandStateChecker). SDK знает только этот интерфейс.
    /// </summary>
    [System.Reflection.Obfuscation(Exclude = true)]
    public interface IHandStateProvider
    {
        /// <summary>Привязать прокси: создать/настроить реальный checker и форвардить состояния в proxy.RaiseState.</summary>
        IHandStateBinding Bind(HandStateProxy proxy);
    }
}
