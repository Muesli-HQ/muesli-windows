using System.Text.RegularExpressions;

namespace Muesli.Windows.Services;

public sealed partial record TranscriptChatMessage(string Text, string? Speaker, string? Timestamp)
{
    public string? SourceSpeaker { get; init; }
    public bool IsYou => string.Equals(SourceSpeaker ?? Speaker, "You", StringComparison.OrdinalIgnoreCase);

    public static TranscriptChatMessage[] Parse(string transcript, IReadOnlyDictionary<string, string> aliases)
    {
        var known = SpeakerAliasService.KnownLabels(aliases);
        return TextLines.Split(transcript).Where(line => line.Text.Trim().Length > 0).Select(line =>
        {
            if (SpeakerTranscript.ParseLine(line.Text.Trim(), known) is { } spoken)
            {
                var name = aliases.TryGetValue(spoken.Label, out var alias) && !string.IsNullOrWhiteSpace(alias) ? alias : spoken.Label;
                return new TranscriptChatMessage(spoken.Body.Length > 0 ? spoken.Body : spoken.Label + spoken.Suffix, name, spoken.Timestamp) { SourceSpeaker = spoken.Label };
            }
            var untitled = LeadingTimestamp().Match(line.Text.Trim());
            return new TranscriptChatMessage(
                line.Text.Trim()[untitled.Length..], null, untitled.Success ? untitled.Groups[1].Value : null);
        }).ToArray();
    }

    [GeneratedRegex(@"^\[([0-9]{1,2}:[0-9]{2}(?::[0-9]{2})?)\]\s+")]
    private static partial Regex LeadingTimestamp();

    public static TranscriptChatMessage[] Parse(string transcript) => transcript.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
        .Select(line => line.Trim()).Where(line => line.Length > 0).Select(line =>
        {
            string? timestamp = null;
            if (line.StartsWith('[') && line.IndexOf(']') is > 0 and var end)
            { timestamp = line[1..end]; line = line[(end + 1)..].Trim(); }
            string? speaker = null;
            var colon = line.IndexOf(':');
            if (colon > 0)
            {
                var label = line[..colon].Trim();
                if (label.Length <= 32 && (new[] { "You", "Others", "Multiple speakers", "Unknown speaker" }
                    .Contains(label, StringComparer.OrdinalIgnoreCase) || Regex.IsMatch(label, @"^(Speaker\s+\d+|Local speaker(\s+\d+)?)$", RegexOptions.IgnoreCase)))
                { speaker = label; var body = line[(colon + 1)..].Trim(); if (body.Length > 0) line = body; }
            }
            return new TranscriptChatMessage(line, speaker, string.IsNullOrEmpty(timestamp) ? null : timestamp);
        }).ToArray();
}
