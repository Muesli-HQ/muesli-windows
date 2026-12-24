using Muesli.Windows.Core.Insights;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class InsightsLibraryTests
{
    private static readonly DateTime Now = new(2026, 10, 14, 15, 0, 0);

    [Fact]
    public void TheHeatmapCountsDictatedWordsAndMeetingsSeparately()
    {
        var snapshot = Build([(Now, "one two three", 60_000)], [(Now, "[10:00:00] You: hello there everyone"), (Now.AddDays(-1), "")]);

        var today = snapshot.DailyActivity[^1];
        Assert.Equal((Now.Date, 3, 1), (today.Date, today.Words, today.Meetings));
        Assert.Equal((0, 1), (snapshot.DailyActivity[^2].Words, snapshot.DailyActivity[^2].Meetings));
        Assert.Equal((3, 3, 2), (snapshot.Selected.DictationWords, snapshot.Selected.MeetingWords, snapshot.ActiveDaysInRange));
    }

    [Fact]
    public void OnlyFinishedMeetingsAreCounted() =>
        Assert.Equal(
            [MeetingSessionState.Idle, MeetingSessionState.Completed, MeetingSessionState.NoteOnly],
            Enum.GetValues<MeetingSessionState>().Where(InsightsLibrary.IsFinished).OrderBy(state => state == MeetingSessionState.Idle ? 0 : state == MeetingSessionState.Completed ? 1 : 2));

    [Fact]
    public void AllTimeStartsWithTheFirstActivityAndEndsToday()
    {
        var snapshot = Build([(Now.AddDays(-500), "old words", 0), (Now, "new", 0)], []);
        Assert.Equal((501, Now.Date.AddDays(-500), Now.Date),
            (snapshot.DailyActivity.Count, snapshot.DailyActivity[0].Date, snapshot.DailyActivity[^1].Date));
        Assert.Equal(Now.Date, Assert.Single(Build([], []).DailyActivity).Date);
    }

    [Fact]
    public void ARangeScopesTotalsButNotLifetimeOrStreaks()
    {
        var library = new InsightsLibrary(
            [(Now, "one two", 60_000), (Now.AddDays(-1), "three", 60_000), (Now.AddDays(-200), "four five six", 60_000)], []);

        var recent = library.Snapshot(InsightsRange.ThirtyDays, Now);

        Assert.Equal((2, 3), (recent.Selected.DictationSessions, recent.Selected.DictationWords));
        Assert.Equal((3, 6), (recent.Lifetime.DictationSessions, recent.Lifetime.DictationWords));
        Assert.Equal((30, 2, 2), (recent.DailyActivity.Count, recent.CurrentStreakDays, recent.LongestStreakDays));
        Assert.Equal(6, library.Snapshot(InsightsRange.AllTime, Now).Selected.DictationWords);
    }

    [Fact]
    public void ThePaceIgnoresDictationsWithoutADuration()
    {
        var snapshot = Build([(Now, "one two three four", 60_000), (Now, string.Join(' ', Enumerable.Repeat("imported", 500)), 0)], []);
        Assert.Equal(4, snapshot.Selected.AverageWpm);
        var totals = LibraryMetrics.Summarize([(Now, 4, 60_000), (Now, 500, 0)], Now);
        Assert.Equal((2, 504, 4, 1), (totals.Sessions, totals.Words, totals.AverageWordsPerMinute, totals.CurrentStreakDays));
    }

    [Theory]
    [InlineData("I don't think the deploy worked, so deploy again. Deploy!", "deploy", 3)]
    [InlineData("para la reunión con el equipo: reunión de equipo, reunión", "reunión", 3)]
    [InlineData("और बैठक का समय है, बैठक", "बैठक", 2)]
    public void TheWordCloudSkipsCommonWordsOfTheSpokenLanguage(string text, string word, int count)
    {
        var words = InsightsWordAnalyzer.TopWords([text]);
        Assert.Equal(new InsightWordCount(word, count), words[0]);
        Assert.DoesNotContain(words, item => item.Word is "don't" or "the" or "para" or "con" or "और" or "का");
    }

    [Fact]
    public void TheWordCloudIsCappedAndLeavesOutNumbers()
    {
        var words = InsightsWordAnalyzer.TopWords([string.Join(' ', Enumerable.Range('a', 26).SelectMany(first => new[] { $"{(char)first}lpha", $"{(char)first}eta" })) + " 2026 v2"]);
        Assert.Equal(InsightsWordAnalyzer.WordCloudSize, words.Count);
        Assert.DoesNotContain(words, item => item.Word.Any(char.IsDigit));
    }

    [Theory]
    [InlineData("[10:15:30] Alice Smith: hello\n[10:15:40] You: note: later", "hello\nnote: later")]
    [InlineData("Speaker 1: hi\nOthers: yes [Music playing]", "hi\nyes  ")]
    [InlineData("Decision: ship on Friday", "Decision: ship on Friday")]
    [InlineData(null, "")]
    public void SpeakerLabelsAreNotCountedAsWords(string? transcript, string expected) =>
        Assert.Equal(expected, InsightsWordAnalyzer.CleanMeetingTranscript(transcript));

    private static InsightsSnapshot Build(
        IEnumerable<(DateTime, string, int)> dictations, IEnumerable<(DateTime, string)> meetings) =>
        InsightsWordAnalyzer.Build(dictations, meetings, InsightsRange.AllTime, Now);
}
