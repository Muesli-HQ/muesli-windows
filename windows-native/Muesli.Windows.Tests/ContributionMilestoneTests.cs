using System.Globalization;

namespace Muesli.Windows.Tests;

public sealed class ContributionMilestoneTests
{
    private static ContributionMilestones Launch(ContributionProgress progress, long words = 1000, long meetings = 25)
    {
        var session = new ContributionMilestones(progress);
        session.Refresh(new(words, meetings));
        return session;
    }

    [Theory]
    [InlineData(0, 0, 1000, 25)]
    [InlineData(1000, 25, 2000, 50)]
    [InlineData(30500, 92, 31000, 100)]
    public void ExistingHistoryStartsAboveCurrentTotals(int words, int meetings, int nextWords, int nextMeetings)
    {
        var session = Launch(new(), words, meetings);
        Assert.Equal(new ContributionProgress(nextWords, nextMeetings), session.Progress);
        Assert.Null(session.Prompt);
    }

    [Fact]
    public void WordsWinAndLaterSkipsOnlyWordsUntilNextLaunch()
    {
        var session = Launch(new(), 999, 24);
        Assert.Null(session.ShareCount);
        session.Refresh(new(1098, 25));
        Assert.Equal("You crossed 1,000 words!", session.Prompt!.Title);
        Assert.Equal([ContributionAction.GitHub, ContributionAction.Coffee], session.Prompt.Actions);
        session.Respond(null);
        Assert.Equal(new ContributionProgress(2000, 25), session.Progress);
        session.Refresh(new(2000, 26));
        Assert.Null(session.Prompt);

        var next = Launch(session.Progress, 1098, 25);
        Assert.Equal("You captured 25 meetings!", next.Prompt!.Title);
        next.Respond(null);
        Assert.Equal(new ContributionProgress(2000, 50), next.Progress);
        Assert.Null(next.Prompt);
    }

    [Fact]
    public void FullIntervalBehindSkipsBacklogAndDeletionDoesNotReplayIt()
    {
        var session = Launch(new(1000, 25), 2000, 51);
        Assert.Equal(new ContributionProgress(3000, 75), session.Progress);
        Assert.Null(session.Prompt);
        session.Refresh(new(0, 0));
        session.Refresh(new(2999, 74));
        Assert.Null(session.Prompt);
        session.Refresh(new(3000, 74));
        Assert.Equal(3000, session.Prompt!.Count);
    }

    [Theory]
    [InlineData(ContributionAction.Coffee, ContributionAction.GitHub)]
    [InlineData(ContributionAction.GitHub, ContributionAction.Coffee)]
    public void ClicksPersistIndividuallyAndFinishBothKinds(ContributionAction first, ContributionAction second)
    {
        var session = Launch(new(1000, 25));
        session.Respond(first);
        Assert.Null(session.Prompt);
        using var directory = new TestDirectory();
        var file = directory.File("milestones.json");
        new AtomicJsonFile().Save(file, session.Progress);
        var saved = new AtomicJsonFile().Load(file, new ContributionProgress()).Value;
        var meeting = Launch(saved, 999);
        Assert.Equal([second], meeting.Prompt!.Actions);
        var words = Launch(saved);
        Assert.Equal([second, ContributionAction.Tweet, ContributionAction.LinkedIn], words.Prompt!.Actions);
        words.Respond(second);
        Assert.Null(words.Progress.NextMeetings);
        var social = Launch(words.Progress);
        Assert.Equal([ContributionAction.Tweet, ContributionAction.LinkedIn], social.Prompt!.Actions);
        Assert.Contains("sharing your milestone", social.Prompt.Message);
        social.Respond(ContributionAction.LinkedIn);
        var last = Launch(social.Progress);
        Assert.Equal([ContributionAction.Tweet], last.Prompt!.Actions);
        last.Respond(ContributionAction.Tweet);
        Assert.Null(last.Progress.NextWords);
        Assert.Null(Launch(last.Progress, 90000, 90).Prompt);
    }

    [Fact]
    public void AboutSharesUseTheLastWholeThousandAndRemainAvailableAfterCompletion()
    {
        var session = Launch(new(31000, 25, Coffee: true), 999);
        session.ShareFromAbout(ContributionAction.Tweet);
        Assert.False(session.Progress.Tweet);
        session.Refresh(new(31999, 25));
        Assert.Equal(31000, session.ShareCount);
        session.ShareFromAbout(ContributionAction.LinkedIn);
        Assert.Equal([ContributionAction.GitHub, ContributionAction.Tweet], session.Prompt!.Actions);
        session.ShareFromAbout(ContributionAction.Tweet);
        session.Respond(ContributionAction.GitHub);
        Assert.Null(session.Progress.NextWords);
        Assert.Equal(31000, session.ShareCount);
        session.Refresh(new(100, 0));
        Assert.Null(session.ShareCount);
    }

    [Fact]
    public void ShareLinksEncodeEnglishCopyAndSupportLinksCarryNoUsageData()
    {
        var prior = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            var text = ContributionLinks.Message(31000);
            Assert.Contains("31,000 words", text);
            Assert.EndsWith("https://muesli.works/windows", text);
            var x = ContributionLinks.Destination(ContributionAction.Tweet, 31000);
            Assert.Equal("https://x.com/intent/tweet?text=" + Uri.EscapeDataString(text), x.AbsoluteUri);
            var linkedIn = ContributionLinks.Destination(ContributionAction.LinkedIn, 31000);
            Assert.StartsWith("https://www.linkedin.com/feed/?shareActive=true&text=" + Uri.EscapeDataString(text) + "&url=", linkedIn.AbsoluteUri);
            Assert.Equal("https://buymeacoffee.com/phequals7", ContributionLinks.Destination(ContributionAction.Coffee, 25).AbsoluteUri);
            Assert.Equal("https://github.com/Muesli-HQ/muesli-windows", ContributionLinks.Destination(ContributionAction.GitHub, 25).AbsoluteUri);
        }
        finally { CultureInfo.CurrentCulture = prior; }
    }

    [Fact]
    public void LibraryCountsOnlySavedDictationWordsAndFinishedOrNotesOnlyMeetings()
    {
        using var directory = new TestDirectory();
        using var library = TestLibrary.Open(directory.Path);
        Assert.Equal(new ContributionTotals(), library.ReadContributionTotals());
        library.AppendDictation(new("d", DateTime.Now, "one two three", 1000, "model"));
        library.SaveMeetings(Enum.GetValues<MeetingSessionState>().Select(state =>
            new PersistedMeeting { Id = state.ToString(), CreatedAt = DateTime.Now,
                SessionState = state, Title = "Planning", WordCount = 300, Transcript = "meeting words" }));
        Assert.Equal(new ContributionTotals(3, 2), library.ReadContributionTotals());
        library.DeleteDictation("d");
        library.DeleteMeeting(nameof(MeetingSessionState.NoteOnly));
        Assert.Equal(new ContributionTotals(0, 1), library.ReadContributionTotals());
    }
}
