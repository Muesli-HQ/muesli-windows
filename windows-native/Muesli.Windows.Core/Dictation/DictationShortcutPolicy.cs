using Muesli.Windows.Core.Contracts;

namespace Muesli.Windows.Services;

/// <summary>
/// Which shortcuts setup accepts for dictation. The keyboard hook takes the shortcut away from every
/// other app, so a key people type or edit with must never be handed to it on its own.
/// </summary>
public static class DictationShortcutPolicy
{
    private const HotkeyModifiers Ctrl = HotkeyModifiers.Control, Shift = HotkeyModifiers.Shift,
        Alt = HotkeyModifiers.Alt, Win = HotkeyModifiers.Windows;

    /// <summary>
    /// Why <paramref name="gesture"/> cannot be the dictation shortcut, or null when it can.
    /// </summary>
    /// <param name="isAvailable">Whether Windows reports the shortcut as free; asked last.</param>
    /// <param name="inUse">The user already dictates with it, chosen in Settings: only what stops it from working counts.</param>
    public static string? Problem(string? gesture, bool toggle, MuesliSettings settings, Func<string, bool>? isAvailable = null, bool inUse = false)
    {
        // The settings parser falls back to F8 for old profiles. Empty setup input is incomplete.
        if (string.IsNullOrWhiteSpace(gesture)) return "muesli can't use that key. Choose another one.";
        HotkeyGesture parsed;
        try { parsed = HotkeyGestureParser.Parse(gesture); }
        catch (InvalidOperationException) { return "muesli can't use that key. Choose another one."; }

        var name = parsed.DisplayName;
        if (HotkeyGestureParser.IsEscape(parsed.VirtualKey)) return "Escape is reserved for cancelling dictation.";
        if (toggle && parsed.Modifiers == HotkeyModifiers.None) return DictationRecordingModes.ToggleNeedsCombination;
        if (!inUse)
        {
            if (IsWindowsShortcut(parsed)) return $"Windows uses {name}. Choose another shortcut.";
            if (parsed.Modifiers is HotkeyModifiers.None or Shift && !IsFunctionKey(parsed.VirtualKey) && !HotkeyGestureParser.IsModifierOnly(parsed))
                return $"{name} is used for typing. Add Ctrl, Alt or Win, or choose a function key.";
            if (IsEditingShortcut(parsed)) return $"Many apps use {name}. Choose another shortcut.";
        }
        if (MeetingRecordingShortcut.TakesMeetingShortcut(name, settings))
            return $"{name} is the meeting shortcut. Choose a different dictation shortcut.";
        return isAvailable is not null && !isAvailable(name)
            ? $"Another app is already using {name}. Choose another shortcut."
            : null;
    }

    /// <summary>Shortcuts Windows keeps for itself, including the two no app can listen for.</summary>
    private static bool IsWindowsShortcut(HotkeyGesture gesture)
    {
        var (key, held) = (gesture.VirtualKey, gesture.Modifiers);
        const int tab = 0x09, space = 0x20, delete = 0x2E, f4 = 0x73;
        // Microsoft reserves Win + a key for Windows; function keys and Ctrl or Alt + Win stay open.
        if (held is Win or (Win | Shift)) return !IsFunctionKey(key);
        return key switch
        {
            delete => held.HasFlag(Ctrl | Alt),
            tab => held.HasFlag(Alt) || held.HasFlag(Win),
            space => held is Alt or (Ctrl | Win),
            f4 => held is Alt or (Ctrl | Win) or (Alt | Shift),
            0x25 or 0x27 or 'D' => held == (Ctrl | Win), // move between, or add, a virtual desktop
            _ => false
        };
    }

    private static bool IsEditingShortcut(HotkeyGesture gesture)
    {
        var (key, held) = (gesture.VirtualKey, gesture.Modifiers);
        // Ctrl + a letter is copy, paste, undo, save, find, print or bold in nearly every app.
        return (IsEditingKey(key) && held is Ctrl or (Ctrl | Shift) or Alt) || (held == Ctrl && key is >= 'A' and <= 'Z');
    }

    /// <summary>Backspace, Tab, Enter, Delete, Insert, Home, End, Page Up and Down, and the arrows.</summary>
    private static bool IsEditingKey(int key) => key is 0x08 or 0x09 or 0x0D or (>= 0x21 and <= 0x28) or 0x2D or 0x2E;

    private static bool IsFunctionKey(int key) => key is >= 0x70 and <= 0x87;

    /// <summary>
    /// Saves the shortcut and its mode together and starts listening. When Windows refuses it, the
    /// previous pair is saved and listened for again, so a failed choice never replaces a working one.
    /// </summary>
    /// <param name="register">Installs the saved shortcut; null when it is listening, otherwise why not.</param>
    /// <returns>Null when the new shortcut is saved and listening, otherwise why it is not.</returns>
    public static string? Apply(
        string hotkey,
        string mode,
        Func<Func<MuesliSettings, MuesliSettings>, MuesliSettings> update,
        Func<string?> register)
    {
        MuesliSettings? previous = null;
        update(latest =>
        {
            previous = latest;
            return latest with { Hotkey = hotkey, DictationRecordingMode = mode };
        });
        string? failure = "muesli could not listen for this shortcut.";
        try
        {
            failure = register();
            return failure;
        }
        finally
        {
            if (failure is not null && previous is { } before)
            {
                update(latest => latest with { Hotkey = before.Hotkey, DictationRecordingMode = before.DictationRecordingMode });
                register();
            }
        }
    }
}
