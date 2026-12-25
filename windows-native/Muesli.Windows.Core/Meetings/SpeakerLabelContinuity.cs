using System.Globalization;

namespace Muesli.Windows.Services;

public static class SpeakerLabelContinuity
{
    private const string NumberedPrefix = "Speaker ";
    private const int SecondsPerDay = 24 * 60 * 60;

    private sealed record TimedLine(int Second, string Label, int Weight);

    public static string KeepLabels(string transcript, string previousTranscript)
    {
        var previous = TimedLines(previousTranscript);
        var current = TimedLines(transcript).Where(line => IsNumbered(line.Label)).ToList();
        if (previous.Count == 0 || current.Count == 0) return transcript;

        var votes = new Dictionary<(string Current, string Previous), int>();
        foreach (var line in current)
        {
            var before = SpokenAt(line.Second, previous);
            if (!IsRemoteSpeaker(before.Label)) continue;
            var pair = (line.Label, before.Label);
            votes[pair] = votes.GetValueOrDefault(pair) + line.Weight;
        }

        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var ((label, before), _) in votes.OrderByDescending(vote => vote.Value))
            if (!labels.ContainsKey(label) && !labels.ContainsValue(before)) labels[label] = before;

        var taken = previous.Select(line => line.Label).Where(IsNumbered).Select(Number).DefaultIfEmpty(0).Max();
        foreach (var label in current.Select(line => line.Label).Distinct(StringComparer.Ordinal))
            if (!labels.ContainsKey(label)) labels[label] = NumberedPrefix + (++taken).ToString(CultureInfo.InvariantCulture);
        return SpeakerTranscript.Relabel(transcript, labels);
    }

    private static TimedLine SpokenAt(int second, IReadOnlyList<TimedLine> lines) =>
        lines.LastOrDefault(line => line.Second <= second) ?? lines[0];

    private static bool IsNumbered(string label) =>
        label.StartsWith(NumberedPrefix, StringComparison.Ordinal) && int.TryParse(label.AsSpan(NumberedPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private static int Number(string label) => int.Parse(label.AsSpan(NumberedPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture);

    private static bool IsRemoteSpeaker(string label) =>
        IsNumbered(label) || !SpeakerTranscript.IsBuiltInLabel(label);

    private static List<TimedLine> TimedLines(string transcript)
    {
        var lines = new List<TimedLine>();
        foreach (var line in TextLines.Split(transcript))
        {
            if (SpeakerTranscript.ParseLine(line.Text) is not { Timestamp: { } stamp } parsed ||
                !TimeSpan.TryParseExact(stamp.Replace('.', ':'), @"hh\:mm\:ss", CultureInfo.InvariantCulture, out var time)) continue;
            var second = (int)time.TotalSeconds;
            if (lines.Count > 0 && second < lines[^1].Second - SecondsPerDay / 2) second += SecondsPerDay;
            lines.Add(new TimedLine(second, parsed.Label, parsed.Body.Length));
        }
        return lines;
    }
}
