using System.Text.RegularExpressions;

namespace Muesli.Windows.Services;

public sealed partial class BufferedAppendOnlyText(Func<string, bool, string> prepare)
{
    private const int AnchorWords = 3;
    private const int RevisableWords = 2;
    private const string SentenceEnds = ".!?";

    private readonly record struct Span(string Text, int Start, int End);

    private string _consumed = "";
    private string _emitted = "";

    public string Advance(string committedText) =>
        Append(TranscriptionEngineArtifactsFilter.ApplyToCommittedText(committedText)) ?? _emitted;

    public string? Finish(string transcript) => Append(TranscriptionEngineArtifactsFilter.Apply(transcript));

    private string? Append(string text)
    {
        if (AddedText(text) is not { } added) return null;
        if (added.Length == 0) return _emitted;
        _consumed = text;
        var body = added.Trim();
        var prepared = body.Length == 0 ? "" : prepare(body, StartsSentence).Trim();
        if (prepared.Length == 0) return _emitted;
        var needsSpace = char.IsWhiteSpace(added[0]) && _emitted.Length > 0 && !char.IsWhiteSpace(_emitted[^1]);
        return _emitted += needsSpace ? " " + prepared : prepared;
    }

    private bool StartsSentence => _emitted.TrimEnd() is var before && (before.Length == 0 || SentenceEnds.Contains(before[^1]));

    private string? AddedText(string text)
    {
        if (text.Length == 0 || _consumed.Length == 0) return text;
        if (text.StartsWith(_consumed, StringComparison.Ordinal)) return text[_consumed.Length..];
        var consumedWords = Spans(Words(), _consumed);
        var words = Spans(Words(), text);
        if ((SharedStart(consumedWords, words) ?? Anchored(consumedWords, words)) is { } wordCount)
            return After(text, words, wordCount, consumedWords[^1].End);
        var consumedLetters = Spans(Letters(), _consumed);
        var letters = Spans(Letters(), text);
        return SharedStart(consumedLetters, letters) is { } letterCount
            ? After(text, letters, letterCount, consumedLetters[^1].End)
            : null;
    }

    private static int? SharedStart(List<Span> consumed, List<Span> spans) =>
        consumed.Count > 0 && spans.Count >= consumed.Count && consumed.Zip(spans).All(pair => pair.First.Text == pair.Second.Text)
            ? consumed.Count
            : null;

    private static int? Anchored(List<Span> consumed, List<Span> spans)
    {
        var length = Math.Min(AnchorWords, consumed.Count);
        if (length == 0) return null;
        var anchor = consumed.TakeLast(length).Select(span => span.Text).ToList();
        for (var start = Math.Max(0, consumed.Count - RevisableWords - length); start + length <= spans.Count; start++)
            if (spans.Skip(start).Take(length).Select(span => span.Text).SequenceEqual(anchor)) return start + length;
        return null;
    }

    private string After(string text, List<Span> spans, int count, int consumedEnd)
    {
        var endedWithoutPunctuation = string.IsNullOrWhiteSpace(_consumed[consumedEnd..]);
        var matchedEnd = spans[count - 1].End;
        if (count == spans.Count) return endedWithoutPunctuation ? text[matchedEnd..].Trim() : "";
        var next = spans[count].Start;
        var gap = text[matchedEnd..next];
        if (endedWithoutPunctuation && !string.IsNullOrWhiteSpace(gap)) return text[matchedEnd..];
        return gap.Any(char.IsWhiteSpace) ? " " + text[next..] : text[next..];
    }

    private static List<Span> Spans(Regex pattern, string text) =>
        [.. pattern.Matches(text).Select(match => new Span(match.Value.ToLowerInvariant(), match.Index, match.Index + match.Length))];

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}]+")]
    private static partial Regex Words();

    [GeneratedRegex(@"[\p{L}\p{N}]")]
    private static partial Regex Letters();
}
