using Muesli.Windows.Services;

namespace Muesli.Windows.Core.Insights;

public sealed class InsightsLibrary
{
    private const int LongestHeatmapDays = 3_660;
    private const double QuietIntensity = 0.12;
    private const double LowestActiveIntensity = 0.35;

    private readonly IReadOnlyList<Session> _dictations;
    private readonly IReadOnlyList<Session> _meetings;

    public InsightsLibrary(
        IEnumerable<(DateTime Timestamp, string Text, int DurationMs)> dictations,
        IEnumerable<(DateTime CreatedAt, string Transcript)> meetings)
    {
        _dictations = dictations.AsParallel().AsOrdered()
            .Select(item => new Session(item.Timestamp, item.Text, LibraryMetrics.CountWords(item.Text), item.DurationMs))
            .ToList();
        _meetings = meetings.AsParallel().AsOrdered()
            .Select(item => (item.CreatedAt, Text: InsightsWordAnalyzer.CleanMeetingTranscript(item.Transcript)))
            .Select(item => new Session(item.CreatedAt, item.Text, LibraryMetrics.CountWords(item.Text), 0))
            .ToList();
    }

    public static bool IsFinished(MeetingSessionState state) =>
        state is MeetingSessionState.Completed or MeetingSessionState.NoteOnly or MeetingSessionState.Idle;

    public InsightsSnapshot Snapshot(InsightsRange range, DateTime now)
    {
        var today = now.Date;
        var start = InsightsWordAnalyzer.StartDate(range, today);
        var dictations = Since(_dictations, start);
        var meetings = Since(_meetings, start);
        var activity = DailyActivity(dictations, meetings, start, today);
        var dictationDays = _dictations.Select(session => session.Day).Distinct().ToList();
        return new InsightsSnapshot(
            range,
            now,
            Totals(_dictations, _meetings),
            Totals(dictations, meetings),
            activity,
            LibraryMetrics.CurrentStreakDays(dictationDays, today),
            LibraryMetrics.LongestStreakDays(dictationDays),
            dictations.Concat(meetings).Select(session => session.Day).Distinct().Count(),
            InsightsWordAnalyzer.TopWords(dictations.Select(session => session.Text)),
            InsightsWordAnalyzer.TopWords(meetings.Select(session => session.Text)));
    }

    private static IReadOnlyList<Session> Since(IReadOnlyList<Session> sessions, DateTime? start) =>
        start is null ? sessions : sessions.Where(session => session.Day >= start).ToList();

    private static InsightsTotals Totals(IReadOnlyList<Session> dictations, IReadOnlyList<Session> meetings)
    {
        var timed = dictations.Where(session => session.DurationMs > 0).ToList();
        return new InsightsTotals(
            dictations.Sum(session => session.Words),
            dictations.Count,
            meetings.Sum(session => session.Words),
            meetings.Count,
            LibraryMetrics.AverageWordsPerMinute(
                timed.Sum(session => session.Words), timed.Sum(session => (long)session.DurationMs)));
    }

    private static IReadOnlyList<InsightsDailyActivity> DailyActivity(
        IReadOnlyList<Session> dictations, IReadOnlyList<Session> meetings, DateTime? start, DateTime today)
    {
        var words = dictations.GroupBy(session => session.Day).ToDictionary(day => day.Key, day => day.Sum(session => session.Words));
        var meetingCounts = meetings.GroupBy(session => session.Day).ToDictionary(day => day.Key, day => day.Count());
        var first = start ?? words.Keys.Concat(meetingCounts.Keys).Append(today).Min();
        var from = first < today.AddDays(-LongestHeatmapDays) ? today.AddDays(-LongestHeatmapDays) : first;
        var peak = Math.Max(1, words.Values.DefaultIfEmpty(0).Max());
        return Enumerable.Range(0, (today - from).Days + 1)
            .Select(offset => from.AddDays(offset))
            .Select(day => new InsightsDailyActivity(
                day,
                words.GetValueOrDefault(day),
                meetingCounts.GetValueOrDefault(day),
                words.GetValueOrDefault(day) is var count and > 0
                    ? LowestActiveIntensity + ((1 - LowestActiveIntensity) * count / peak)
                    : QuietIntensity))
            .ToList();
    }

    private sealed record Session(DateTime Timestamp, string Text, int Words, int DurationMs)
    {
        public DateTime Day { get; } = Timestamp.Date;
    }
}
