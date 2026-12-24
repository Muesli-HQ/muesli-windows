using Microsoft.Data.Sqlite;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Tests;

public sealed class MeetingChatDictationTests : IDisposable
{
    private static readonly DateTimeOffset Noon = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed class Replies(params string[] replies) : IMeetingTextGenerator
    {
        private readonly Queue<string> _replies = new(replies);
        public List<MeetingTextGenerationRequest> Requests { get; } = [];
        public string Provider => "openai";
        public string Model => "test";

        public Task<string> GenerateAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(_replies.Dequeue());
        }
    }

    private readonly MuesliPersistenceStore _persistence = MuesliPersistenceStore.OpenInMemory();

    public void Dispose() => _persistence.Dispose();

    private void Dictate(string id, string text, DateTimeOffset? at = null) =>
        _persistence.Dictations.Upsert(new DictationRecord { Id = id, Text = text, CreatedAtUtc = at ?? Noon, UpdatedAtUtc = at ?? Noon });

    private void Meeting(string id, string title, string transcript)
    {
        _persistence.Meetings.Upsert(new MeetingRecord { Id = id, Title = title, CreatedAtUtc = Noon, UpdatedAtUtc = Noon });
        _persistence.Meetings.SetTranscript(id, MeetingTranscriptKind.Raw, transcript);
    }

    private (MeetingChatEngine Engine, MeetingChatStore Store) Chat()
    {
        var store = new MeetingChatStore(_persistence.Database);
        return (new MeetingChatEngine(store), store);
    }

    private static async Task<MeetingChatTurn> Ask(MeetingChatEngine engine, MeetingChatStore store, MeetingChatScope scope, string question, IMeetingTextGenerator generator)
    {
        var session = store.CreateSession(scope, "New chat");
        var turn = store.BeginTurn(session.Id, question, scope, generator.Provider, generator.Model, Guid.NewGuid());
        await engine.AnswerAsync(turn, generator, isDraft: false);
        return Assert.Single(store.Turns(session.Id));
    }

    [Fact]
    public async Task SavedHistoryAnswersFromADictationAndCitesIt()
    {
        Dictate("d1", "Order the blue cable for the studio before Tuesday");
        var (engine, store) = Chat();
        var generator = new Replies("""{"status":"answered","markdown":"The blue cable [[S1]]."}""");
        var turn = await Ask(engine, store, MeetingChatScope.SavedHistory, "Which cable did I want?", generator);

        Assert.Equal(MeetingChatTurnState.Completed, turn.State);
        var citation = Assert.Single(turn.Citations);
        Assert.Equal(MeetingChatSourceKind.Dictation, citation.Kind);
        Assert.Equal("d1", citation.MeetingId);
        Assert.Contains("blue cable", citation.Excerpt);
        Assert.Equal(1, turn.Coverage!.EligibleDictationCount);
        Assert.Equal(1, turn.Coverage.EvidenceDictationCount);
        Assert.Equal("Saved history", turn.ScopeLabel);
        Assert.Contains("search_dictations", generator.Requests[0].System);
        Assert.Equal("1 dictation · 1 passage", MeetingChatSourceGroup.Label(turn.Citations));
    }

    [Fact]
    public async Task AMeetingsOnlyChatNeverSendsDictations()
    {
        Meeting("m1", "Launch", "Launch cable Friday");
        Dictate("d1", "Private cable note");
        var (engine, store) = Chat();
        var generator = new Replies("""{"status":"answered","markdown":"Friday [[S1]]"}""");
        var turn = await Ask(engine, store, MeetingChatScope.All, "cable?", generator);

        Assert.DoesNotContain("Private cable note", generator.Requests[0].User);
        Assert.DoesNotContain("search_dictations", generator.Requests[0].System);
        Assert.Equal("All saved meetings", turn.ScopeLabel);
        Assert.Empty(store.SearchDictations("cable", MeetingChatScope.All));
        Assert.Equal(0, store.EligibleDictationCount(MeetingChatScope.All));
    }

    [Fact]
    public async Task TheModelCanSearchDictationsByDate()
    {
        Dictate("old", "Buy paper", Noon.AddDays(-30));
        Dictate("new", "Buy ink", Noon);
        var (engine, store) = Chat();
        var generator = new Replies(
            """{"tool":"search_dictations","query":null,"from":"2026-09-30","until":"2026-10-03"}""",
            """{"status":"answered","markdown":"Ink [[S1]]"}""");
        var turn = await Ask(engine, store, MeetingChatScope.SavedHistory, "What was on my list?", generator);

        Assert.Equal(MeetingChatTurnState.Completed, turn.State);
        Assert.Equal("new", Assert.Single(turn.Citations).MeetingId);
    }

    [Fact]
    public void SearchUsesDatesNewestFirstAndSkipsBlankDictations()
    {
        Dictate("a", "alpha", Noon.AddDays(-2));
        Dictate("b", "beta", Noon);
        Dictate("blank", "   ", Noon.AddHours(1));
        var (_, store) = Chat();
        Assert.Equal(2, store.EligibleDictationCount(MeetingChatScope.SavedHistory));
        Assert.Equal(["b", "a"], store.SearchDictations("", MeetingChatScope.SavedHistory).Select(passage => passage.MeetingId));
        Assert.Equal(["a"], store.SearchDictations("", MeetingChatScope.SavedHistory, until: Noon.AddDays(-1)).Select(passage => passage.MeetingId));
        Assert.Equal(["b"], store.SearchDictations("beta", MeetingChatScope.SavedHistory).Select(passage => passage.MeetingId));
        Assert.Empty(store.SearchDictations("gamma", MeetingChatScope.SavedHistory));
    }

    [Fact]
    public async Task EditingACitedDictationMakesItsRevisionStaleAndDeletingItRemovesTheAnswer()
    {
        Dictate("d1", "Order the blue cable");
        var (engine, store) = Chat();
        var turn = await Ask(engine, store, MeetingChatScope.SavedHistory, "cable?", new Replies("""{"status":"answered","markdown":"Blue [[S1]]"}"""));
        var cited = Assert.Single(turn.Citations);
        var before = store.SourceMutationVersion();
        Assert.Equal(cited.Revision, store.Dictation("d1")!.Revision);

        Dictate("d1", "Order the red cable");
        Assert.NotEqual(cited.Revision, store.Dictation("d1")!.Revision);
        Assert.True(store.SourceMutationVersion() > before);
        Assert.Equal(MeetingChatTurnState.Completed, Assert.Single(store.Turns(turn.SessionId)).State);

        _persistence.Dictations.Delete("d1");
        var removed = Assert.Single(store.Turns(turn.SessionId));
        Assert.Equal(MeetingChatTurnState.SourceDeleted, removed.State);
        Assert.Null(removed.OriginalAnswer);
        Assert.Empty(removed.Citations);
    }

    [Fact]
    public async Task UnrelatedDictationsDoNotInvalidateAnswers()
    {
        Dictate("d1", "Order the blue cable");
        Dictate("d2", "Something else entirely");
        var (engine, store) = Chat();
        await Ask(engine, store, MeetingChatScope.SavedHistory, "cable?", new Replies("""{"status":"answered","markdown":"Blue [[S1]]"}"""));
        var before = store.SourceMutationVersion();
        _persistence.Dictations.Delete("d2");
        Assert.Equal(before, store.SourceMutationVersion());
    }

    [Fact]
    public async Task ScopeFlagSurvivesSavingAndOldChatsStayMeetingsOnly()
    {
        var (_, store) = Chat();
        var saved = store.CreateSession(MeetingChatScope.SavedHistory, "New chat");
        var old = store.CreateSession(MeetingChatScope.All, "New chat");
        await Task.Yield();
        Assert.True(store.Sessions().Single(session => session.Id == saved.Id).Scope.SearchesDictations);
        Assert.False(store.Sessions().Single(session => session.Id == old.Id).Scope.SearchesDictations);
    }

    [Fact]
    public void TheDictationStepKeepsExistingChatsAndHistory()
    {
        using var directory = new TestDirectory();
        var path = Path.Combine(directory.Path, "muesli.db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            connection.Open();
            Assert.Equal(5, SchemaMigrator.Migrate(connection, PersistenceSchema.Migrations.Where(step => step.Version <= 5).ToList()));
        }
        Guid sessionId;
        using (var upgraded = MuesliPersistenceStore.Open(path))
        {
            upgraded.Dictations.Upsert(new DictationRecord { Id = "d1", Text = "kept", CreatedAtUtc = Noon, UpdatedAtUtc = Noon });
            sessionId = new MeetingChatStore(upgraded.Database).CreateSession(MeetingChatScope.All, "Kept chat").Id;
            Assert.Equal(PersistenceSchema.CurrentVersion, upgraded.Database.Read(SchemaMigrator.ReadVersion));
        }
        using var reopened = MuesliPersistenceStore.Open(path);
        Assert.Equal("kept", reopened.Dictations.Find("d1")!.Text);
        Assert.Equal("Kept chat", new MeetingChatStore(reopened.Database).Sessions().Single(session => session.Id == sessionId).Title);
    }

    [Fact]
    public async Task SeveralChatsAreDeletedTogetherAndPendingRowsAreReported()
    {
        var (_, store) = Chat();
        var coordinator = new MeetingChatCoordinator(store, () => new Replies());
        var first = (await coordinator.CreateChatAsync(MeetingChatScope.SavedHistory))!.Value;
        var second = (await coordinator.CreateChatAsync(MeetingChatScope.SavedHistory))!.Value;
        var third = (await coordinator.CreateChatAsync(MeetingChatScope.SavedHistory))!.Value;
        var seen = new List<MeetingChatMutation>();
        coordinator.Changed += () => seen.AddRange(coordinator.Mutations.Values);

        await coordinator.DeleteChatsAsync([first, third, first]);

        Assert.Equal([second], coordinator.Sessions.Select(session => session.Id));
        Assert.Contains(MeetingChatMutation.Deleting, seen);
        Assert.Empty(coordinator.Mutations);

        await coordinator.RenameChatAsync(second, "  Studio  ");
        Assert.Equal("Studio", coordinator.Sessions.Single().Title);
        await coordinator.RenameChatAsync(second, "   ");
        Assert.Equal("Studio", coordinator.Sessions.Single().Title);
    }

    [Fact]
    public async Task ANewChatSearchesSavedHistoryAndRejectsFutureDates()
    {
        var (_, store) = Chat();
        var coordinator = new MeetingChatCoordinator(store, () => new Replies());
        Assert.True(coordinator.Scope.SearchesDictations);
        var future = MeetingChatScope.All with { StartDate = DateTimeOffset.Now.AddDays(3) };
        Assert.Null(await coordinator.SetScopeAsync(future));
        Assert.Equal(MeetingChatCoordinator.InvalidDatesMessage, coordinator.ErrorMessage);
        Assert.True(coordinator.Scope.SearchesDictations);
    }

    [Fact]
    public void ListSelectionFollowsControlAndShiftClicks()
    {
        Guid[] order = [.. Enumerable.Range(0, 5).Select(_ => Guid.NewGuid())];
        var selection = new MeetingChatListSelection();
        bool Click(int index, bool control = false, bool shift = false) => selection.Click(order[index], control, shift, order, id => id == order[2]);

        Assert.True(Click(0));
        Assert.False(Click(1, control: true));
        Assert.True(selection.IsSelecting);
        Assert.False(Click(4, shift: true));
        Assert.Equal(new[] { order[1], order[3], order[4] }.ToHashSet(), selection.Selected.ToHashSet());
        Assert.Equal(3, selection.Targets(order[4]).Count);
        Assert.Equal([order[0]], selection.Targets(order[0]));

        Assert.False(Click(4));
        Assert.False(selection.Contains(order[4]));
        selection.Keep([order[0]]);
        Assert.False(selection.IsSelecting);
        selection.Toggle();
        Assert.True(selection.IsSelecting);
        selection.End();
        Assert.True(Click(3));
    }

    [Fact]
    public async Task AnEmptyLibraryIsReportedOnlyAfterItWasRead()
    {
        var (_, store) = Chat();
        var coordinator = new MeetingChatCoordinator(store, () => new Replies());
        await coordinator.RefreshChoicesAsync();
        Assert.True(coordinator.HasNothingSaved);
        Dictate("d1", "Order the blue cable");
        await coordinator.RefreshChoicesAsync();
        Assert.False(coordinator.HasNothingSaved);
        Assert.Equal(1, coordinator.DictationCount);
        var citation = new MeetingChatCitation("S1", "d1", "Dictation", Noon, MeetingChatSourceKind.Dictation, "Order", new(0, 5), null, "r");
        Assert.Equal("Order the blue cable", (await coordinator.SourceAsync(citation))!.Transcript);
        Assert.Null(await coordinator.SourceAsync(citation with { Kind = MeetingChatSourceKind.Transcript }));
    }
}
