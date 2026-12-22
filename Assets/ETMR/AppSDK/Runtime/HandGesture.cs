using System;

namespace ETMR.AppSDK
{
    /// <summary>
    /// Жесты руки для HandStateProxy. Битовые значения СОВПАДАЮТ с ViveHandTracking.HandFlag,
    /// поэтому основной проект приводит их напрямую. SDK при этом не зависит от движка.
    /// </summary>
    [Flags]
    [System.Reflection.Obfuscation(Exclude = true)]
    public enum HandGesture
    {
        None       = 0,
        NoHand     = 1,
        Unknown    = 2,
        Point      = 4,
        Fist       = 8,
        OK         = 16,
        Like       = 32,
        Five       = 64,
        Victory    = 128,
        Pinch      = 1 << 13,
        Custom1    = 1 << 16,
        Custom2    = 1 << 17,
        Custom3    = 1 << 18,
        Any        = ~0,
    }
}
