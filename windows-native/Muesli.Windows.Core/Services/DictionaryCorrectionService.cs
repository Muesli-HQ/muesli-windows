using System.Text.RegularExpressions;

namespace Muesli.Windows.Services;

public static partial class DictionaryCorrectionService
{
    public const double DefaultThreshold = 0.90;

    /// <summary>Loosest stored matching threshold the matcher will honour.</summary>
    public const double MinimumThreshold = 0.85;

    /// <summary>Strictest stored matching threshold the matcher will honour.</summary>
    public const double MaximumThreshold = 0.98;

    /// <summary>
    /// Applies vocabulary only. Meetings, imports and suggestions all come through here, so a voice
    /// shortcut can never expand in them; dictation uses <see cref="ApplyForDictation"/>.
    /// </summary>
    public static string Apply(string text, IEnumerable<DictionaryEntryRecord> entries) =>
        string.Concat(Run(text, entries, includeShortcuts: false).Select(segment => segment.Text));

    /// <summary>
    /// Applies shortcuts and vocabulary in one pass over what was said, so no output is ever matched
    /// again. Inserted shortcut text comes back as its own literal segments: the caller must keep
    /// their spacing, line breaks and casing.
    /// </summary>
    public static IReadOnlyList<DictionaryTextSegment> ApplyForDictation(string text, IEnumerable<DictionaryEntryRecord> entries) =>
        Run(text, entries, includeShortcuts: true);

    private static IReadOnlyList<DictionaryTextSegment> Run(
        string text, IEnumerable<DictionaryEntryRecord> source, bool includeShortcuts)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [new DictionaryTextSegment(text, false)];
        }

        var entries = source.Where(entry => entry.IsEnabled).ToList();
        var vocabulary = entries.Where(entry => entry.Kind == DictionaryEntryKind.Vocabulary).ToList();

        // An entry with no replacement ("Recognize as spoken") is a vocabulary word: near misses are
        // written as the phrase itself, as macOS seeds muesli -> muesli. Only when the matcher's
        // words spell the whole phrase: C++ tokenizes to "C" and would turn every "C" into C++.
        // Aliases match exactly. Among phrases of the same length an exact match beats a near miss.
        var candidates = vocabulary
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Phrase))
            .Where(entry => DictionaryEntryRules.IsCorrection(entry) || IsWholeWords(entry.Phrase.Trim()))
            .Select(entry => new Candidate(
                TokenizePhrase(entry.Phrase), null, DictionaryEntryRules.Target(entry), ClampThreshold(entry.MatchingThreshold)))
            .Concat(vocabulary.SelectMany(entry => entry.Aliases
                .Select(alias => (Alias: alias, Exact: ExactPhrase.Create(alias)))
                .Where(item => item.Exact is not null)
                .Select(item => new Candidate(TokenizePhrase(item.Alias), item.Exact, DictionaryEntryRules.Target(entry), 1))))
            .Where(candidate => candidate.PhraseTokens.Count > 0 && candidate.Replacement.Length > 0)
            .GroupBy(candidate => candidate.PhraseTokens.Count)
            .OrderByDescending(group => group.Key)
            .Select(group => group.OrderByDescending(candidate => candidate.PhraseTokens.Sum(token => token.Length)).ToList())
            .ToList();

        // Trigger phrases are listed before aliases, so they win if two shortcuts claim one phrase.
        var shortcuts = includeShortcuts ? entries.Where(entry => entry.Kind == DictionaryEntryKind.Shortcut).ToList() : [];
        var triggers = new List<Trigger>();
        foreach (var (phrase, replacement) in shortcuts.Select(entry => (entry.Phrase, entry.Replacement))
                     .Concat(shortcuts.SelectMany(entry => entry.Aliases.Select(alias => (alias, entry.Replacement)))))
            if (ExactPhrase.Create(phrase) is { } exact) triggers.Add(new Trigger(exact, replacement));

        var matches = WordToken().Matches(text);
        if (matches.Count == 0 || (candidates.Count == 0 && triggers.Count == 0))
        {
            return [new DictionaryTextSegment(text, false)];
        }

        // Shortcuts are located before any vocabulary is applied: a near miss that begins a word
        // earlier must not swallow the first word of a trigger that was said exactly.
        var expansions = FindShortcuts(text, matches, triggers);
        var segments = new List<DictionaryTextSegment>();
        var output = new System.Text.StringBuilder(text.Length + 16);
        var tokenIndex = 0;
        var sourceOffset = 0;
        while (tokenIndex < matches.Count)
        {
            if (FindVocabulary(text, matches, tokenIndex, sourceOffset, candidates, expansions) is { } word)
            {
                output.Append(text, sourceOffset, word.Start - sourceOffset);
                output.Append(PreserveSimpleCasing(word.Replacement, matches[tokenIndex].Value));
                sourceOffset = word.End;
            }
            else if (expansions.Find(item => item.Token == tokenIndex) is { } expansion)
            {
                output.Append(text, sourceOffset, expansion.Start - sourceOffset);
                // An empty expansion removes the spoken phrase; the text around it stays one run.
                if (expansion.Replacement.Length > 0)
                {
                    Flush();
                    segments.Add(new DictionaryTextSegment(expansion.Replacement, true));
                }
                sourceOffset = expansion.End;
            }
            else
            {
                tokenIndex++;
                continue;
            }

            while (tokenIndex < matches.Count && matches[tokenIndex].Index < sourceOffset) tokenIndex++;
        }

        output.Append(text, sourceOffset, text.Length - sourceOffset);
        Flush();
        return segments;

        void Flush()
        {
            if (output.Length > 0) segments.Add(new DictionaryTextSegment(output.ToString(), false));
            output.Clear();
        }
    }

    /// <summary>Every trigger that was said, left to right, taking the longest where several begin together.</summary>
    private static List<TextSpan> FindShortcuts(string text, MatchCollection matches, List<Trigger> triggers)
    {
        var found = new List<TextSpan>();
        if (triggers.Count == 0) return found;
        var offset = 0;
        for (var token = 0; token < matches.Count; token++)
        {
            if (matches[token].Index < offset) continue;
            TextSpan? best = null;
            foreach (var trigger in triggers)
            {
                var start = matches[token].Index - trigger.Phrase.FirstWordOffset;
                if (start >= offset && trigger.Phrase.TryMatch(text, start, out var end) &&
                    (best is null || end - start > best.Length))
                    best = new TextSpan(token, start, end, trigger.Replacement);
            }

            if (best is null) continue;
            found.Add(best);
            offset = best.End;
        }

        return found;
    }

    private static TextSpan? FindVocabulary(string text, MatchCollection matches, int token, int sourceOffset,
        List<List<Candidate>> groups, List<TextSpan> expansions)
    {
        foreach (var group in groups)
        {
            for (var pass = 0; pass < 2; pass++)
            {
                var exact = pass == 0;
                foreach (var candidate in group)
                {
                    int start, end;
                    if (candidate.Alias is { } alias)
                    {
                        start = matches[token].Index - alias.FirstWordOffset;
                        if (!exact || start < sourceOffset || !alias.TryMatch(text, start, out end)) continue;
                    }
                    else
                    {
                        var count = candidate.PhraseTokens.Count;
                        if (token + count > matches.Count ||
                            !OnlySeparatorsBetween(text, matches, token, count) ||
                            !MatchesCandidate(matches, token, candidate, exact)) continue;
                        start = matches[token].Index;
                        end = matches[token + count - 1].Index + matches[token + count - 1].Length;
                    }

                    var word = new TextSpan(token, start, end, candidate.Replacement);
                    // A shortcut gives way only to a longer phrase that was itself said exactly
                    // ("my signature dish" against "my signature").
                    if (expansions.All(item => item.Start >= word.End || item.End <= word.Start ||
                                               (exact && item.Start >= word.Start && item.End <= word.End && item.Length < word.Length)))
                        return word;
                }
            }
        }

        return null;
    }

    private static bool MatchesCandidate(MatchCollection matches, int start, Candidate candidate, bool exact)
    {
        for (var offset = 0; offset < candidate.PhraseTokens.Count; offset++)
        {
            var actual = matches[start + offset].Value;
            var expected = candidate.PhraseTokens[offset];
            if (actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (exact) return false;
            var conservativeThreshold = ConservativeThreshold(expected, candidate.Threshold);
            if (conservativeThreshold >= 1 ||
                Math.Abs(actual.Length - expected.Length) > 1 ||
                JaroWinkler(actual, expected) < conservativeThreshold)
            {
                return false;
            }
        }

        return true;
    }

    private static bool OnlySeparatorsBetween(string text, MatchCollection matches, int start, int count)
    {
        for (var offset = 0; offset < count - 1; offset++)
        {
            var left = matches[start + offset];
            var right = matches[start + offset + 1];
            var separator = text.AsSpan(left.Index + left.Length, right.Index - left.Index - left.Length);
            foreach (var character in separator)
            {
                if (character is not (' ' or '\t' or '\r' or '\n' or '-' or '\'' or '\u2019'))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static IReadOnlyList<string> TokenizePhrase(string phrase) =>
        WordToken().Matches(phrase.Trim()).Select(match => match.Value).ToList();

    // Use the matcher's own tokenization for conflict detection, including legacy entries whose
    // punctuation/spacing is ignored by the matcher. Case-only replacement differences still matter.
    internal static string PhraseKey(string phrase) => string.Join(" ", TokenizePhrase(phrase)).ToUpperInvariant();

    private static bool IsWholeWords(string phrase) => CanRememberSelection(phrase, 0, phrase.Length);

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
                if (character is not (' ' or '\t' or '\r' or '\n')) return false;
        return true;
    }

    private static double ConservativeThreshold(string expected, double configured)
    {
        var length = expected.Length;
        if (length <= 3)
        {
            return 1;
        }

        return Math.Max(configured, length switch
        {
            4 => 0.94,
            <= 6 => 0.91,
            _ => 0.88
        });
    }

    private static double ClampThreshold(double threshold)
    {
        if (double.IsNaN(threshold) || threshold <= 0)
        {
            return DefaultThreshold;
        }

        return Math.Clamp(threshold, MinimumThreshold, MaximumThreshold);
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

    private static string PreserveSimpleCasing(string replacement, string source)
    {
        if (source.Length == 0 || replacement.Length == 0)
        {
            return replacement;
        }

        // A replacement that carries its own capitals (iPhone, GitHub, McKinsey) is written exactly
        // as the user typed it. Only an all-lower-case replacement follows the source's leading
        // capital, so "there -> their" still yields "Their" at the start of a sentence.
        if (replacement.Any(char.IsUpper))
        {
            return replacement;
        }

        return char.IsUpper(source[0])
            ? char.ToUpperInvariant(replacement[0]) + replacement[1..]
            : replacement;
    }

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{N}\p{M}]*(?:['\u2019-][\p{L}\p{N}][\p{L}\p{N}\p{M}]*)*", RegexOptions.CultureInvariant)]
    private static partial Regex WordToken();

    internal static Match FirstWord(string phrase) => WordToken().Match(phrase);

    /// <param name="Alias">Set for an alias, which matches as this exact phrase and never by likeness.</param>
    private sealed record Candidate(IReadOnlyList<string> PhraseTokens, ExactPhrase? Alias, string Replacement, double Threshold);

    private sealed record Trigger(ExactPhrase Phrase, string Replacement);

    private sealed record TextSpan(int Token, int Start, int End, string Replacement)
    {
        public int Length => End - Start;
    }
}

/// <summary>A run of dictation output. Literal runs are inserted shortcut text and must not be reformatted.</summary>
public readonly record struct DictionaryTextSegment(string Text, bool IsLiteral);
