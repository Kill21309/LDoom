using System.Collections.Generic;

namespace ETMR.AppSDK
{
    /// <summary>
    /// Реестр всех активных LuaBehaviour по их Id. Позволяет одному скрипту найти
    /// другой и вызвать в нём функцию: EtmrFind('enemy'):Call('takeDamage', 10).
    /// </summary>
    [System.Reflection.Obfuscation(Exclude = true)]
    public static class LuaBehaviourRegistry
    {
        private static readonly Dictionary<string, LuaBehaviour> _byId = new Dictionary<string, LuaBehaviour>();

        public static void Add(LuaBehaviour b)
        {
            if (b == null || string.IsNullOrEmpty(b.Id)) return;
            _byId[b.Id] = b;
        }

        public static void Remove(LuaBehaviour b)
        {
            if (b == null || string.IsNullOrEmpty(b.Id)) return;
            if (_byId.TryGetValue(b.Id, out var cur) && cur == b)
                _byId.Remove(b.Id);
        }

        public static LuaBehaviour Find(string id)
        {
            return id != null && _byId.TryGetValue(id, out var b) ? b : null;
        }
    }
}
