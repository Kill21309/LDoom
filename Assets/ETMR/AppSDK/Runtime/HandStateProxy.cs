using UnityEngine;
using UnityEngine.Events;
using UnityEngine.Scripting;

namespace ETMR.AppSDK
{
    [Preserve]
    [System.Reflection.Obfuscation(Exclude = true)]
    [System.Serializable] public class HandStateEvent : UnityEvent<int> {}

    /// <summary>
    /// Прослойка распознавания жестов. Вешается на объект в шаблоне; реальный HandStateChecker
    /// в шаблон тащить НЕ нужно. В рантайме основного проекта прокси привязывается к настоящему
    /// распознавателю через EtmrHandState.Provider. Если провайдера нет (шаблон/симулятор) —
    /// работает клавиатурный симулятор, чтобы тестировать логику без устройства.
    ///
    /// Состояния: 0 = простаивает, 1 = подготовка (Prepare), 2 = срабатывание (Trigger).
    /// </summary>
    [Preserve]
    [System.Reflection.Obfuscation(Exclude = true)]
    public class HandStateProxy : MonoBehaviour
    {
        [Header("Условие подготовки (Prepare = state 1)")]
        public HandGesture prepareLeft  = HandGesture.None;
        public HandGesture prepareRight = HandGesture.Point;

        [Header("Условие срабатывания (Trigger = state 2)")]
        public HandGesture triggerLeft  = HandGesture.None;
        public HandGesture triggerRight = HandGesture.Fist;

        [Header("Параметры устойчивости")]
        [Tooltip("Сколько кадров жест должен держаться, чтобы засчитаться.")]
        public int minMatchFrames = 3;
        [Tooltip("Сколько кадров пропажи жеста терпеть до сброса.")]
        public int maxMissingFrames = 5;
        [Tooltip("Разрешить срабатывание без фазы подготовки.")]
        public bool canSkipPrepare = false;

        [Header("Колбэки")]
        [Tooltip("Вызывается при смене состояния (0/1/2).")]
        public HandStateEvent onStateChanged = new HandStateEvent();

        [Tooltip("Опционально: LuaBehaviour, в котором дёрнуть функцию при смене состояния.")]
        public LuaBehaviour luaTarget;
        [Tooltip("Имя Lua-функции: function(state).")]
        public string luaFunction = "onHandState";

        [Header("Симулятор (когда нет реального провайдера)")]
        [Tooltip("Клавиша, имитирующая срабатывание (state 2 пока зажата).")]
        public KeyCode simulateKey = KeyCode.Space;

        public int State { get; private set; }

        private IHandStateBinding _binding;
        private bool _useSim;
        private bool _simHeld;

        private void OnEnable()
        {
            EtmrHandState.ProviderChanged += Rebind;
            Rebind();
        }

        private void OnDisable()
        {
            EtmrHandState.ProviderChanged -= Rebind;
            _binding?.Unbind();
            _binding = null;
            _useSim = false;
        }

        private void Rebind()
        {
            _binding?.Unbind();
            _binding = null;

            var provider = EtmrHandState.Provider;
            if (provider != null)
            {
                _useSim = false;
                _binding = provider.Bind(this);   // основной проект создаст реальный checker
            }
            else
            {
                _useSim = true;                    // шаблон / симулятор
            }
        }

        private void Update()
        {
            if (!_useSim) return;
            bool held = Input.GetKey(simulateKey);
            if (held && !_simHeld) { _simHeld = true;  RaiseState(2); }
            else if (!held && _simHeld) { _simHeld = false; RaiseState(0); }
        }

        /// <summary>Вызывается провайдером (или симулятором) при смене состояния. Публично — провайдер живёт в другом классе.</summary>
        public void RaiseState(int newState)
        {
            if (newState == State) return;
            State = newState;
            onStateChanged?.Invoke(newState);
            if (luaTarget != null && !string.IsNullOrEmpty(luaFunction))
                luaTarget.Call(luaFunction, newState);
        }
    }
}
