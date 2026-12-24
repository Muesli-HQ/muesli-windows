using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Muesli.Windows.Services;

public static partial class MeetingVocabularyMatcher
{
    private const string AsciiDelimiters = ".,!?;:\"'()[]{}";

    private sealed record Term(string Phrase, string Replacement, bool IsPreferred);

    private sealed record Candidate(
        int Start,
        int End,
        int Length,
        string Replacement,
        bool AlreadyPreferred,
        bool IsPreferredTerm);

    public static string ApplyToTranscript(string transcript, IEnumerable<DictionaryEntryRecord> dictionary)
    {
        var terms = Terms(dictionary);
        if (string.IsNullOrEmpty(transcript) || terms.Count == 0)
        {
            return transcript;
        }
        var output = new StringBuilder(transcript.Length);
        foreach (Match line in Line().Matches(transcript))
        {
            var prefix = SpeakerPrefix().Match(line.Value);
            output.Append(prefix.Value);
            output.Append(Correct(line.Value[prefix.Length..], terms));
        }
        return output.ToString();
    }

    public static string Correct(string text, IEnumerable<DictionaryEntryRecord> dictionary) => Correct(text, Terms(dictionary));

    private static List<Term> Terms(IEnumerable<DictionaryEntryRecord> dictionary) => dictionary
        .Where(entry => entry.IsEnabled && !entry.IsShortcut && !entry.TargetWord.Contains('\0'))
        .Select(entry => entry.AsPreferredSpelling())
        .SelectMany(preferred => preferred.Aliases
            .Prepend(preferred.Phrase)
            .Select((source, index) => new Term(source.Trim(), preferred.TargetWord, index == 0)))
        .Where(term => term.Phrase.Length > 0 && !term.Phrase.Any(character => character != ' ' && char.IsWhiteSpace(character)))
        .ToList();

    private static string Correct(string text, IReadOnlyList<Term> terms)
    {
        var candidates = Candidates(text, terms);
        if (candidates.Count == 0)
        {
            return text;
        }
        var occupied = new bool[text.Length];
        var accepted = new List<Candidate>();
        foreach (var candidate in candidates
                     .OrderByDescending(candidate => candidate.Length)
                     .ThenByDescending(candidate => candidate.AlreadyPreferred)
                     .ThenByDescending(candidate => candidate.IsPreferredTerm)
                     .ThenBy(candidate => candidate.Start))
        {
            var span = occupied.AsSpan(candidate.Start, candidate.End - candidate.Start);
            if (span.Contains(true))
            {
                continue;
            }
            span.Fill(true);
            accepted.Add(candidate);
        }

        var output = new StringBuilder(text.Length);
        var cursor = 0;
        foreach (var match in accepted.OrderBy(candidate => candidate.Start))
        {
            output.Append(text, cursor, match.Start - cursor).Append(match.Replacement);
            cursor = match.End;
        }
        return output.Append(text, cursor, text.Length - cursor).ToString();
    }

    private static List<Candidate> Candidates(string text, IReadOnlyList<Term> terms)
    {
        var candidates = new List<Candidate>();
        int[]? boundaries = null;
        bool[]? addresses = null;
        foreach (var term in terms)
        {
            for (var start = text.IndexOf(term.Phrase, StringComparison.OrdinalIgnoreCase);
                 start >= 0;
                 start = start + 1 < text.Length ? text.IndexOf(term.Phrase, start + 1, StringComparison.OrdinalIgnoreCase) : -1)
            {
                boundaries ??= [.. StringInfo.ParseCombiningCharacters(text), text.Length];
                addresses ??= Addresses(text);
                var end = start + term.Phrase.Length;
                if (Array.BinarySearch(boundaries, start) < 0 || Array.BinarySearch(boundaries, end) < 0)
                {
                    continue;
                }

                var ending = "";
                if (addresses.AsSpan(start, end - start).Contains(true))
                {
                    if (addresses.AsSpan(start, end - start).Contains(false) ||
                        start > 0 && addresses[start - 1] ||
                        end < text.Length && addresses[end])
                    {
                        continue;
                    }
                }
                else
                {
                    if (IsPossessive(text.AsSpan(end)) && HasWordBoundaryAfter(text, boundaries, end + 2))
                    {
                        ending = text.Substring(end, 2);
                    }
                    if (!HasBoundaries(text, boundaries, start, end, ending.Length > 0))
                    {
                        continue;
                    }
                }

                var alreadyPreferred = term.IsPreferred && IsAlreadyPresent(term.Replacement, text, start, end);
                var renderEnd = end + ending.Length;
                candidates.Add(new Candidate(
                    start,
                    renderEnd,
                    end - start,
                    alreadyPreferred ? text[start..renderEnd] : WithPossessive(term.Replacement, ending),
                    alreadyPreferred,
                    term.IsPreferred));
            }
        }
        return candidates;
    }

    private static bool[] Addresses(string text)
    {
        var addresses = new bool[text.Length];
        foreach (var pattern in new[] { Link(), Email() })
        {
            foreach (Match match in pattern.Matches(text))
            {
                var length = match.Value.TrimEnd('.', ',', '!', '?', ';', ':', ')', ']', '}', '"', '\'').Length;
                addresses.AsSpan(match.Index, length).Fill(true);
            }
        }
        return addresses;
    }

    private static bool IsPossessive(ReadOnlySpan<char> text) =>
        text.Length >= 2 && text[0] is '\'' or '\u2019' && text[1] is 's' or 'S';

    private static bool HasBoundaries(string text, int[] boundaries, int start, int end, bool possessive)
    {
        var first = ElementAt(text, boundaries, Array.BinarySearch(boundaries, start));
        if (!IsHan(first) && !HasWordBoundaryBefore(text, boundaries, start))
        {
            return false;
        }
        var last = ElementAt(text, boundaries, Array.BinarySearch(boundaries, end) - 1);
        return IsHan(last) || possessive || HasWordBoundaryAfter(text, boundaries, end);
    }

    private static bool HasWordBoundaryBefore(string text, int[] boundaries, int position)
    {
        for (var index = Array.BinarySearch(boundaries, position) - 1; index >= 0; index--)
        {
            if (EndsScan(ElementAt(text, boundaries, index), out var isBoundary)) return isBoundary;
        }
        return true;
    }

    private static bool HasWordBoundaryAfter(string text, int[] boundaries, int position)
    {
        var first = Array.BinarySearch(boundaries, position);
        if (first < 0) return false;
        for (var index = first; index < boundaries.Length - 1; index++)
        {
            if (EndsScan(ElementAt(text, boundaries, index), out var isBoundary)) return isBoundary;
        }
        return true;
    }

    private static bool EndsScan(string element, out bool isBoundary)
    {
        isBoundary = element == "," || string.IsNullOrWhiteSpace(element) || IsHan(element);
        return isBoundary || !IsDelimiter(element);
    }

    private static string ElementAt(string text, int[] boundaries, int index) => text[boundaries[index]..boundaries[index + 1]];

    private static bool IsHan(string element) => Rune.TryGetRuneAt(element, 0, out var rune) && rune.Value is
        (>= 0x3005 and <= 0x3007) or (>= 0x3021 and <= 0x3029) or (>= 0x3400 and <= 0x4DBF) or
        (>= 0x4E00 and <= 0x9FFF) or (>= 0xF900 and <= 0xFAFF) or (>= 0x20000 and <= 0x323AF);

    private static bool IsDelimiter(string element) => element.EnumerateRunes().All(rune => rune.IsAscii
        ? AsciiDelimiters.Contains((char)rune.Value)
        : Rune.GetUnicodeCategory(rune) is UnicodeCategory.OtherPunctuation or UnicodeCategory.OpenPunctuation
            or UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation);

    private static bool IsAlreadyPresent(string replacement, string text, int start, int end)
    {
        var matched = text.AsSpan(start, end - start);
        if (matched.SequenceEqual(replacement)) return true;
        var body = replacement.Trim();
        if (body.Length == replacement.Length || !matched.SequenceEqual(body)) return false;
        var leading = replacement.IndexOf(body, StringComparison.Ordinal);
        return text.AsSpan(0, start).EndsWith(replacement.AsSpan(0, leading)) &&
               text.AsSpan(end).StartsWith(replacement.AsSpan(leading + body.Length));
    }

    private static string WithPossessive(string replacement, string ending)
    {
        if (ending.Length == 0) return replacement;
        var insertion = replacement.Length;
        while (insertion > 0 && (char.IsWhiteSpace(replacement[insertion - 1]) || IsDelimiter(replacement[(insertion - 1)..insertion])))
        {
            insertion--;
        }
        return insertion == 0 || insertion >= 2 && IsPossessive(replacement.AsSpan(insertion - 2, 2))
            ? replacement
            : replacement.Insert(insertion, ending);
    }

    [GeneratedRegex(@"[^\r\n]*(?:\r\n|\n|\r|$)", RegexOptions.CultureInvariant)]
    private static partial Regex Line();

    [GeneratedRegex(@"^\[[0-9]{2}:[0-9]{2}:[0-9]{2}\] [^:\r\n]+: ", RegexOptions.CultureInvariant)]
    private static partial Regex SpeakerPrefix();

    [GeneratedRegex(@"(?:https?://|www\.)[^\s<>\u3001\u3002\u300A-\u3011\uFF01\uFF08\uFF09\uFF0C\uFF1A\uFF1B\uFF1F]+|(?<![\p{L}\p{N}@.-])(?:[\p{L}\p{N}](?:[\p{L}\p{N}-]*[\p{L}\p{N}])?\.)+(?:com|org|net|edu|gov|io|ai|app|dev|co|me|us|uk|ca|de|fr|in|eu|au|info|biz|tv|gg|so|xyz)(?![\p{L}\p{N}-])(?:[/:?#][^\s<>\u3001\u3002\u300A-\u3011\uFF01\uFF08\uFF09\uFF0C\uFF1A\uFF1B\uFF1F]*)?", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Link();

    [GeneratedRegex(@"(?:""(?:[^""\\]|\\.)*""|[\p{L}\p{M}\p{N}.!#$%&'*+/=?^_`{|}~-]+)@[\p{L}\p{M}\p{N}-]+(?:\.[\p{L}\p{M}\p{N}-]+)*", RegexOptions.CultureInvariant)]
    private static partial Regex Email();
}
