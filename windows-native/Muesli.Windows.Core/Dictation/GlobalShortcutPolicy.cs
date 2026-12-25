using Muesli.Windows.Core.Contracts;

namespace Muesli.Windows.Services;

public static class GlobalShortcutPolicy
{
    public const string Format =
        "Press F1–F24, tap Right Ctrl, Alt, Shift or Win on its own, or hold Ctrl, Alt or Win and press another key. " +
        "A letter with Ctrl also needs Shift, Alt or Win.";

    public static bool Allows(HotkeyGesture gesture)
    {
        var key = gesture.VirtualKey;
        if (HotkeyGestureParser.IsModifierOnly(gesture) || IsFunctionKey(key)) return true;
        if (IsEditingKey(key)) return false;
        return gesture.Modifiers == HotkeyModifiers.Control
            ? IsDigit(key) || IsSpaceOrArrow(key)
            : (gesture.Modifiers & ~HotkeyModifiers.Shift) != HotkeyModifiers.None;
    }

    private static bool IsFunctionKey(int key) => key is >= 0x70 and <= 0x87;

    private static bool IsDigit(int key) => key is >= 0x30 and <= 0x39;

    private static bool IsSpaceOrArrow(int key) => key is 0x20 or (>= 0x25 and <= 0x28);

    private static bool IsEditingKey(int key) => key is 0x08 or 0x09 or 0x0D or 0x1B or 0x2E;
}
