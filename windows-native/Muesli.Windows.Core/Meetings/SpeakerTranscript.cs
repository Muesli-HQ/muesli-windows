using System.Text;
using System.Text.RegularExpressions;

namespace Muesli.Windows.Services;

public sealed record SpeakerLine(string Prefix, string? Timestamp, string Label, string Suffix, string Body);

public static partial class SpeakerTranscript
{
    public const int MaxLabelLength = 60;
    private const int MaxLabelWords = 6;
    private const string LegacySystemAudioLabel = "System audio";

    private static readonly HashSet<string> UrlSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "http", "https", "ftp", "ftps", "mailto", "file", "tel", "data",
        "ssh", "git", "ws", "wss", "javascript", "urn", "about"
    };

    private static readonly HashSet<string> ProseHeadings = new(StringComparer.OrdinalIgnoreCase)
    {
        "note", "notes", "action", "actions", "action item", "action items",
        "summary", "decision", "decisions",
        "follow-up", "follow up", "followup", "follow-ups", "follow ups",
        "agenda", "question", "questions", "answer", "answers",
        "tl;dr", "tldr",
        "warning", "error", "info", "tip", "tips", "hint",
        "todo", "to-do", "to do",
        "status", "update", "updates", "context", "background", "overview",
        "topic", "topics", "subject", "title", "date", "time", "location",
        "link", "links", "url", "urls", "reference", "references", "source", "sources",
        "example", "examples", "result", "results", "outcome", "outcomes",
        "issue", "issues", "bug", "bugs", "fix", "risk", "risks", "blocker", "blockers",
        "next step", "next steps", "takeaway", "takeaways", "key takeaway", "key takeaways",
        "reminder", "important", "caution", "disclaimer", "quote",
        "step", "option", "reason", "goal", "goals", "objective", "milestone",
        "timeline", "budget", "schedule", "plan", "priority", "owner", "deadline",
        "feedback", "recap", "highlight", "highlights", "transcript", "meeting",
        "attendees", "participants",
        "product", "engineering", "design", "marketing", "sales", "finance",
        "legal", "operations", "support", "security", "infrastructure",
        "backend", "frontend", "mobile"
    };

    private static readonly HashSet<string> NameParticles = new(StringComparer.OrdinalIgnoreCase)
    {
        "de", "del", "della", "da", "di", "du", "dos", "das",
        "la", "le", "van", "von", "der", "den", "ter", "ten",
        "ben", "bin", "ibn", "al", "el", "of"
    };

    private static readonly HashSet<string> TrailingPeriodSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "jr", "sr", "phd", "md", "esq", "inc", "ltd"
    };

    public static SpeakerLine? ParseLine(string line, IReadOnlySet<string>? knownLabels = null)
    {
        if (string.IsNullOrEmpty(line)) return null;
        if (TimestampedLine().Match(line) is { Success: true } timed)
            return FromColon(line, timed.Groups[1].Value, timed.Groups[2].Value, timed.Groups[3], knownLabels, allowLowercase: true);
        if (BracketedLabel().Match(line) is { Success: true } bracketed)
        {
            var label = bracketed.Groups[1].Value.Trim();
            if (!IsKnown(label, knownLabels) && !IsBuiltInLabel(label)) return null;
            var suffix = line[(bracketed.Groups[1].Index + bracketed.Groups[1].Length)..];
            return new SpeakerLine("[", null, label, suffix, line[bracketed.Length..].Trim());
        }
        if (line[0] == '[' || char.IsWhiteSpace(line[0])) return null;
        return UntimedLabel().Match(line) is { Success: true } untimed
            ? FromColon(line, "", null, untimed.Groups[1], knownLabels, allowLowercase: false)
            : null;
    }

    public static IReadOnlyList<string> Labels(string transcript, IReadOnlySet<string>? knownLabels = null)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var labels = new List<string>();
        foreach (var line in TextLines.Split(transcript))
            if (ParseLine(line.Text, knownLabels) is { } parsed && seen.Add(parsed.Label)) labels.Add(parsed.Label);
        return labels;
    }

    public static string Relabel(string transcript, IReadOnlyDictionary<string, string> labels, IReadOnlySet<string>? knownLabels = null)
    {
        if (string.IsNullOrEmpty(transcript) || labels.Count == 0) return transcript;
        return RewriteLines(transcript, line =>
            ParseLine(line, knownLabels) is { } parsed
                && labels.TryGetValue(parsed.Label, out var replacement)
                && !string.IsNullOrWhiteSpace(replacement)
                ? parsed.Prefix + replacement + parsed.Suffix
                : line);
    }

    internal static string RewriteLines(string text, Func<string, string> rewrite)
    {
        var output = new StringBuilder(text.Length);
        foreach (var line in TextLines.Split(text)) output.Append(rewrite(line.Text)).Append(line.Break);
        return output.ToString();
    }

    public static bool IsBuiltInLabel(string label)
    {
        var trimmed = label.Trim();
        return trimmed.Equals("You", StringComparison.OrdinalIgnoreCase) || IsGenericLabel(trimmed) && trimmed.Length > 0;
    }

    public static bool IsGenericLabel(string label)
    {
        var trimmed = label.Trim();
        return trimmed.Length == 0
            || NumberedSpeaker().IsMatch(trimmed)
            || trimmed.Equals("Others", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Multiple speakers", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Unknown speaker", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals(LegacySystemAudioLabel, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsNumberedLabel(string label) => NumberedSpeaker().IsMatch(label.Trim()) && char.IsDigit(label.Trim()[^1]);

    public static string CleanLabel(string raw) =>
        string.Join(' ', raw.Replace(":", "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static string? LabelError(string raw, string? currentLabel = null)
    {
        var label = CleanLabel(raw);
        if (label.Length == 0) return "Speaker name cannot be empty.";
        if (label.Length > MaxLabelLength) return $"Speaker name must be {MaxLabelLength} characters or fewer.";
        if (label[0] == '[') return "Speaker name cannot start with '['.";
        if (raw.Contains("://", StringComparison.Ordinal) || raw.Contains("www.", StringComparison.OrdinalIgnoreCase))
            return "Speaker name cannot contain a URL.";
        if (label.Equals("You", StringComparison.OrdinalIgnoreCase)
            && currentLabel?.Trim().Equals("You", StringComparison.OrdinalIgnoreCase) != true)
            return "\"You\" is reserved for your own microphone audio.";
        if (!IsBuiltInLabel(label) && (UrlSchemes.Contains(label) || ProseHeadings.Contains(label)))
            return "Speaker name cannot be a reserved heading or URL label.";
        return IsLikelyLabel(label, allowLowercase: true)
            ? null
            : "Speaker name must be at least 2 characters and use standard name characters.";
    }

    public static bool IsLikelyLabel(string candidate, bool allowLowercase)
    {
        var label = candidate.Trim();
        if (label.Length is < 2 or > MaxLabelLength) return false;
        if (label.AsSpan().IndexOfAny('\r', '\n', '\t') >= 0) return false;
        if (IsBuiltInLabel(label)) return true;
        if (!label.Any(char.IsLetter) || !HasNameCharacters(label)) return false;

        var words = label.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is 0 or > MaxLabelWords) return false;
        if (ProseHeadings.Contains(string.Join(' ', words)) || UrlSchemes.Contains(words[^1])) return false;
        for (var index = 0; index < words.Length; index++)
            if (words[index].Contains('.') && !IsAbbreviation(words[index].Trim('(', ')'), index == words.Length - 1)) return false;
        return allowLowercase || HasNameCasing(words);
    }

    private static SpeakerLine? FromColon(
        string line, string prefix, string? timestamp, Group labelGroup, IReadOnlySet<string>? knownLabels, bool allowLowercase)
    {
        var label = labelGroup.Value.Trim();
        if (label.Length == 0) return null;
        var afterColon = labelGroup.Index + labelGroup.Length + 1;
        if (afterColon < line.Length && !char.IsWhiteSpace(line[afterColon]) && !IsBuiltInLabel(label)) return null;
        if (!IsKnown(label, knownLabels) && !IsLikelyLabel(label, allowLowercase)) return null;
        return new SpeakerLine(prefix, timestamp, label, line[(afterColon - 1)..], line[afterColon..].Trim());
    }

    private static bool IsKnown(string label, IReadOnlySet<string>? knownLabels) => knownLabels?.Contains(label) == true;

    private static bool HasNameCharacters(string label)
    {
        var last = label[^1];
        if (!char.IsLetterOrDigit(label[0]) && label[0] != '#') return false;
        if (!char.IsLetterOrDigit(last) && last is not (')' or '.')) return false;
        var open = false;
        var closed = false;
        for (var index = 0; index < label.Length; index++)
        {
            var character = label[index];
            var previous = index > 0 ? label[index - 1] : '\0';
            var next = index + 1 < label.Length ? label[index + 1] : '\0';
            if (char.IsLetterOrDigit(character) || character == ' ') continue;
            switch (character)
            {
                case '(':
                    if (open || closed || next == ')') return false;
                    open = true;
                    break;
                case ')':
                    if (!open) return false;
                    open = false;
                    closed = true;
                    break;
                case '-' or '–':
                    if (previous is '-' or '–') return false;
                    break;
                case '\'' or '’' or '&':
                    break;
                case '#':
                    if (!char.IsLetterOrDigit(next)) return false;
                    break;
                case '.':
                    if (!char.IsLetter(previous)) return false;
                    break;
                default:
                    return false;
            }
        }
        return !open;
    }

    private static bool IsAbbreviation(string word, bool isLastWord)
    {
        var parts = word.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !parts.All(part => part.All(char.IsLetter) && char.IsUpper(part[0]))) return false;
        if (parts.Length > 1) return parts.All(part => part.Length <= 3);
        return isLastWord && word.EndsWith('.')
            ? parts[0].Length == 1 || TrailingPeriodSuffixes.Contains(parts[0])
            : parts[0].Length <= 4;
    }

    private static bool HasNameCasing(string[] words)
    {
        for (var index = 0; index < words.Length; index++)
        {
            var word = words[index].Trim('(', ')');
            if (word.Length == 0) return false;
            if (index > 0 && word is "&" or "-" or "–") continue;
            var first = word[0] == '#' && word.Length > 1 ? word[1] : word[0];
            if (char.IsDigit(first)) continue;
            if (!char.IsLetter(first)) return false;
            if (char.IsLower(first) && !(index > 0 && NameParticles.Contains(word))) return false;
        }
        return true;
    }

    [GeneratedRegex(@"^(\[([0-9]{1,2}[:.][0-9]{2}(?:[:.][0-9]{2})?)\]\s+)([^:\r\n]+):")]
    private static partial Regex TimestampedLine();

    [GeneratedRegex(@"^\[([^\]\r\n:]{1,60})\]:?(?=\s|$)")]
    private static partial Regex BracketedLabel();

    [GeneratedRegex(@"^([^:\r\n]+):")]
    private static partial Regex UntimedLabel();

    [GeneratedRegex(@"^(?:speaker\s+\d+|local\s+speaker(?:\s+\d+)?|speaker_\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NumberedSpeaker();
}

public readonly record struct TextLine(int Start, string Text, string Break)
{
    public int End => Start + Text.Length;
}

public static class TextLines
{
    public static IEnumerable<TextLine> Split(string text)
    {
        var start = 0;
        while (true)
        {
            var end = text.IndexOfAny(['\r', '\n'], start);
            if (end < 0)
            {
                yield return new TextLine(start, text[start..], "");
                yield break;
            }
            var length = text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n' ? 2 : 1;
            yield return new TextLine(start, text[start..end], text.Substring(end, length));
            start = end + length;
        }
    }

    public static string Merge(string source, string edited)
    {
        var lines = Split(source).Select(line => line.Text).ToList();
        return Merge(source, lines, Split(edited).Select(line => line.Text).ToList());
    }

    public static string Merge(string source, IReadOnlyList<string> shown, IReadOnlyList<string> edited)
    {
        if (edited.SequenceEqual(shown)) return source;
        var lines = Split(source).ToList();
        var lineBreak = lines[0].Break.Length > 0 ? lines[0].Break : "\n";
        if (lines.Count != shown.Count) return string.Join(lineBreak, edited);
        var shorter = Math.Min(shown.Count, edited.Count);
        var head = 0;
        while (head < shorter && shown[head] == edited[head]) head++;
        var tail = 0;
        while (tail < shorter - head && shown[^(tail + 1)] == edited[^(tail + 1)]) tail++;
        var moved = Enumerable.Range(head, shown.Count - head - tail)
            .ToLookup(index => shown[index], index => lines[index].Text, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => new Queue<string>(group), StringComparer.Ordinal);
        return string.Join(lineBreak, edited.Select((line, index) =>
            index < head ? lines[index].Text
            : index >= edited.Count - tail ? lines[^(edited.Count - index)].Text
            : moved.TryGetValue(line, out var originals) && originals.Count > 0 ? originals.Dequeue()
            : line));
    }
}
