using Muesli.Windows.Core.Contracts;

namespace Muesli.Windows.Services;

/// <summary>
/// macOS "Meeting Recording" shortcut (<c>ShortcutHotkeyPolicy.validateMeetingRecordingHotkey</c>):
/// one press starts a meeting, the next stops it. It must be a modifier + key. A lone key such as
/// F8 or Right Ctrl would start capture on an ordinary key press (Right Ctrl + C), and unlike a
/// dictation shortcut a started meeting is not cancelled by the next key.
/// </summary>
public static class MeetingRecordingShortcut
{
    /// <summary>macOS ⌘⇧R.</summary>
    public const string DefaultGesture = "Ctrl+Shift+R";

    public const string NeedsCombination = "Choose a modifier + key for the meeting shortcut, such as Ctrl+Shift+R.";

    public static string Normalize(string? gesture) =>
        string.IsNullOrWhiteSpace(gesture) ? DefaultGesture : gesture.Trim();

    /// <summary>
    /// Why <paramref name="gesture"/> cannot be the meeting shortcut next to the dictation shortcut,
    /// or null when it can.
    /// </summary>
    public static string? Problem(string? gesture, string? dictationHotkey)
    {
        HotkeyGesture parsed;
        try { parsed = HotkeyGestureParser.Parse(gesture); }
        catch (InvalidOperationException exception) { return exception.Message; }
        if (HotkeyGestureParser.IsEscape(parsed.VirtualKey)) return "Escape is reserved for cancelling dictation.";
        if (parsed.Modifiers == HotkeyModifiers.None) return NeedsCombination;
        return SameGesture(parsed, dictationHotkey)
            ? $"{parsed.DisplayName} is already the dictation shortcut. Choose a different meeting shortcut."
            : null;
    }

    /// <summary>Whether a new dictation shortcut would take the enabled meeting shortcut's keys.</summary>
    public static bool TakesMeetingShortcut(string dictationHotkey, MuesliSettings settings) =>
        settings.MeetingRecordingHotkeyEnabled && SameGesture(dictationHotkey, settings.MeetingRecordingHotkey);

    private static bool SameGesture(HotkeyGesture parsed, string? other)
    {
        try
        {
            var second = HotkeyGestureParser.Parse(other);
            return parsed.VirtualKey == second.VirtualKey && parsed.Modifiers == second.Modifiers;
        }
        catch (InvalidOperationException) { return false; }
    }

    private static bool SameGesture(string first, string? second)
    {
        try { return SameGesture(HotkeyGestureParser.Parse(first), second); }
        catch (InvalidOperationException) { return false; }
    }
}
