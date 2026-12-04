using System.Text.Json;
using System.Text.RegularExpressions;

namespace Muesli.Windows.Services.Chat;

/// <summary>
/// A passage an answer cites, saved with the answer. The excerpt is the app's own copy of the
/// source text; nothing here was written by the model.
/// </summary>
public sealed record MeetingChatCitation(
    string Key,
    string MeetingId,
    MeetingChatPassageKind Kind,
    int Index,
    string? Timestamp,
    string? Speaker,
    string Excerpt,
    string Revision);

public sealed record MeetingChatAnswer(string Status, string Markdown, IReadOnlyList<MeetingChatCitation> Citations)
{
    public const string Answered = "answered";
    public const string Conversation = "conversation";
    public const string InsufficientEvidence = "insufficient_evidence";
}

/// <summary>Why a reply was rejected. <see cref="Correction"/> is sent back to the model once.</summary>
public sealed class MeetingChatAnswerException(string code, string correction) : Exception(code)
{
    public string Code { get; } = code;
    public string Correction { get; } = correction;
}

/// <summary>
/// Checks a model reply before anything is shown or saved. A citation is accepted only when it names
/// a passage this request supplied, so the model cannot point the user at text it was never given.
/// This establishes where a claim is said to come from, not that the claim is true.
/// </summary>
public static partial class MeetingChatAnswerParser
{
    public const int MaxReplyLength = 64_000;
    public const int MaxExcerptLength = 600;

    /// <summary>For passages that all come from one meeting at one revision.</summary>
    public static MeetingChatAnswer Parse(
        string reply,
        IReadOnlyList<MeetingChatPassage> supplied,
        string revision,
        bool hasHistory) =>
        Parse(reply, supplied, _ => revision, hasHistory);

    /// <param name="revisionOf">The revision of a meeting, by id, as it was when its text was supplied.</param>
    public static MeetingChatAnswer Parse(
        string reply,
        IReadOnlyList<MeetingChatPassage> supplied,
        Func<string, string> revisionOf,
        bool hasHistory)
    {
        if (reply.Length > MaxReplyLength)
        {
            throw new MeetingChatAnswerException("oversized-response", "The reply was too long. Answer more briefly.");
        }

        var (status, markdown) = ReadEnvelope(reply);
        markdown = markdown.Trim();
        if (markdown.Length == 0)
        {
            throw new MeetingChatAnswerException("empty-response", "The \"markdown\" value was empty.");
        }

        var byKey = supplied.ToDictionary(passage => passage.Key, StringComparer.OrdinalIgnoreCase);
        var cited = new List<MeetingChatPassage>();
        // "[[S1, S2]]" is a common way to cite two sources at once; it is read as two markers.
        var normalized = Marker().Replace(markdown, match =>
        {
            var keys = match.Groups[1].Value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries);
            if (keys.Length == 0)
            {
                throw Unknown(match.Value);
            }

            var markers = new List<string>();
            foreach (var key in keys)
            {
                if (!byKey.TryGetValue(key, out var passage))
                {
                    throw Unknown(key);
                }

                if (!cited.Contains(passage))
                {
                    cited.Add(passage);
                }

                markers.Add($"[[{passage.Key}]]");
            }

            return string.Concat(markers);
        });

        // A reply that is not the JSON object but cites supplied passages is still a grounded
        // answer; a reply with no status and no citations is not one we can classify.
        status ??= cited.Count > 0
            ? MeetingChatAnswer.Answered
            : throw new MeetingChatAnswerException(
                "invalid-response", "The reply was not the JSON object with \"status\" and \"markdown\".");

        switch (status)
        {
            case MeetingChatAnswer.Answered when cited.Count == 0:
                throw new MeetingChatAnswerException(
                    "missing-citations",
                    "The status was \"answered\" but no claim carried a citation marker such as [[S1]]. " +
                    "Cite the sources, or use \"insufficient_evidence\" if they do not support an answer.");
            case MeetingChatAnswer.Conversation when !hasHistory:
                throw new MeetingChatAnswerException(
                    "missing-history",
                    "The status was \"conversation\" but there is no earlier conversation. " +
                    "Answer from the sources with citations, or use \"insufficient_evidence\".");
            case MeetingChatAnswer.Conversation when cited.Count > 0:
                // New cited facts make it an answer, whatever the model called it.
                status = MeetingChatAnswer.Answered;
                break;
            case MeetingChatAnswer.Answered or MeetingChatAnswer.Conversation or MeetingChatAnswer.InsufficientEvidence:
                break;
            default:
                throw new MeetingChatAnswerException(
                    "invalid-status",
                    "The \"status\" must be \"answered\", \"conversation\" or \"insufficient_evidence\".");
        }

        return new MeetingChatAnswer(
            status,
            normalized,
            cited.Select(passage => new MeetingChatCitation(
                passage.Key,
                passage.MeetingId,
                passage.Kind,
                passage.Index,
                passage.Timestamp,
                passage.Speaker,
                passage.Text.Length <= MaxExcerptLength ? passage.Text : passage.Text[..MaxExcerptLength] + "…",
                revisionOf(passage.MeetingId))).ToList());
    }

    private static MeetingChatAnswerException Unknown(string key) =>
        new("unknown-citation", $"The citation {key} does not match any id in QUOTED SOURCES.");

    private static (string? Status, string Markdown) ReadEnvelope(string reply)
    {
        var text = reply.Trim();
        var fence = Fence().Match(text);
        if (fence.Success)
        {
            text = fence.Groups[1].Value.Trim();
        }

        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            try
            {
                using var document = JsonDocument.Parse(text[start..(end + 1)]);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("markdown", out var markdown) && markdown.ValueKind == JsonValueKind.String)
                {
                    var status = root.TryGetProperty("status", out var value) && value.ValueKind == JsonValueKind.String
                        ? value.GetString()?.Trim().ToLowerInvariant()
                        : null;
                    return (status ?? "", markdown.GetString() ?? "");
                }
            }
            catch (JsonException)
            {
                // Not the envelope; the text is judged as a plain reply below.
            }
        }

        return (null, text);
    }

    [GeneratedRegex(@"\[\[([^\]]*)\]\]")]
    private static partial Regex Marker();

    [GeneratedRegex(@"^```(?:json)?\s*(.*?)\s*```$", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Fence();
}

/// <summary>Turns a saved answer into what the page draws and what Copy puts on the clipboard.</summary>
public static partial class MeetingChatAnswerFormatter
{
    public const string CitationScheme = "muesli-citation:";

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string SerializeCitations(IReadOnlyList<MeetingChatCitation> citations) =>
        citations.Count == 0 ? "" : JsonSerializer.Serialize(citations, Json);

    public static IReadOnlyList<MeetingChatCitation> DeserializeCitations(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<MeetingChatCitation>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// The answer's lines ready to draw. Each <c>[[S12]]</c> becomes a numbered link whose target
    /// is <c>muesli-citation:S12</c>, numbered in order of first use. Links, images and HTML the
    /// model wrote are removed, so the only links in an answer are citations the app checked.
    /// </summary>
    public static IReadOnlyList<MeetingNoteLine> ToLines(string markdown, IReadOnlyList<MeetingChatCitation> citations)
    {
        var numbers = Numbers(citations);
        var safe = HtmlTag().Replace(Image().Replace(markdown, ""), "");
        safe = Link().Replace(safe, "$1");
        safe = Marker().Replace(safe, match =>
            numbers.TryGetValue(match.Groups[1].Value, out var number)
                ? $" [{number}]({CitationScheme}{match.Groups[1].Value})"
                : "");
        return safe.Replace("\r\n", "\n").Split('\n')
            .Select(line => MeetingNotesRichText.ParseLine(line.TrimEnd()))
            .ToList();
    }

    /// <summary>The answer as plain Markdown with [1]-style references and a numbered source list.</summary>
    public static string ToPlainText(string markdown, IReadOnlyList<MeetingChatCitation> citations)
    {
        var numbers = Numbers(citations);
        var body = Marker().Replace(markdown, match =>
            numbers.TryGetValue(match.Groups[1].Value, out var number) ? $" [{number}]" : "").Trim();
        if (citations.Count == 0)
        {
            return body;
        }

        var sources = citations.Select((citation, index) =>
            $"[{index + 1}] {CitationLabel(citation)}: {citation.Excerpt.ReplaceLineEndings(" ")}");
        return $"{body}\n\nSources\n{string.Join('\n', sources)}";
    }

    /// <summary>"Transcript · 00:14:03 · Priya", "Your notes" or "Generated notes".</summary>
    public static string CitationLabel(MeetingChatCitation citation) => citation.Kind switch
    {
        MeetingChatPassageKind.Transcript => string.Join(
            " · ", new[] { "Transcript", citation.Timestamp, citation.Speaker }.Where(part => !string.IsNullOrWhiteSpace(part))),
        MeetingChatPassageKind.ManualNotes => "Your notes",
        _ => "Generated notes"
    };

    private static Dictionary<string, int> Numbers(IReadOnlyList<MeetingChatCitation> citations)
    {
        var numbers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var citation in citations)
        {
            numbers.TryAdd(citation.Key, numbers.Count + 1);
        }

        return numbers;
    }

    [GeneratedRegex(@"\s*\[\[([^\]]*)\]\]")]
    private static partial Regex Marker();

    [GeneratedRegex(@"!\[[^\]]*\]\([^)]*\)")]
    private static partial Regex Image();

    [GeneratedRegex(@"(?<!\[)\[([^\[\]]+)\]\([^)]*\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"</?[A-Za-z][^>]*>")]
    private static partial Regex HtmlTag();
}
