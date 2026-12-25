using Muesli.Windows.Services;
using Muesli.Windows.Services.Chat;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Tests;

public sealed class PrivateChatTests : IDisposable
{
    private const string PrivateQuestion = "Does the zeppelin launch slip?";
    private const string PrivateAnswer = "The marmalade date is Friday";

    private sealed class Replies(params string[] replies) : IMeetingTextGenerator
    {
        private readonly Queue<string> _replies = new(replies);
        public string Provider => "openai";
        public string Model => "test-model";

        public Task<string?> GenerateTitleAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<string?>("""{"title":"Private title"}""");

        public Task<string> GenerateAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(_replies.Dequeue());
    }

    private readonly string _folder = Directory.CreateTempSubdirectory("muesli-private-chat-").FullName;
    private readonly MuesliPersistenceStore _persistence;
    private readonly string _meeting;

    public PrivateChatTests()
    {
        _persistence = MuesliPersistenceStore.Open(Path.Combine(_folder, "muesli.db"));
        _meeting = Meeting("Launch", "We ship on Friday.");
        using var saved = new MeetingChatStore(_persistence.Database);
        saved.BeginTurn(null, "A saved question", MeetingChatScope.All, "p", "m");
        saved.InterruptPendingTurns();
        saved.PrepareIndex();
    }

    public void Dispose()
    {
        _persistence.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private string Meeting(string title, string transcript)
    {
        var id = Guid.NewGuid().ToString();
        var at = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        _persistence.Meetings.Upsert(new MeetingRecord { Id = id, Title = title, CreatedAtUtc = at, UpdatedAtUtc = at });
        _persistence.Meetings.SetTranscript(id, MeetingTranscriptKind.Raw, transcript);
        return id;
    }

    private byte[] LibraryFiles() => Directory.GetFiles(_folder).Where(file => !file.EndsWith("-shm", StringComparison.Ordinal)).Order()
        .SelectMany(file =>
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }).ToArray();

    private MeetingChatTurn Answer(MeetingChatStore chat)
    {
        var scope = new MeetingChatScope(MeetingChatSelection.Meetings([_meeting]));
        var turn = chat.BeginTurn(null, PrivateQuestion, scope, "p", "m");
        var evidence = chat.Retrieve("Friday", scope, includeScopeContext: true);
        chat.AttachEvidence(turn.Id, evidence.Dependencies, turn.AttemptId);
        Assert.True(chat.FinishTurn(turn.Id, PrivateAnswer, evidence.Passages.Select(passage => passage.Citation).ToList(), evidence.Dependencies,
            attemptId: turn.AttemptId));
        return turn;
    }

    [Fact]
    public async Task AWholePrivateConversationLeavesTheLibraryFilesAsTheyWere()
    {
        var before = LibraryFiles();
        var chat = new MeetingChatCoordinator(MeetingChatStore.OpenPrivate(_persistence.Database),
            () => new Replies($$"""{"status":"answered","markdown":"{{PrivateAnswer}} [[S1]]"}"""));
        Assert.True(chat.IsPrivate);
        Assert.Empty(chat.Sessions);

        chat.PrepareContextualDraft(new MeetingChatScope(MeetingChatSelection.Meetings([_meeting])));
        await chat.SendAsync(PrivateQuestion);
        await chat.WaitForIdleAsync();

        Assert.StartsWith(PrivateAnswer, Assert.Single(chat.Turns).OriginalAnswer);
        Assert.Equal(before, LibraryFiles());

        chat.Close();
        using var reopened = MeetingChatStore.OpenPrivate(_persistence.Database);
        Assert.Empty(reopened.Sessions());
        using var saved = new MeetingChatStore(_persistence.Database);
        Assert.Equal("A saved question", Assert.Single(saved.Sessions()).Title);
    }

    [Fact]
    public void AnEditedMeetingIsReadAgainAndADeletedOneTakesItsAnswerAlong()
    {
        using var chat = MeetingChatStore.OpenPrivate(_persistence.Database);
        var turn = Answer(chat);

        _persistence.Meetings.SetTranscript(_meeting, MeetingTranscriptKind.Edited, "We ship on Monday.");
        Assert.Contains("Monday", Assert.Single(chat.Retrieve("ship", MeetingChatScope.All).Passages, passage => passage.Kind == MeetingChatSourceKind.Transcript).Excerpt);
        var other = Meeting("Budget", "The budget is forty.");
        Assert.Contains(chat.Retrieve("budget", MeetingChatScope.All).Passages, passage => passage.MeetingId == other);

        Assert.True(_persistence.Meetings.Delete(_meeting));
        var scrubbed = Assert.Single(chat.Turns(turn.SessionId));
        Assert.Equal(MeetingChatTurnState.SourceDeleted, scrubbed.State);
        Assert.Null(scrubbed.OriginalAnswer);
        Assert.Empty(chat.Retrieve("Monday", MeetingChatScope.All).Passages);
    }

    [Fact]
    public async Task SavedHistoryAndMcpAreRefused()
    {
        using var store = MeetingChatStore.OpenPrivate(_persistence.Database);
        var session = store.CreateSession(MeetingChatScopePolicy.Empty, "New chat", allowsRequestedMeetingDiscovery: true);
        Assert.False(store.PermitsLibrary(session.Id));

        var chat = new MeetingChatCoordinator(store, () => new Replies());
        chat.ComposerMcp = new MeetingChatMcpSelection("notes", Guid.NewGuid());
        await chat.SendAsync("Look it up");
        Assert.Contains("Privacy", chat.ErrorMessage);
        Assert.Empty(chat.Turns);
    }

    [Fact]
    public void AnAnswerThatFinishesAfterPrivacyEndsIsNotSaved()
    {
        var store = MeetingChatStore.OpenPrivate(_persistence.Database);
        var turn = Answer(store);
        store.Dispose();

        Assert.Throws<ObjectDisposedException>(() => store.SaveDraft(turn.Id, "late"));
        using var saved = new MeetingChatStore(_persistence.Database);
        Assert.Null(saved.CurrentTurn(turn.Id));
    }
}
