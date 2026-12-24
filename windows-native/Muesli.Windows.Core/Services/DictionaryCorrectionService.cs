using System.Text.RegularExpressions;

namespace Muesli.Windows.Services;

public static partial class DictionaryCorrectionService
{
    /// <summary>Loosest stored matching threshold the matcher will honour.</summary>
    public const double MinimumThreshold = 0.70;

    /// <summary>Strictest stored matching threshold the matcher will honour.</summary>
    public const double MaximumThreshold = 0.95;

    public static string Apply(string text, IEnumerable<DictionaryEntryRecord> entries) =>
        CustomWordMatcher.Apply(text ?? "", entries);

    public static Func<string, string> Prepare(IEnumerable<DictionaryEntryRecord> entries) => CustomWordMatcher.Prepare(entries);

    private static IReadOnlyList<string> TokenizePhrase(string phrase) =>
        WordToken().Matches(phrase.Trim()).Select(match => match.Value).ToList();

    internal static string PhraseKey(string phrase) => string.Join(" ", TokenizePhrase(phrase)).ToUpperInvariant();

    internal static bool CanRememberSelection(string text, int start, int length)
    {
        var matches = WordToken().Matches(text).Cast<Match>()
            .Where(match => match.Index >= start && match.Index + match.Length <= start + length).ToList();
        if (matches.Count is 0 or > 12 || matches[0].Index != start ||
            matches[^1].Index + matches[^1].Length != start + length) return false;
        // No discarded punctuation, and only the spacing the matcher itself accepts between words:
        // a phrase joined by a non-breaking space would be saved as a rule that never matches.
        for (var i = 1; i < matches.Count; i++)
            foreach (var character in text.AsSpan(matches[i - 1].Index + matches[i - 1].Length,
                         matches[i].Index - matches[i - 1].Index - matches[i - 1].Length))
                if (character != ' ') return false;
        return true;
    }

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

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{N}\p{M}]*(?:['\u2019-][\p{L}\p{N}][\p{L}\p{N}\p{M}]*)*", RegexOptions.CultureInvariant)]
    private static partial Regex WordToken();
}
