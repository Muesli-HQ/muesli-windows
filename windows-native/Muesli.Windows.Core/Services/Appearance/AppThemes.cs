namespace Muesli.Windows.Services.Appearance;

public static class AppThemes
{
    public const string FollowWindows = "system";
    public const string Light = "light";
    public const string Dark = "dark";
    public const string UltraDark = MuesliUltraDarkPalette.ThemeName;

    public static IReadOnlyList<string> All { get; } = [FollowWindows, Light, Dark, UltraDark];

    public static string Normalize(string? theme)
    {
        if (string.IsNullOrWhiteSpace(theme)) return Dark;
        return All.FirstOrDefault(known => known.Equals(theme.Trim(), StringComparison.OrdinalIgnoreCase)) ?? FollowWindows;
    }

    public static int IndexOf(string? theme)
    {
        var normalized = Normalize(theme);
        return All.TakeWhile(known => known != normalized).Count();
    }
}
