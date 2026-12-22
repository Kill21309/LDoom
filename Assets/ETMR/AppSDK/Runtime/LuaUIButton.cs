using UnityEngine;
using UnityEngine.Scripting;
using UnityEngine.UI;

namespace ETMR.AppSDK
{
    /// <summary>
    /// Мост UI-кнопки → Lua. Вешается на объект с компонентом Button.
    /// По клику вызывает Lua-функцию с именем <see cref="function"/> в окружении
    /// целевого <see cref="LuaBehaviour"/> (если target не задан — ищет в родителях).
    ///
    /// Зачем отдельный компонент: в проекте НЕТ XLua-обёрток для UnityEvent/Button,
    /// поэтому вешать onClick:AddListener(luaFn) прямо из Lua ненадёжно (упадёт на
    /// IL2CPP/iOS). Здесь подписка делается на стороне C# — безопасно везде.
    ///
    /// В Lua функция получает строку <see cref="argument"/> (может быть пустой),
    /// что позволяет одной функцией обслуживать несколько кнопок:
    ///   function onButton(arg)  ...  end
    /// </summary>
    [Preserve]
    [System.Reflection.Obfuscation(Exclude = true)]
    [RequireComponent(typeof(Button))]
    [DisallowMultipleComponent]
    public class LuaUIButton : MonoBehaviour
    {
        [Tooltip("Какой LuaBehaviour дёргать. Пусто = искать в этом объекте и родителях.")]
        public LuaBehaviour target;

        [Tooltip("Имя Lua-функции, которая вызовется по клику.")]
        public string function = "onButton";

        [Tooltip("Строковый аргумент, передаётся в Lua-функцию (необязательно).")]
        public string argument = "";

        private Button _button;

        private void Awake()
        {
            _button = GetComponent<Button>();
            if (target == null) target = GetComponentInParent<LuaBehaviour>();
            if (_button != null) _button.onClick.AddListener(Invoke);
        }

        private void OnDestroy()
        {
            if (_button != null) _button.onClick.RemoveListener(Invoke);
        }

        private void Invoke()
        {
            if (target == null)
            {
                Debug.LogWarning("[LuaUIButton] target (LuaBehaviour) не найден на " + name);
                return;
            }
            if (string.IsNullOrEmpty(function)) return;
            target.Call(function, argument);
        }
    }
}
