using Muesli.Windows.Core.Contracts;

namespace Muesli.Windows.Services;

/// <summary>One key of the on-screen keyboard in setup.</summary>
/// <param name="Id">Stable name from the key's place on a US keyboard, such as "KeyQ" or "RightCtrl".</param>
/// <param name="Label">What is printed on the key in the current Windows layout.</param>
/// <param name="Width">Width in units of one letter key.</param>
/// <param name="VirtualKey">The Windows virtual-key code the key sends.</param>
/// <param name="Gesture">The key's name in a shortcut, or null when Muesli cannot listen for it.</param>
/// <param name="Modifier">The modifier the key holds down, or None.</param>
public sealed record ShortcutKey(
    string Id, string Label, double Width, int VirtualKey, string? Gesture, HotkeyModifiers Modifier = HotkeyModifiers.None)
{
    /// <summary>Right Ctrl, Alt, Shift and Win work alone as a hold key; the left ones only join a combination.</summary>
    public bool IsRightModifier => Modifier != HotkeyModifiers.None && Gesture is not null;

    public string AccessibleName => Id switch
    {
        "LeftCtrl" => "Left Ctrl",
        "LeftShift" => "Left Shift",
        "LeftAlt" => "Left Alt",
        "LeftWin" => "Left Windows",
        "RightWin" => "Right Windows",
        _ => Gesture ?? Label
    };
}

/// <summary>
/// The Windows keyboard setup draws. Keys are placed by scan code, and their meaning comes from the
/// user's own layout, so the key drawn as "A" on an AZERTY keyboard is the one that sends A.
/// </summary>
public static class ShortcutKeyboard
{
    private sealed record Place(string Id, string Label, int ScanCode, int UsVirtualKey, double Width = 1, HotkeyModifiers Modifier = HotkeyModifiers.None);

    private static readonly Place[][] Places =
    [
        [
            new("Escape", "Esc", 0x01, 0x1B, 1.5),
            .. Enumerable.Range(1, 12).Select(number => new Place($"F{number}", $"F{number}", 0, 0x70 + number - 1, 1.125))
        ],
        [
            new("Backquote", "`", 0x29, 0xC0),
            .. "1234567890".Select((digit, index) => new Place($"Digit{digit}", $"{digit}", 0x02 + index, digit)),
            new("Minus", "-", 0x0C, 0xBD), new("Equal", "=", 0x0D, 0xBB),
            new("Backspace", "Backspace", 0x0E, 0x08, 2)
        ],
        [
            new("Tab", "Tab", 0x0F, 0x09, 1.5),
            .. Letters("QWERTYUIOP", 0x10),
            new("BracketLeft", "[", 0x1A, 0xDB), new("BracketRight", "]", 0x1B, 0xDD), new("Backslash", "\\", 0x2B, 0xDC, 1.5)
        ],
        [
            new("CapsLock", "Caps", 0x3A, 0x14, 1.75),
            .. Letters("ASDFGHJKL", 0x1E),
            new("Semicolon", ";", 0x27, 0xBA), new("Quote", "'", 0x28, 0xDE), new("Enter", "Enter", 0x1C, 0x0D, 2.25)
        ],
        [
            new("LeftShift", "Shift", 0x2A, 0xA0, 2.25, HotkeyModifiers.Shift),
            .. Letters("ZXCVBNM", 0x2C),
            new("Comma", ",", 0x33, 0xBC), new("Period", ".", 0x34, 0xBE), new("Slash", "/", 0x35, 0xBF),
            new("RightShift", "Shift", 0, 0xA1, 2.75, HotkeyModifiers.Shift)
        ],
        [
            new("LeftCtrl", "Ctrl", 0, 0xA2, 1.25, HotkeyModifiers.Control),
            new("LeftWin", "Win", 0, 0x5B, 1.25, HotkeyModifiers.Windows),
            new("LeftAlt", "Alt", 0, 0xA4, 1.25, HotkeyModifiers.Alt),
            new("Space", "Space", 0, 0x20, 6.25),
            new("RightAlt", "Alt", 0, 0xA5, 1.25, HotkeyModifiers.Alt),
            new("RightWin", "Win", 0, 0x5C, 1.25, HotkeyModifiers.Windows),
            new("Menu", "Menu", 0, 0x5D, 1.25),
            new("RightCtrl", "Ctrl", 0, 0xA3, 1.25, HotkeyModifiers.Control)
        ],
        [
            new("Insert", "Ins", 0, 0x2D, 1.5), new("Delete", "Del", 0, 0x2E, 1.5),
            new("Home", "Home", 0, 0x24, 1.5), new("End", "End", 0, 0x23, 1.5),
            new("PageUp", "PgUp", 0, 0x21, 1.5), new("PageDown", "PgDn", 0, 0x22, 1.5),
            new("Left", "←", 0, 0x25, 1.5), new("Up", "↑", 0, 0x26, 1.5),
            new("Down", "↓", 0, 0x28, 1.5), new("Right", "→", 0, 0x27, 1.5)
        ]
    ];

    /// <summary>F13 to F24: few keyboards have them, but remappers and programmable keys send them.</summary>
    public static IReadOnlyList<ShortcutKey> ExtendedFunctionKeys { get; } =
        [.. Enumerable.Range(13, 12).Select(number => new ShortcutKey($"F{number}", $"F{number}", 1.25, 0x70 + number - 1, $"F{number}"))];

    /// <param name="layoutKey">The virtual key a scan code sends in the current layout; 0 when unknown.</param>
    /// <param name="layoutLabel">The character printed on a virtual key; null when unknown.</param>
    public static IReadOnlyList<IReadOnlyList<ShortcutKey>> Rows(Func<int, int>? layoutKey = null, Func<int, string?>? layoutLabel = null) =>
        [.. Places.Select(row => (IReadOnlyList<ShortcutKey>)[.. row.Select(place => ToKey(place, layoutKey, layoutLabel))])];

    private static ShortcutKey ToKey(Place place, Func<int, int>? layoutKey, Func<int, string?>? layoutLabel)
    {
        if (place.Modifier != HotkeyModifiers.None)
        {
            var alone = HotkeyGestureParser.IsRightSideModifier(place.UsVirtualKey) ? $"Right {place.Label}" : null;
            return new ShortcutKey(place.Id, place.Label, place.Width, place.UsVirtualKey, alone, place.Modifier);
        }

        var virtualKey = place.UsVirtualKey;
        // Only the character keys move between layouts.
        var moves = place.Label.Length == 1 && place.ScanCode != 0;
        if (moves && layoutKey?.Invoke(place.ScanCode) is > 0 and var mapped) virtualKey = mapped;
        var gesture = HotkeyRecorderCore.KeyLabel(virtualKey);
        // Letters and digits are named by their key, so a shortcut reads the same as the key it uses.
        var label = !moves ? place.Label : gesture ?? Printable(layoutLabel?.Invoke(virtualKey)) ?? place.Label;
        return new ShortcutKey(place.Id, label, place.Width, virtualKey, gesture);
    }

    private static string? Printable(string? label) =>
        string.IsNullOrWhiteSpace(label) || label.Any(char.IsControl) ? null : label;

    private static IEnumerable<Place> Letters(string letters, int firstScanCode) =>
        letters.Select((letter, index) => new Place($"Key{letter}", $"{letter}", firstScanCode + index, letter));
}
