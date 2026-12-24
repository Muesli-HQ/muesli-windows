using System.Globalization;

namespace Muesli.Windows.Core.Insights;

public static class CompactNumber
{
    private const int Step = 1_000;
    private static readonly string[] Suffixes = ["", "K", "M", "B"];

    public static string Format(int value, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        if (value < Step) return value.ToString("N0", culture);
        var scaled = (decimal)value;
        var suffix = 0;
        while (Rounded(scaled) >= Step && suffix < Suffixes.Length - 1)
        {
            scaled /= Step;
            suffix++;
        }

        return Rounded(scaled).ToString("0.#", culture) + Suffixes[suffix];
    }

    private static decimal Rounded(decimal value) => Math.Round(value, value < 10 ? 1 : 0, MidpointRounding.ToEven);
}
