using System;
using UnityEngine;

namespace ETMR.AppSDK
{
    /// <summary>
    /// Пара «имя в Lua → Unity-объект». Прокидывается в окружение скрипта LuaBehaviour,
    /// чтобы разработчик из Lua обращался к объектам сцены: local btn = inj_button.
    /// </summary>
    [Serializable]
    [System.Reflection.Obfuscation(Exclude = true)]
    public class Injection
    {
        [Tooltip("Имя переменной, под которым объект будет виден в Lua-скрипте.")]
        public string name;

        [Tooltip("Любой Unity-объект: GameObject, Transform, компонент, ScriptableObject и т.д.")]
        public UnityEngine.Object value;
    }
}
