using Muesli.Windows.Core.Contracts;

namespace Muesli.Windows.Services;

/// <summary>
/// The macOS shortcut picker (<c>OnboardingKeyPicker</c>) without its UI: one click chooses a hold
/// key, and a modifier starts a combination that the next key completes. It proposes shortcuts and
/// shows what is in effect; checking and saving them belongs to its owner.
/// </summary>
public sealed class DictationShortcutBuilder
{
    private bool _savedToggle;
    private readonly HashSet<int> _held = [];

    /// <summary>The shortcut in effect.</summary>
    public string Shortcut { get; private set; } = "F8";

    /// <summary>Press to toggle is chosen. It is in effect once <see cref="Shortcut"/> is a combination.</summary>
    public bool Toggle { get; private set; }

    /// <summary>Modifiers clicked so far for a new combination.</summary>
    public HotkeyModifiers Modifiers { get; private set; }

    public bool IsRecording { get; private set; }

    /// <summary>A shortcut has been started but not finished, so what is on screen is not in effect.</summary>
    public bool NeedsKey => Modifiers != HotkeyModifiers.None || (Toggle && !DictationRecordingModes.IsCombination(Shortcut));

    public bool CanContinue => !IsRecording && !NeedsKey;

    /// <summary>What the key cap shows: the shortcut, or as much of a new one as is chosen.</summary>
    public string Display => Modifiers != HotkeyModifiers.None
        ? $"{Names(Modifiers)} + …"
        : NeedsKey ? "…" : Shortcut.Replace("+", " + ", StringComparison.Ordinal);

    public string Prompt => this switch
    {
        { IsRecording: true } => "Press your shortcut on the keyboard. Esc cancels.",
        { Modifiers: not HotkeyModifiers.None } => $"Now choose a key to go with {Names(Modifiers)}.",
        { NeedsKey: true } => "Choose Ctrl, Alt, Shift or Win to start a toggle shortcut.",
        { Toggle: true } => "Press your shortcut once to start dictation and again to finish.",
        _ => "Hold your shortcut while you speak. Release it to finish."
    };

    /// <summary>Shows a saved shortcut and drops whatever was being chosen.</summary>
    public void Show(string shortcut, bool toggle)
    {
        Shortcut = shortcut;
        Toggle = _savedToggle = toggle;
        Cancel();
    }

    /// <summary>Goes back to the shortcut and mode in effect.</summary>
    public void Cancel()
    {
        Toggle = _savedToggle;
        Modifiers = HotkeyModifiers.None;
        IsRecording = false;
        _held.Clear();
    }

    /// <summary>Changes the mode. False when it waits for a combination and must not be saved yet.</summary>
    public bool ChooseToggle(bool toggle)
    {
        Cancel();
        Toggle = toggle;
        return !NeedsKey;
    }

    public void StartRecording()
    {
        Modifiers = HotkeyModifiers.None;
        _held.Clear();
        IsRecording = true;
    }

    /// <summary>Ends a recording; a chosen Press to toggle keeps waiting for its combination.</summary>
    public void StopRecording()
    {
        IsRecording = false;
        _held.Clear();
    }

    /// <summary>Lights the physical key while it is down, so the user sees what was heard.</summary>
    public void PhysicalKey(RecorderKey key, bool down)
    {
        if (down && IsRecording) _held.Add(HotkeyRecorderCore.SideSpecificKey(key));
        else _held.Remove(HotkeyRecorderCore.SideSpecificKey(key));
    }

    public bool IsHeld(ShortcutKey key) => _held.Contains(key.VirtualKey);

    /// <summary>A click on the drawn keyboard.</summary>
    /// <returns>The shortcut it completes, or null while a combination is still missing its key.</returns>
    public string? Press(ShortcutKey key)
    {
        if (IsRecording) return null;
        if (key.Modifier != HotkeyModifiers.None)
        {
            if (Modifiers == HotkeyModifiers.None && !Toggle && key.IsRightModifier) return key.Gesture;
            Modifiers ^= key.Modifier;
            return null;
        }
        return Combine(key);
    }

    /// <summary>Whether a click can lead to a shortcut dictation accepts. The other keys are dimmed.</summary>
    public bool CanPress(ShortcutKey key, MuesliSettings settings) =>
        !IsRecording && (key.Modifier != HotkeyModifiers.None ||
            (Combine(key) is { } gesture && DictationShortcutPolicy.Problem(gesture, Toggle, settings) is null));

    /// <summary>The keys of the shortcut being chosen, or of the one in effect.</summary>
    public bool IsSelected(ShortcutKey key)
    {
        if (Modifiers != HotkeyModifiers.None) return Modifiers.HasFlag(key.Modifier) && key.Modifier != HotkeyModifiers.None;
        if (NeedsKey) return false;
        HotkeyGesture current;
        try { current = HotkeyGestureParser.Parse(Shortcut); }
        catch (InvalidOperationException) { return false; }
        return key.VirtualKey == current.VirtualKey ||
               (key.Modifier != HotkeyModifiers.None && current.Modifiers.HasFlag(key.Modifier));
    }

    private string? Combine(ShortcutKey key) =>
        key.Gesture is null ? null
        : Modifiers == HotkeyModifiers.None ? key.Gesture
        : $"{Names(Modifiers).Replace(" + ", "+", StringComparison.Ordinal)}+{key.Gesture}";

    private static string Names(HotkeyModifiers modifiers)
    {
        var names = new List<string>();
        if (modifiers.HasFlag(HotkeyModifiers.Control)) names.Add("Ctrl");
        if (modifiers.HasFlag(HotkeyModifiers.Shift)) names.Add("Shift");
        if (modifiers.HasFlag(HotkeyModifiers.Alt)) names.Add("Alt");
        if (modifiers.HasFlag(HotkeyModifiers.Windows)) names.Add("Win");
        return string.Join(" + ", names);
    }
}
