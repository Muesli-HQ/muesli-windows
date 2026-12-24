using System.Collections.Frozen;

namespace Muesli.Windows.Services.Appearance;

public static class MuesliUltraDarkPalette
{
    public const string ThemeName = "ultra_dark";
    public const int AccentFill = 0xFFFFFF;

    private static readonly FrozenDictionary<uint, uint> DarkToUltraDark = new Dictionary<uint, uint>
    {
        [0xFF0B0C0E] = 0xFF000000,
        [0xFF161719] = 0xFF000000,
        [0xFF202226] = 0xFF0A0A0A,
        [0xFF1C1D20] = 0xFF0A0A0A,
        [0xFF232528] = 0xFF181818,
        [0xFF262830] = 0xFF121212,
        [0xFF2E3340] = 0xFF222222,
        [0xFF2C2E31] = 0xFF212121,
        [0xFF33353C] = 0xFF202020,
        [0xFF3E4047] = 0xFF2C2C2C,
        [0xFF3A3D45] = 0xFF2C2C2C,
        [0xFF2B2D33] = 0xFF474747,
        [0x12FFFFFF] = 0x47FFFFFF,
        [0x1CFFFFFF] = 0x47FFFFFF,
        [0x24FFFFFF] = 0x47FFFFFF,
        [0x26FFFFFF] = 0x47FFFFFF,
        [0xEBFFFFFF] = 0xFFFFFFFF,
        [0xBDFFFFFF] = 0xCCFFFFFF,
        [0x8FFFFFFF] = 0xA6FFFFFF,
        [0x33000000] = 0x00000000
    }.ToFrozenDictionary();

    public static bool IsSelected(string? theme) =>
        string.Equals(theme?.Trim(), ThemeName, StringComparison.OrdinalIgnoreCase);

    public static uint FromDark(uint argb) => DarkToUltraDark.GetValueOrDefault(argb, argb);

    public static MuesliAccentRoles AccentRoles { get; } =
        new(AccentFill, MuesliAccentRoles.DarkInk, AccentFill, MuesliAccentRoles.DarkInk, MuesliAccentRoles.DarkInk);
}
