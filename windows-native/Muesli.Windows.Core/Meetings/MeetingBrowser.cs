using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Muesli.Windows.Services;

public enum MeetingBadgeTone
{
    Recording,
    Processing,
    Attention,
    Neutral
}

public sealed record MeetingStatusBadge(string Label, MeetingBadgeTone Tone);

public static partial class MeetingBrowser
{
    public static MeetingStatusBadge? StatusBadge(MeetingSessionState state, bool recovered) => state switch
    {
        MeetingSessionState.Preparing or MeetingSessionState.Recording or MeetingSessionState.DegradedRecording =>
            new("Recording", MeetingBadgeTone.Recording),
        MeetingSessionState.Stopping or MeetingSessionState.Finalizing => new("Processing", MeetingBadgeTone.Processing),
        MeetingSessionState.Failed or MeetingSessionState.RecoverableInterruption =>
            new("Needs attention", MeetingBadgeTone.Attention),
        MeetingSessionState.NoteOnly => new("Note only", MeetingBadgeTone.Neutral),
        MeetingSessionState.Cancelled => new("Cancelled", MeetingBadgeTone.Neutral),
        _ => recovered ? new("Recovered", MeetingBadgeTone.Neutral) : null
    };

    public static string Timestamp(DateTime time, CultureInfo culture) =>
        $"{Day(time, culture)} at {time.ToString("t", culture)}";

    public static string Day(DateTime time, CultureInfo culture) =>
        time.ToString(
            ShortMonth(WeekdayInPattern().Replace(culture.DateTimeFormat.LongDatePattern, "").Trim(' ', ',')), culture);

    public static string MonthDay(DateTime time, CultureInfo culture) =>
        time.ToString(ShortMonth(culture.DateTimeFormat.MonthDayPattern), culture);

    private static string ShortMonth(string pattern) => pattern.Replace("MMMM", "MMM", StringComparison.Ordinal);

    public static string Duration(long durationMs)
    {
        if (durationMs <= 0) return "";
        var seconds = Math.Max(1, (long)Math.Round(durationMs / 1000d, MidpointRounding.AwayFromZero));
        if (seconds >= 3600) return $"{seconds / 3600}h {seconds % 3600 / 60}m";
        if (seconds < 60) return $"{seconds}s";
        return seconds % 60 == 0 ? $"{seconds / 60}m" : $"{seconds / 60}m {seconds % 60}s";
    }

    public static void Sync(ObservableCollection<object> shown, IReadOnlyList<object> wanted)
    {
        var (head, tail) = Unchanged(shown, wanted);
        for (var index = shown.Count - tail - 1; index >= head; index--) shown.RemoveAt(index);
        for (var index = head; index < wanted.Count - tail; index++) shown.Insert(index, wanted[index]);
    }

    public static (int Head, int Tail) Unchanged<T>(IReadOnlyList<T> shown, IReadOnlyList<T> wanted)
    {
        var shorter = Math.Min(shown.Count, wanted.Count);
        var head = 0;
        while (head < shorter && Equals(shown[head], wanted[head])) head++;
        var tail = 0;
        while (tail < shorter - head && Equals(shown[^(tail + 1)], wanted[^(tail + 1)])) tail++;
        return (head, tail);
    }

    [GeneratedRegex(@",?\s*dddd?\b\.?,?\s*")]
    private static partial Regex WeekdayInPattern();
}
