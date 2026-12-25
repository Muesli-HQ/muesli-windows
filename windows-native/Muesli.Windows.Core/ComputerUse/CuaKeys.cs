using System.Runtime.InteropServices;

namespace Muesli.Windows.ComputerUse;

public static class CuaKeys
{
    public const ushort Backspace = 0x08, Tab = 0x09, Enter = 0x0D, Shift = 0x10, Control = 0x11, Alt = 0x12, Escape = 0x1B, Space = 0x20, Delete = 0x2E, F4 = 0x73;

    private static readonly Dictionary<string, ushort> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["enter"] = Enter, ["return"] = Enter, ["kp_enter"] = Enter, ["numpad_enter"] = Enter,
        ["tab"] = Tab, ["escape"] = Escape, ["esc"] = Escape, ["backspace"] = Backspace, ["back_space"] = Backspace,
        ["delete"] = Delete, ["del"] = Delete, ["insert"] = 0x2D, ["space"] = Space, ["spacebar"] = Space,
        ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27,
        ["arrowup"] = 0x26, ["arrowdown"] = 0x28, ["arrowleft"] = 0x25, ["arrowright"] = 0x27,
        ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["page_up"] = 0x21, ["prior"] = 0x21,
        ["pagedown"] = 0x22, ["page_down"] = 0x22, ["next"] = 0x22, ["capslock"] = 0x14, ["caps_lock"] = 0x14,
        ["menu"] = 0x5D, ["apps"] = 0x5D, ["contextmenu"] = 0x5D, ["printscreen"] = 0x2C, ["print"] = 0x2C,
        ["numpad_add"] = 0x6B, ["kp_add"] = 0x6B, ["numpad_subtract"] = 0x6D, ["kp_subtract"] = 0x6D,
        ["numpad_multiply"] = 0x6A, ["kp_multiply"] = 0x6A, ["numpad_divide"] = 0x6F, ["kp_divide"] = 0x6F,
        ["numpad_decimal"] = 0x6E, ["kp_decimal"] = 0x6E,
    };

    private static readonly Dictionary<string, char> PunctuationKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["period"] = '.', ["dot"] = '.', ["comma"] = ',', ["slash"] = '/', ["backslash"] = '\\', ["semicolon"] = ';',
        ["colon"] = ':', ["apostrophe"] = '\'', ["quote"] = '\'', ["quotedbl"] = '"', ["minus"] = '-', ["hyphen"] = '-',
        ["equal"] = '=', ["equals"] = '=', ["plus"] = '+', ["bracketleft"] = '[', ["bracketright"] = ']',
        ["braceleft"] = '{', ["braceright"] = '}', ["grave"] = '`', ["question"] = '?', ["greater"] = '>', ["less"] = '<',
        ["exclam"] = '!', ["at"] = '@', ["numbersign"] = '#', ["dollar"] = '$', ["percent"] = '%', ["asterisk"] = '*',
        ["underscore"] = '_', ["bar"] = '|', ["asciitilde"] = '~', ["parenleft"] = '(', ["parenright"] = ')',
    };

    private static readonly HashSet<string> WindowsKeyNames = new(StringComparer.OrdinalIgnoreCase)
        { "win", "windows", "super", "super_l", "super_r", "os", "lwin", "rwin", "windows_l", "windows_r" };

    public static IReadOnlyList<ushort> Parse(CuaToolCall call) => Parse(call.String("key") ?? "", call.Strings("modifiers"));

    public static IReadOnlyList<ushort> Parse(string key, IEnumerable<string> modifiers)
    {
        var parts = modifiers.Concat(key.Split('+', StringSplitOptions.TrimEntries)).Where(part => part.Length > 0).ToList();
        if (key.EndsWith("++", StringComparison.Ordinal)) parts.Add("plus");
        if (parts.Count == 0) throw new ArgumentException("No key was given.");
        if (parts.Any(WindowsKeyNames.Contains)) throw new ArgumentException("The Windows key is not allowed.");
        var keys = parts.SelectMany(part => ModifierCode(part) is { } modifier ? [modifier] : KeyCodes(part)).Distinct().ToList();
        return keys.Where(IsModifier).Concat(keys.Where(code => !IsModifier(code))).ToArray();
    }

    private static ushort? ModifierCode(string name) => name.ToLowerInvariant() switch
    {
        "ctrl" or "control" or "control_l" or "control_r" or "ctl" or "command" or "cmd" or "meta" or "⌘" or "^" => Control,
        "shift" or "shift_l" or "shift_r" or "⇧" => Shift,
        "alt" or "alt_l" or "alt_r" or "option" or "opt" or "menu_l" or "⌥" => Alt,
        _ => null,
    };

    private static bool IsModifier(ushort code) => code is Control or Shift or Alt;

    private static IEnumerable<ushort> KeyCodes(string name)
    {
        if (NamedKeys.TryGetValue(name, out var named)) return [named];
        var lower = name.ToLowerInvariant();
        if (lower.Length is >= 2 and <= 3 && lower[0] == 'f' && int.TryParse(lower[1..], out var function) && function is >= 1 and <= 24)
            return [(ushort)(0x70 + function - 1)];
        foreach (var prefix in new[] { "kp_", "numpad_", "numpad" })
            if (lower.StartsWith(prefix, StringComparison.Ordinal) && lower.Length == prefix.Length + 1 && char.IsDigit(lower[^1]))
                return [(ushort)(0x60 + lower[^1] - '0')];
        var character = PunctuationKeys.TryGetValue(name, out var punctuation) ? punctuation : name.Length == 1 ? name[0] : '\0';
        if (character == '\0') throw new ArgumentException($"Unknown key '{name}'.");
        if (char.IsLetter(character)) return [(ushort)char.ToUpperInvariant(character)];
        var scan = VkKeyScanW(character);
        if (scan == -1) throw new ArgumentException($"Key '{name}' is not on this keyboard layout.");
        var codes = new List<ushort>();
        var shiftState = (scan >> 8) & 0xFF;
        if ((shiftState & 1) != 0) codes.Add(Shift);
        if ((shiftState & 2) != 0) codes.Add(Control);
        if ((shiftState & 4) != 0) codes.Add(Alt);
        codes.Add((ushort)(scan & 0xFF));
        return codes;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern short VkKeyScanW(char character);
}
