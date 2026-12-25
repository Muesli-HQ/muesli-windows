using System.Globalization;
using System.Text;

namespace Muesli.Windows.Services.Persistence;

public readonly record struct TextHighlight(int Start, int Length);

public sealed record SearchExcerpt(string Text, IReadOnlyList<TextHighlight> Highlights)
{
    public static SearchExcerpt Empty { get; } = new("", []);

    public string FirstMatch => Highlights.Count == 0 ? "" : Text.Substring(Highlights[0].Start, Highlights[0].Length);
}

public sealed class LibrarySearchText
{
    private const int MaximumCharacters = 1_024;
    private const string Ellipsis = "…";
    private const char FirstAccentedLetter = '\u00C0';
    private const char EndOfAccentedLetters = '\u2E80';

    private static readonly char[] BaseLetters = new char[EndOfAccentedLetters];

    private readonly string _phrase;
    private readonly string[] _terms;

    private LibrarySearchText(string text, string[] terms, bool anywhere)
    {
        Text = text;
        _phrase = Fold(text);
        _terms = terms;
        IsAnywhere = anywhere;
    }

    public string Text { get; }

    public IReadOnlyList<string> Terms => _terms;

    public bool IsAnywhere { get; }

    public static LibrarySearchText? Parse(string? text)
    {
        var words = (text ?? "").Replace("\0", "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var joined = string.Join(' ', words);
        if (joined.Length > MaximumCharacters) return null;
        var terms = words.Where(word => word.Any(char.IsLetterOrDigit)).Select(word => Fold(TrimPunctuation(word))).ToArray();
        return terms.Length == 0 ? null : new LibrarySearchText(joined, terms, joined.Any(IsWrittenWithoutSpaces));
    }

    public LibrarySearchText MatchingAnywhere() => new(Text, _terms, anywhere: true);

    public bool Matches(IReadOnlyList<string> fields)
    {
        var folded = fields.Select(Fold).ToList();
        return Enumerable.Range(0, _terms.Length)
            .All(term => folded.Any(value => FindTerm(value, term, 0).Length > 0));
    }

    public bool ContainsPhrase(string value) => FindPhrase(Fold(value), 0).Length > 0;

    public int BestField(IReadOnlyList<string> fields)
    {
        var best = -1;
        var bestScore = 0;
        for (var index = 0; index < fields.Count; index++)
        {
            var folded = Fold(fields[index]);
            var score = FindPhrase(folded, 0).Length > 0
                ? _terms.Length + 1
                : Enumerable.Range(0, _terms.Length).Count(term => FindTerm(folded, term, 0).Length > 0);
            if (score > bestScore) (best, bestScore) = (index, score);
        }

        return best;
    }

    public SearchExcerpt Excerpt(string value, int length)
    {
        var folded = Fold(value);
        var first = FindPhrase(folded, 0);
        for (var index = 0; index < _terms.Length && first.Length == 0; index++) first = FindTerm(folded, index, 0);

        var start = first.Length == 0 ? 0 : WindowStart(value, first, length);
        var end = Math.Min(value.Length, start + length);
        if (end < value.Length) end = WordEnd(value, start, end);
        var text = (start > 0 ? Ellipsis : "") + Collapse(value.AsSpan(start, end - start)) + (end < value.Length ? Ellipsis : "");
        return new SearchExcerpt(text, Highlights(text));
    }

    public IReadOnlyList<TextHighlight> Highlights(string value)
    {
        var folded = Fold(value);
        var found = Every(from => FindPhrase(folded, from)).ToList();
        if (found.Count == 0)
        {
            found = Enumerable.Range(0, _terms.Length)
                .SelectMany(term => Every(from => FindTerm(folded, term, from)))
                .OrderBy(hit => hit.Start).ThenByDescending(hit => hit.Length)
                .ToList();
        }

        var merged = new List<TextHighlight>();
        foreach (var hit in found)
        {
            if (merged.Count == 0 || hit.Start >= merged[^1].Start + merged[^1].Length) merged.Add(hit);
        }

        return merged;
    }

    private static IEnumerable<TextHighlight> Every(Func<int, TextHighlight> find)
    {
        for (var hit = find(0); hit.Length > 0; hit = find(hit.Start + hit.Length)) yield return hit;
    }

    private TextHighlight FindTerm(string folded, int term, int from) =>
        Locate(folded, _terms[term], from, wholeWord: term < _terms.Length - 1);

    private TextHighlight FindPhrase(string folded, int from) => Locate(folded, _phrase, from, wholeWord: false);

    private TextHighlight Locate(string folded, string wanted, int from, bool wholeWord)
    {
        while (from < folded.Length)
        {
            var index = folded.IndexOf(wanted, from, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return default;
            if (IsAnywhere || (StartsWord(folded, index) && (!wholeWord || EndsWord(folded, index + wanted.Length))))
            {
                return new TextHighlight(index, wanted.Length);
            }

            from = index + 1;
        }

        return default;
    }

    private static bool StartsWord(string value, int index) =>
        index == 0 || !char.IsLetterOrDigit(value[index - 1]) || !char.IsLetterOrDigit(value[index]);

    private static bool EndsWord(string value, int index) =>
        index >= value.Length || !char.IsLetterOrDigit(value[index]) || !char.IsLetterOrDigit(value[index - 1]);

    private static int WindowStart(string value, TextHighlight match, int length)
    {
        var lead = Math.Max(0, (length - match.Length) / 3);
        var start = Math.Max(0, Math.Min(match.Start - lead, value.Length - length));
        if (start == 0) return 0;
        var space = value.IndexOfAny([' ', '\n', '\t'], start, match.Start - start);
        if (space >= 0) return space + 1;
        return char.IsLowSurrogate(value[start]) ? start + 1 : start;
    }

    private static int WordEnd(string value, int start, int end)
    {
        var space = value.LastIndexOfAny([' ', '\n', '\t'], end - 1, end - start);
        if (space > start + (end - start) / 2) return space;
        return char.IsHighSurrogate(value[end - 1]) ? end - 1 : end;
    }

    private static string Collapse(ReadOnlySpan<char> value)
    {
        var builder = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace) builder.Append(' ');
            pendingSpace = false;
            builder.Append(character);
        }

        return builder.ToString();
    }

    private static string TrimPunctuation(string word)
    {
        var start = 0;
        var end = word.Length;
        while (start < end && char.IsPunctuation(word[start])) start++;
        while (end > start && char.IsPunctuation(word[end - 1])) end--;
        return word[start..end];
    }

    internal static string Fold(string value) =>
        Ascii.IsValid(value)
            ? value
            : string.Create(value.Length, value, static (folded, source) =>
            {
                for (var index = 0; index < source.Length; index++) folded[index] = Fold(source[index]);
            });

    private static char Fold(char character)
    {
        if (character is < FirstAccentedLetter or >= EndOfAccentedLetters) return character;
        if (BaseLetters[character] is var known and not '\0') return known;
        return BaseLetters[character] = BaseLetter(character);
    }

    private static char BaseLetter(char character)
    {
        if (character is '\u2018' or '\u2019') return '\'';
        if (character is '\u201C' or '\u201D') return '"';
        var decomposed = character.ToString().Normalize(NormalizationForm.FormD);
        return decomposed.Length > 1 && CharUnicodeInfo.GetUnicodeCategory(decomposed[1]) == UnicodeCategory.NonSpacingMark
            ? decomposed[0]
            : character;
    }

    private static bool IsWrittenWithoutSpaces(char character) => character is
        (>= '\u0E00' and <= '\u0EFF') or
        (>= '\u1000' and <= '\u109F') or
        (>= '\u1780' and <= '\u17FF') or
        (>= '\u3040' and <= '\u30FF') or
        (>= '\u3400' and <= '\u4DBF') or
        (>= '\u4E00' and <= '\u9FFF') or
        (>= '\uF900' and <= '\uFAFF') or
        (>= '\uD840' and <= '\uD87F');
}
