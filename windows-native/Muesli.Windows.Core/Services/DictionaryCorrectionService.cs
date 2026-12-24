namespace Muesli.Windows.Services;

public static class DictionaryCorrectionService
{
    public const double DefaultThreshold = DictionaryEntryRecord.DefaultMatchingThreshold;

    /// <summary>Loosest stored matching threshold the matcher will honour.</summary>
    public const double MinimumThreshold = 0.70;

    /// <summary>Strictest stored matching threshold the matcher will honour.</summary>
    public const double MaximumThreshold = 0.95;

    public static string Apply(string text, IEnumerable<DictionaryEntryRecord> entries) =>
        CustomWordMatcher.Apply(text ?? "", entries);

    internal static double JaroWinkler(string left, string right)
    {
        var a = left.ToLowerInvariant();
        var b = right.ToLowerInvariant();
        if (a == b)
        {
            return 1;
        }
        if (a.Length == 0 || b.Length == 0)
        {
            return 0;
        }

        var distance = Math.Max(a.Length, b.Length) / 2 - 1;
        var aMatches = new bool[a.Length];
        var bMatches = new bool[b.Length];
        var matches = 0;
        for (var i = 0; i < a.Length; i++)
        {
            var start = Math.Max(0, i - distance);
            var end = Math.Min(i + distance + 1, b.Length);
            for (var j = start; j < end; j++)
            {
                if (bMatches[j] || a[i] != b[j])
                {
                    continue;
                }
                aMatches[i] = true;
                bMatches[j] = true;
                matches++;
                break;
            }
        }

        if (matches == 0)
        {
            return 0;
        }

        var transpositions = 0;
        for (int i = 0, j = 0; i < a.Length; i++)
        {
            if (!aMatches[i])
            {
                continue;
            }
            while (!bMatches[j])
            {
                j++;
            }
            if (a[i] != b[j])
            {
                transpositions++;
            }
            j++;
        }

        var m = (double)matches;
        var jaro = (m / a.Length + m / b.Length + (m - transpositions / 2.0) / m) / 3.0;
        var prefix = 0;
        while (prefix < Math.Min(4, Math.Min(a.Length, b.Length)) && a[prefix] == b[prefix])
        {
            prefix++;
        }
        return jaro + prefix * 0.1 * (1 - jaro);
    }
}
