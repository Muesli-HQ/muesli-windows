using Muesli.Windows.Cotypist;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Tests;

public sealed class LibrarySearchTests : IDisposable
{
    private static readonly DateTimeOffset Anchor = new(2026, 3, 14, 9, 30, 0, TimeSpan.Zero);

    private readonly TestDirectory _directory = new();
    private readonly SqliteLibraryHistoryAdapter _history;
    private readonly LibrarySearch _search;

    public LibrarySearchTests()
    {
        Assert.True(LibraryDatabaseStartup.Prepare(_directory.Path).IsReady);
        _history = SqliteLibraryHistoryAdapter.Open(_directory.Path);
        _search = new LibrarySearch(_history);
    }

    public void Dispose()
    {
        _history.Dispose();
        _directory.Dispose();
    }

    [Fact]
    public void ATitleMatchComesFirstThenTheExactPhraseThenScatteredWordsNewestFirst()
    {
        Meeting("old-title", "Budget review", -30);
        Dictation("scattered", "the review covers next year's budget", 3);
        Dictation("phrase-old", "send the budget review today", 1);
        Dictation("phrase-new", "our budget reviews were late", 2);

        Assert.Equal(["old-title", "phrase-new", "phrase-old", "scattered"], Ids("budget review"));
    }

    [Fact]
    public void EveryPartOfAMeetingIsFoundAndNamesWhereItMatched()
    {
        Meeting("m", "Weekly", 0, summary: "## Decisions\n- Move the **launch** to June", notes: "ask about parking", transcript: "[00:01] Speaker 1: hello there");
        _history.Store.Meetings.ReplaceSpeakerAliases("m", new Dictionary<string, string> { ["Speaker 1"] = "Priya Raman" });
        _history.Store.Meetings.UpsertFollowUp(new FollowUpRecord { Id = "f", MeetingId = "m", Text = "Send the contract" });
        _history.Store.Folders.Upsert(new FolderRecord { Id = "folder", Name = "Northwind", CreatedAtUtc = Anchor, UpdatedAtUtc = Anchor });
        _history.Store.Meetings.MoveToFolder("m", "folder");

        Assert.Equal("", One("weekly").MatchedIn);
        Assert.Equal("Notes", One("launch").MatchedIn);
        Assert.Equal("Written notes", One("parking").MatchedIn);
        Assert.Equal("Transcript", One("hello").MatchedIn);
        Assert.Equal("Speaker", One("priya").MatchedIn);
        Assert.Equal("Follow-up", One("contract").MatchedIn);
        Assert.Equal("Folder", One("northwind").MatchedIn);
        Assert.Equal("Move the launch to June", One("launch").Excerpt.Text);
        Assert.Equal("Priya Raman: hello there", One("hello").Excerpt.Text);
    }

    [Fact]
    public void AWordTakenOutOfATranscriptNoLongerFindsTheMeeting()
    {
        Meeting("m", "Weekly", 0, notes: "ask about parking", transcript: "[00:01] Speaker 1: the codename is Falcon");
        Meeting("m", "Weekly", 0, notes: "ask about parking", transcript: "[00:01] Speaker 1: the codename is Heron");

        Assert.Empty(Ids("falcon"));
        Assert.Equal(["m"], Ids("codename heron"));
        Assert.Equal(["m"], Ids("weekly parking heron"));
    }

    [Fact]
    public void AZeroCharacterInTheSearchTextIsIgnored()
    {
        Dictation("d", "send the budget", 1);

        Assert.Equal(["d"], Ids("bud\0get"));
    }

    [Fact]
    public void AHeadingIsShownOnlyWhenItIsWhatMatched()
    {
        Meeting("m", "Weekly", 0, summary: "## Summary\nThe team reviewed the plan.\n\n## Open questions\nWho signs?");

        Assert.Equal("The team reviewed the plan. Who signs?", One("reviewed").Excerpt.Text);
        Assert.Equal("questions", One("questions").Excerpt.FirstMatch);
        Assert.Equal("The team reviewed the plan. Who signs?", One("weekly").Excerpt.Text);
    }

    [Fact]
    public void ATranscriptPreviewKeepsTheTimeOrSpeakerLabelThatWasSearchedFor()
    {
        Meeting("m", "Weekly", 0, transcript: "[00:01:05] Speaker 1: hello there");
        _history.Store.Meetings.ReplaceSpeakerAliases("m", new Dictionary<string, string> { ["Speaker 1"] = "Priya Raman" });

        Assert.Equal("01:05", One("01:05").Excerpt.FirstMatch);
        Assert.Equal("Speaker 1", One("speaker 1").Excerpt.FirstMatch);
    }

    [Fact]
    public void ATitleMatchIsHighlightedOnlyWhereTheTitleIsShown()
    {
        Meeting("m", "Budget review", 0);
        Dictation("d", "the budget is late", 1);

        var hits = _search.Search(new LibrarySearchRequest { Text = "budget" }).Hits;

        Assert.Equal(new TextHighlight(0, 6), Assert.Single(hits.Single(hit => hit.Id == "m").TitleHighlights));
        Assert.Empty(hits.Single(hit => hit.Id == "d").TitleHighlights);
    }

    [Fact]
    public void TheExcerptShowsTheMatchDeepInsideALongTranscriptWithItsHighlight()
    {
        var filler = string.Join(' ', Enumerable.Repeat("nothing relevant here", 400));
        Meeting("m", "Weekly", 0, transcript: $"{filler} the Zürich office opens {filler}");

        var excerpt = One("zurich off").Excerpt;

        Assert.StartsWith("…", excerpt.Text);
        Assert.EndsWith("…", excerpt.Text);
        Assert.Equal("Zürich off", excerpt.FirstMatch);
        Assert.InRange(excerpt.Text.Length, 100, 225);
    }

    [Fact]
    public void AWordInsideAnotherWordIsOfferedOnlyWhenNothingElseMatches()
    {
        Dictation("inside", "please restart the server", 2);
        Assert.Equal(["inside"], Ids("start"));

        Dictation("whole", "start the server", 1);
        Assert.Equal(["whole"], Ids("start"));
    }

    [Fact]
    public void TextWrittenWithoutSpacesIsFoundInTheMiddleOfASentence()
    {
        Dictation("chinese", "我们明天下午开会讨论预算", 1);
        Dictation("japanese", "明日の会議は午後です", 2);

        Assert.Equal(["chinese"], Ids("开会"));
        Assert.Equal("会議", One("会議").Excerpt.FirstMatch);
    }

    [Fact]
    public void ADictationIsNotFoundByTheNameOfTheModelThatWroteIt()
    {
        Dictation("one", "lunch at noon", 1, model: "Parakeet v3");
        Dictation("two", "the parakeet sang", 2, model: "Parakeet v3");

        Assert.Equal(["two"], Ids("parakeet"));
        Assert.Empty(Ids("v3"));
    }

    [Fact]
    public void ComputerUseCommandsAreTheirOwnKindAndEveryKindIsCounted()
    {
        Dictation("dictation", "open the report", 1);
        Dictation("command", "open the calendar", 2, model: ComputerUseConfiguration.HistoryLabel);
        Meeting("meeting", "Open questions", 0);

        var result = _search.Search(new LibrarySearchRequest { Text = "open", Kinds = new HashSet<LibrarySearchKind> { LibrarySearchKind.Command } });

        Assert.Equal(["command"], result.Hits.Select(hit => hit.Id));
        Assert.Equal((1, 1, 1), (result.Count(LibrarySearchKind.Dictation), result.Count(LibrarySearchKind.Command), result.Count(LibrarySearchKind.Meeting)));
    }

    [Fact]
    public void AcceptedAutoTypeTextAndItsAppAreSearchable()
    {
        var typed = new CotypistSuggestionEvent(Anchor, "slack.exe", "Slack", "typing", "the quarterly numbers", "the quarterly numbers",
            CotypistOutcome.Accepted, null, null, null, "field", "local", "Please send ");
        var ignored = typed with { AcceptedText = "", SuggestionText = "a private quarterly guess", Outcome = CotypistOutcome.Ignored };
        new CotypistHistoryStore(_history.Store.Database).Record(typed);
        new CotypistHistoryStore(_history.Store.Database).Record(ignored);

        var hit = One("quarterly");

        Assert.Equal(LibrarySearchKind.AutoType, hit.Kind);
        Assert.Equal("Slack", hit.App?.Name);
        Assert.Equal("Please send the quarterly numbers", hit.FullText);
        Assert.Empty(Ids("guess"));
        Assert.Single(_search.Search(new LibrarySearchRequest { Text = "quarterly", AppId = "SLACK.EXE" }).Hits);
        Assert.Empty(_search.Search(new LibrarySearchRequest { Text = "quarterly", AppId = "winword.exe" }).Hits);
    }

    [Fact]
    public void AskMeetingsAnswersAreFoundUntilTheirSourceMeetingIsDeleted()
    {
        Meeting("m", "Weekly", 0);
        Execute("""
            INSERT INTO meeting_chat_threads VALUES ('t', '{"title":"Pricing plan"}', 100);
            INSERT INTO meeting_chat_thread_meetings VALUES ('t', 'm', 'anchor');
            INSERT INTO meeting_chat_turns VALUES ('u', 't', 0, 'completed', '{"question":"what changed","originalAnswer":"the tariff doubled"}');
            INSERT INTO meeting_chat_dependencies VALUES ('u', 'm', 'r');
            """);

        var hit = One("tariff");
        Assert.Equal((LibrarySearchKind.Chat, "t", "Pricing plan", "m"), (hit.Kind, hit.Id, hit.Title, hit.MeetingId));

        _history.DeleteMeeting("m");
        Assert.Empty(Ids("tariff"));
    }

    [Fact]
    public void DateAppAndPersonNarrowTheResults()
    {
        Dictation("old", "shared words", -10, app: new DictationApp("slack", "Slack"));
        Dictation("new", "shared words", 0);
        Meeting("with", "Shared words", 0);
        Meeting("without", "Shared words", 0);

        Assert.DoesNotContain("old", _search.Search(new LibrarySearchRequest { Text = "shared", Since = Anchor.AddDays(-1) }).Hits.Select(hit => hit.Id));
        var fromSlack = Assert.Single(_search.Search(new LibrarySearchRequest { Text = "shared", AppId = "slack" }).Hits);
        Assert.Equal(("old", "Slack"), (fromSlack.Id, fromSlack.App?.Name));

        var person = new LibrarySearchRequest { MeetingIds = new HashSet<string> { "with" } };
        Assert.Equal(["with"], _search.Search(person).Hits.Select(hit => hit.Id));
        Assert.Equal(["with"], _search.Search(person with { Text = "shared" }).Hits.Select(hit => hit.Id));
    }

    [Fact]
    public void AnEmptyQueryAndPlainPunctuationFindNothing()
    {
        Dictation("d", "\"quoted\" words * here", 0);

        Assert.Empty(Ids(""));
        Assert.Empty(Ids("  \" * "));
        Assert.Equal(["d"], Ids("\"quoted\""));
    }

    [Fact]
    public void AnEditIsSearchableAtOnceAndADeletedRecordIsGone()
    {
        Meeting("m", "Weekly", 0, transcript: "first draft");
        _history.SaveMeetings([_history.FindMeeting("m")! with { ManualNotes = "call the plumber" }]);
        Assert.Equal(["m"], Ids("plumber"));

        Assert.True(_history.DeleteMeeting("m"));
        Assert.False(_history.DeleteMeeting("m"));
        Assert.Empty(Ids("plumber"));
    }

    [Fact]
    public void PeopleComeFromTheMeetingsStillInTheLibrary()
    {
        Meeting("m", "Weekly", 0);
        MeetingParticipants.Add(_directory.Path, "m", "Renée Dubois", "renee@example.com");
        MeetingParticipants.Add(_directory.Path, "gone", "Renée Elsewhere", null);

        var person = Assert.Single(_search.People(_directory.Path, "renee"));
        Assert.Equal(["m"], person.MeetingIds);
    }

    [Theory]
    [InlineData(LibrarySearchPeriod.AnyTime, null)]
    [InlineData(LibrarySearchPeriod.PastWeek, -7)]
    [InlineData(LibrarySearchPeriod.PastMonth, -30)]
    public void PeriodsStartWhereMacOSStartsThem(LibrarySearchPeriod period, int? days) =>
        Assert.Equal(days is { } offset ? Anchor.AddDays(offset) : null, LibrarySearchRequest.StartOf(period, Anchor));

    [Fact]
    public void TodayStartsAtLocalMidnight() =>
        Assert.Equal(Anchor.LocalDateTime.Date, LibrarySearchRequest.StartOf(LibrarySearchPeriod.Today, Anchor)!.Value.LocalDateTime);

    private IEnumerable<string> Ids(string text) => _search.Search(new LibrarySearchRequest { Text = text }).Hits.Select(hit => hit.Id);

    private LibrarySearchHit One(string text) => Assert.Single(_search.Search(new LibrarySearchRequest { Text = text }).Hits);

    private void Dictation(string id, string text, int day, string model = "", DictationApp? app = null) =>
        _history.AppendDictation(new PersistedDictation(id, Anchor.AddDays(day).UtcDateTime, text, 1_000, model, app?.Id, app?.Name));

    private void Meeting(string id, string title, int day, string summary = "", string notes = "", string transcript = "") =>
        _history.SaveMeetings([new PersistedMeeting
        {
            Id = id, Title = title, CreatedAt = Anchor.AddDays(day).UtcDateTime, Summary = summary, ManualNotes = notes, Transcript = transcript
        }]);

    private void Execute(string sql) => _history.Store.Database.Write(connection =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    });
}
