using Muesli.Windows.Services.Chat;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Tests;

// Ported from macOS MeetingChatNavigationTests, MeetingChatReviewTests and MeetingChatPresentationTests
// (e4a58e1): coordinator ownership rules and the presentation helpers behind the Chat screen.
public sealed class MeetingChatCoordinatorTests : IDisposable
{
    private sealed class Replies(params string[] replies) : IMeetingTextGenerator
    {
        private readonly Queue<string> _replies = new(replies);
        public TaskCompletionSource? Gate { get; init; }
        public string Provider => "openai";
        public string Model => "test-model";

        public async Task<string?> GenerateTitleAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken) => await GenerateAsync(request, cancellationToken);

        public async Task<string> GenerateAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken)
        {
            if (Gate is not null) await Gate.Task.WaitAsync(cancellationToken);
            return _replies.Count > 0 ? _replies.Dequeue() : """{"title":"Launch timing"}""";
        }
    }

    private readonly MuesliPersistenceStore _persistence = MuesliPersistenceStore.OpenInMemory();

    public void Dispose() => _persistence.Dispose();

    private string Meeting(string title, string transcript)
    {
        var id = Guid.NewGuid().ToString();
        var at = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        _persistence.Meetings.Upsert(new MeetingRecord { Id = id, Title = title, CreatedAtUtc = at, UpdatedAtUtc = at });
        _persistence.Meetings.SetTranscript(id, MeetingTranscriptKind.Raw, transcript);
        return id;
    }

    private MeetingChatCoordinator Coordinator(IMeetingTextGenerator generator) =>
        new(new MeetingChatStore(_persistence.Database), () => generator);

    [Fact]
    public async Task FirstSendRegistersChatClearsComposerAndGeneratesTitle()
    {
        var id = Meeting("Launch", "Launch Friday");
        var coordinator = Coordinator(new Replies("""{"status":"answered","markdown":"Friday [[S1]]"}"""));
        coordinator.PrepareContextualDraft(new MeetingChatScope(MeetingChatSelection.Meetings([id])));
        coordinator.ComposerDraft = "When is launch?";
        await coordinator.SendAsync(coordinator.ComposerDraft);
        await coordinator.WaitForIdleAsync();
        // The title is written after the answer, in the background.
        for (var tries = 0; tries < 200 && coordinator.SelectedSession?.Title != "Launch timing"; tries++)
        {
            await Task.Delay(25);
            coordinator.Reload();
        }

        var session = Assert.Single(coordinator.Sessions);
        Assert.Equal(session.Id, coordinator.SelectedSessionId);
        Assert.Equal("", coordinator.ComposerDraft);
        Assert.False(coordinator.IsBusy);
        var turn = Assert.Single(coordinator.Turns);
        Assert.Equal(MeetingChatTurnState.Completed, turn.State);
        Assert.Equal("OpenAI API", turn.Provider);
        Assert.Equal("Launch timing", coordinator.SelectedSession!.Title);
    }

    [Fact]
    public async Task AnEditedFileCanBeAttachedAgainInTheSameChat()
    {
        var folder = Directory.CreateTempSubdirectory("muesli-chat-tests-").FullName;
        try
        {
            // No title is written after such an answer. Writing one checks the files too, and would hide a missing check.
            const string reply = """{"status":"insufficient_evidence","markdown":"Not found."}""";
            var path = Path.Combine(folder, "plan.txt");
            File.WriteAllText(path, "The budget is 10.");
            var coordinator = Coordinator(new Replies(reply, reply));
            await coordinator.AttachFilesAsync([path]);
            await coordinator.SendAsync("What is the budget?");
            await coordinator.WaitForIdleAsync();
            Assert.Equal(MeetingChatTurnState.Completed, Assert.Single(coordinator.Turns).State);

            File.WriteAllText(path, "The budget is 12,000.");
            await coordinator.AttachFilesAsync([path]);
            await coordinator.SendAsync("And now?");
            await coordinator.WaitForIdleAsync();
            coordinator.Reload();
            await coordinator.WaitForIdleAsync();
            var turns = new MeetingChatStore(_persistence.Database).Turns(coordinator.SelectedSessionId!.Value);
            Assert.Equal([MeetingChatTurnState.SourceDeleted, MeetingChatTurnState.Completed], turns.Select(turn => turn.State));
            // The new question depends only on the version it was sent with.
            Assert.Equal(turns[1].FileAttachments!.Single().Id, Assert.Single(turns[1].FileDependencies!).Id);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task AFailedAnswerIsLoggedAsAReasonWithoutAnyText()
    {
        var log = new List<string>();
        var replies = new Replies("private reply", "private reply", "private reply", "private reply");
        var coordinator = new MeetingChatCoordinator(new MeetingChatStore(_persistence.Database), () => replies, services: new MeetingChatServices { Log = log.Add });
        await coordinator.SendAsync("A private question");
        await coordinator.WaitForIdleAsync();
        Assert.Equal(MeetingChatTurnState.Failed, Assert.Single(coordinator.Turns).State);
        Assert.Equal("Chat answer failed. provider=openai reason=InvalidFormat", Assert.Single(log));
    }

    // Differs from macOS, which retries any failed turn and so puts the new answer before ones written without it.
    [Fact]
    public async Task AFailedQuestionCanBeRetriedOnlyUntilALaterOneIsAnswered()
    {
        const string invalid = "not an answer", answered = """{"status":"conversation","markdown":"Done."}""";
        var coordinator = Coordinator(new Replies(invalid, invalid, invalid, invalid));
        await coordinator.SendAsync("First");
        await coordinator.WaitForIdleAsync();
        var failed = Assert.Single(coordinator.Turns);
        Assert.Equal(MeetingChatTurnState.Failed, failed.State);
        Assert.True(coordinator.CanRetry(failed));

        var next = Coordinator(new Replies(answered));
        next.Reload();
        next.SelectChat(failed.SessionId);
        for (var tries = 0; tries < 200 && next.Turns.Count == 0; tries++) await Task.Delay(25);
        await next.SendAsync("Second");
        await next.WaitForIdleAsync();
        Assert.Equal([MeetingChatTurnState.Failed, MeetingChatTurnState.Completed], next.Turns.Select(turn => turn.State));
        Assert.False(next.CanRetry(next.Turns[0]));
        await next.RetryAsync(failed.Id);
        await next.WaitForIdleAsync();
        Assert.False(next.IsBusy);
        Assert.Equal(MeetingChatTurnState.Failed, next.Turns[0].State);
        Assert.Null(new MeetingChatStore(_persistence.Database).RestartTurn(failed.Id, "p", "m"));
    }

    // Differs from macOS, which refuses both: chat never needs a meeting.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatAnswersWithoutAnyMeeting(bool selectionEmptiedByTheUser)
    {
        var coordinator = Coordinator(new Replies("""{"status":"conversation","markdown":"Paris."}"""));
        if (selectionEmptiedByTheUser) coordinator.StartDraft(new MeetingChatScope(MeetingChatSelection.Meetings([])));
        coordinator.ComposerDraft = "What is the capital of France?";
        await coordinator.SendAsync(coordinator.ComposerDraft);
        await coordinator.WaitForIdleAsync();
        Assert.Null(coordinator.ErrorMessage);
        var turn = Assert.Single(coordinator.Turns);
        Assert.Equal(MeetingChatTurnState.Completed, turn.State);
        Assert.Equal("Paris.", turn.OriginalAnswer);
        Assert.Empty(turn.Citations);
    }

    [Fact]
    public async Task NarrowingAGeneralChatAndEmptyingItDoesNotReopenSavedHistory()
    {
        var id = Meeting("Launch", "Launch Friday");
        var coordinator = Coordinator(new Replies());
        Assert.True(coordinator.IsGeneralChat);
        Assert.Equal(MeetingChatScope.All, coordinator.LookupScope);
        await coordinator.AddMeetingToScopeAsync(id);
        await coordinator.RemoveMeetingFromScopeAsync(id);
        Assert.False(coordinator.IsGeneralChat);
        Assert.Equal(MeetingChatScopePolicy.Empty, coordinator.LookupScope);
    }

    [Fact]
    public async Task RemovingTheMeetingAPageSuggestedDoesNotOpenSavedHistory()
    {
        var id = Meeting("Launch", "Launch Friday");
        var coordinator = Coordinator(new Replies("""{"status":"conversation","markdown":"Paris."}"""));
        coordinator.PrepareContextualDraft(new MeetingChatScope(MeetingChatSelection.Meetings([id])));
        Assert.True(await coordinator.RemoveMeetingFromScopeAsync(id));
        Assert.False(coordinator.IsGeneralChat);
        Assert.Equal(MeetingChatScopePolicy.Empty, coordinator.LookupScope);

        coordinator.ComposerDraft = "What is the capital of France?";
        await coordinator.SendAsync(coordinator.ComposerDraft);
        await coordinator.WaitForIdleAsync();
        Assert.Equal(MeetingChatTurnState.Completed, Assert.Single(coordinator.Turns).State);
        Assert.False(coordinator.IsGeneralChat);
        Assert.False(new MeetingChatStore(_persistence.Database).PermitsLibrary(coordinator.SelectedSessionId!.Value));

        coordinator.StartDraft();
        Assert.True(coordinator.IsGeneralChat);
    }

    [Fact]
    public async Task AttachingClearsDatesAndRemovingTheLastMeetingKeepsAnEmptyScope()
    {
        var id = Meeting("Launch", "Launch Friday");
        var coordinator = Coordinator(new Replies());
        coordinator.StartDraft(MeetingChatScope.All with { StartDate = DateTimeOffset.UtcNow.AddDays(-1) });
        coordinator.ComposerDraft = "keep me";
        Assert.True(await coordinator.AddMeetingToScopeAsync(id));
        Assert.Equal([id], coordinator.Scope.Selection.Ids);
        Assert.Null(coordinator.Scope.StartDate);
        Assert.Equal("keep me", coordinator.ComposerDraft);
        Assert.Equal(id, coordinator.SelectedSession!.AnchorMeetingId);

        Assert.True(await coordinator.RemoveMeetingFromScopeAsync(id));
        Assert.Equal(MeetingChatSelectionKind.Meetings, coordinator.Scope.Selection.Kind);
        Assert.Empty(coordinator.Scope.Selection.Ids);
    }

    [Fact]
    public async Task MeetingEntryResumesOnlyAnchoredChatsThatStillIncludeTheMeeting()
    {
        var id = Meeting("Launch", "Launch Friday");
        var coordinator = Coordinator(new Replies());
        coordinator.StartDraft();
        await coordinator.SetScopeAsync(MeetingChatScope.All);
        Assert.True(coordinator.EnterMeetingChat(id));
        Assert.Null(coordinator.SelectedSessionId);
        Assert.Equal([id], coordinator.Scope.Selection.Ids);

        await coordinator.SetScopeAsync(new MeetingChatScope(MeetingChatSelection.Meetings([id])));
        var anchored = coordinator.SelectedSessionId;
        Assert.NotNull(anchored);
        coordinator.ShowIndex();
        Assert.True(coordinator.EnterMeetingChat(id));
        Assert.Equal(anchored, coordinator.SelectedSessionId);
    }

    [Fact]
    public async Task PreparingAMeetingDraftNeverRetargetsAConversationOrTypedDraft()
    {
        var id = Meeting("Launch", "Launch Friday");
        var coordinator = Coordinator(new Replies());
        var page = new MeetingChatScope(MeetingChatSelection.Meetings([id]));
        coordinator.PrepareContextualDraft(page);
        Assert.Equal(page, coordinator.Scope);
        coordinator.PrepareContextualDraft(MeetingChatScopePolicy.Empty);
        Assert.True(coordinator.IsGeneralChat);

        coordinator.ComposerDraft = "typed";
        coordinator.PrepareContextualDraft(page);
        Assert.True(coordinator.IsGeneralChat);

        coordinator.ComposerDraft = "";
        await coordinator.SetScopeAsync(MeetingChatScope.All);
        coordinator.PrepareContextualDraft(page);
        Assert.Equal(MeetingChatSelectionKind.All, coordinator.Scope.Selection.Kind);
    }

    [Fact]
    public async Task StopMarksTheTurnStoppedAndNothingIsPublished()
    {
        Meeting("Launch", "Launch Friday");
        var gate = new TaskCompletionSource();
        var coordinator = Coordinator(new Replies("""{"status":"answered","markdown":"Friday [[S1]]"}""") { Gate = gate });
        await coordinator.SendAsync("launch?");
        Assert.True(coordinator.IsBusy);
        coordinator.Stop();
        Assert.False(coordinator.IsBusy);
        gate.SetResult();
        await coordinator.WaitForIdleAsync();
        await Task.Delay(50);
        coordinator.Reload();
        var turn = Assert.Single(coordinator.Turns);
        Assert.Equal(MeetingChatTurnState.Stopped, turn.State);
        Assert.Null(turn.OriginalAnswer);
    }

    [Fact]
    public async Task AStoppedAnswerStaysStoppedWhenHistoryIsReadBeforeTheStopIsSaved()
    {
        var coordinator = Coordinator(new Replies("unused") { Gate = new TaskCompletionSource() });
        await coordinator.SendAsync("launch?");
        var turnId = Assert.Single(coordinator.Turns).Id;
        var store = new MeetingChatStore(_persistence.Database);
        // The snapshot holds the database, so the stop cannot be saved until it ends.
        var (saved, shown) = _persistence.Database.ReadSnapshot(() =>
        {
            coordinator.Stop();
            coordinator.Reload();
            return (store.CurrentTurn(turnId)!, Assert.Single(coordinator.Turns));
        });
        Assert.True(saved.IsPending);
        Assert.Equal(MeetingChatTurnState.Stopped, shown.State);
        // Idle includes the save.
        await coordinator.WaitForIdleAsync();
        Assert.Equal(MeetingChatTurnState.Stopped, store.CurrentTurn(turnId)!.State);
    }

    [Theory]
    [InlineData("stopped")]
    [InlineData("failed")]
    [InlineData("restarted")]
    public async Task GuidanceSurvivesAnAnswerThatDoesNotFinishAndIsUsedByTryAgain(string ending)
    {
        var gate = new TaskCompletionSource();
        var coordinator = Coordinator(new Replies("bad", "bad", "bad", "bad") { Gate = gate });
        await coordinator.SendAsync("Plan my week");
        for (var tries = 0; tries < 200 && coordinator.SelectedSessionId is null; tries++) await Task.Delay(25);
        coordinator.ComposerDraft = "Keep Friday free";
        Assert.True(await coordinator.SteerAsync(coordinator.ComposerDraft));
        Assert.Equal("", coordinator.ComposerDraft);
        var store = new MeetingChatStore(_persistence.Database);
        if (ending == "stopped") coordinator.Stop();
        // What the next launch does to an answer that was in flight.
        if (ending == "restarted") store.InterruptPendingTurns();
        gate.SetResult();
        await coordinator.WaitForIdleAsync();

        var next = Coordinator(new Replies("""{"status":"conversation","markdown":"Done."}"""));
        next.Reload();
        next.SelectChat(coordinator.SelectedSessionId!.Value);
        for (var tries = 0; tries < 200 && next.Turns.Count == 0; tries++) await Task.Delay(25);
        var turn = Assert.Single(next.Turns);
        Assert.NotEqual(MeetingChatTurnState.Completed, turn.State);
        Assert.Equal(["Keep Friday free"], turn.SteeringMessages);
        await next.RetryAsync(turn.Id);
        await next.WaitForIdleAsync();
        turn = Assert.Single(next.Turns);
        Assert.Equal(MeetingChatTurnState.Completed, turn.State);
        Assert.Equal(["Keep Friday free"], turn.SteeringMessages);
        // Guidance belongs to one attempt, and a finished answer keeps what it was written with.
        store.SaveSteering(turn.Id, turn.AttemptId!.Value, ["Too late"]);
        Assert.Equal(["Keep Friday free"], store.CurrentTurn(turn.Id)!.SteeringMessages);
    }

    [Theory]
    [InlineData(2026, 3, 10, -5, -4)]
    [InlineData(2026, 11, 3, -4, -5)]
    public void WeeklyRecapCoversSevenLocalDaysAcrossAClockChange(int year, int month, int day, int startOffset, int endOffset)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var today = new DateTime(year, month, day);
        var now = new DateTimeOffset(today.AddHours(15), zone.GetUtcOffset(today.AddHours(15)));
        var scope = MeetingChatQuickAction.WeeklyRecap.Prepare(MeetingChatScope.All, now, null, zone).Scope;
        Assert.Equal(new DateTimeOffset(today.AddDays(-6), TimeSpan.FromHours(startOffset)), scope.StartDate);
        Assert.Equal(new DateTimeOffset(today.AddDays(1), TimeSpan.FromHours(endOffset)), scope.EndDateExclusive);
    }

    [Fact]
    public void WeeklyRecapIntersectsTheFilterAndNeverWidensIt()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
        var now = new DateTimeOffset(2026, 10, 31, 15, 0, 0, TimeSpan.FromHours(5.5));
        var recap = MeetingChatQuickAction.WeeklyRecap.Prepare(MeetingChatScope.All, now, null, zone);
        Assert.Equal(new DateTimeOffset(2026, 10, 25, 0, 0, 0, now.Offset), recap.Scope.StartDate);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 0, 0, 0, now.Offset), recap.Scope.EndDateExclusive);

        var old = MeetingChatScope.All with { StartDate = now.AddDays(-30), EndDateExclusive = now.AddDays(-20) };
        var empty = MeetingChatQuickAction.WeeklyRecap.Prepare(old, now, null, zone);
        Assert.Equal(empty.Scope.StartDate, empty.Scope.EndDateExclusive);
        Assert.StartsWith("The selected date range does not overlap", empty.Text);

        Assert.True(MeetingChatQuickAction.MyNextSteps.Prepare(MeetingChatScope.All, now, " ").NeedsParticipantName);
        Assert.Contains("assigned to Asha,", MeetingChatQuickAction.MyNextSteps.Prepare(MeetingChatScope.All, now, "Asha").Text);
        Assert.True(MeetingChatQuickAction.DraftFollowUp.Prepare(MeetingChatScope.All, now, null).IsDraft);
    }

    [Fact]
    public void MentionsAreCaretAwareAndRemoveExactlyTheirText()
    {
        var mention = MeetingChatMentionQuery.Find("ask @lau", 8);
        Assert.Equal(new MeetingChatMentionQuery(4, 4, "lau"), mention);
        Assert.Equal("ask ", mention!.RemovingFrom("ask @lau"));
        Assert.Null(MeetingChatMentionQuery.Find("mail@x", 6));
        Assert.Null(MeetingChatMentionQuery.Find("@a\nb", 4));
        Assert.Null(MeetingChatMentionQuery.Find("@abc", 4, 1));
        Assert.Equal("ask @other", mention.RemovingFrom("ask @other"));
    }

    [Theory]
    [InlineData("**Use** this:\n```python\nresult = 2 ** 3\n```\nor `src/**/*.cs`.", "Use this:\n```python\nresult = 2 ** 3\n```\nor `src/**/*.cs`.")]
    [InlineData("**One** and **two**, but 2 ** 3 is **eight**.", "One and two, but 2 ** 3 is eight.")]
    public void CopyingAnAnswerRemovesBoldButNotCode(string answer, string copied) =>
        Assert.Equal(copied, MeetingChatExport.ClipboardText(new MeetingChatTurn
        {
            Id = Guid.NewGuid(), SessionId = Guid.NewGuid(), Ordinal = 0, Question = "How?", Scope = MeetingChatScope.All,
            State = MeetingChatTurnState.Completed, OriginalAnswer = answer, Provider = "OpenAI", Model = "m"
        }));

    [Fact]
    public void ExportsRenumberCitationsAndGroupSourcesByMeeting()
    {
        MeetingChatCitation Cite(string key, string meeting) => new(key, meeting, "Launch", DateTimeOffset.UnixEpoch,
            MeetingChatSourceKind.Transcript, "line one\nline two", new(0, 1), "00:00:05", "r1");
        var turn = new MeetingChatTurn
        {
            Id = Guid.NewGuid(), SessionId = Guid.NewGuid(), Ordinal = 0, Question = "When?", Scope = MeetingChatScope.All,
            State = MeetingChatTurnState.Completed, OriginalAnswer = "**Friday** [[S4]] then [[S7]]", Provider = "OpenAI", Model = "m",
            Citations = [Cite("S4", "a"), Cite("S7", "a")], Coverage = new(3, 1, true)
        };
        Assert.Equal("Friday [1] then [2]", MeetingChatExport.ClipboardText(turn));
        var session = new MeetingChatSession { Id = turn.SessionId, Title = "Launch chat", Scope = MeetingChatScope.All, CreatedAt = default, UpdatedAt = default };
        var markdown = MeetingChatExport.Markdown(turn, session, useEditedDraft: false);
        Assert.Contains("    line two", markdown);
        Assert.Contains("Partial recap. Evidence from 1 of 3 eligible saved meetings.", markdown);
        var group = Assert.Single(MeetingChatSourceGroup.Grouped(turn.Citations));
        Assert.Equal([1, 2], group.Passages.Select(item => item.Number));
        Assert.Equal("1 meeting · 2 passages", MeetingChatSourceGroup.Label(turn.Citations));
    }

    [Fact]
    public void WaitingPhrasesRotateOnlyDuringProviderWaits()
    {
        Assert.Equal("Searching meetings", MeetingChatWaitingStatus.Label("Searching meetings", TimeSpan.FromSeconds(30)));
        Assert.Equal("Thinking…", MeetingChatWaitingStatus.Label("Writing answer", TimeSpan.FromSeconds(1), ["Thinking", "Next"]));
        Assert.Equal("Next…", MeetingChatWaitingStatus.Label("Writing answer", TimeSpan.FromSeconds(6), ["Thinking", "Next"]));
    }

    [Fact]
    public void DocumentTargetsFindMovedPassagesAndTheirTranscriptBubble()
    {
        var citation = new MeetingChatCitation("S1", "m", "Launch", DateTimeOffset.UnixEpoch, MeetingChatSourceKind.Transcript,
            "Friday works", new(9, 12), null, "r1");
        var target = new MeetingChatDocumentTarget(citation, Guid.NewGuid());
        Assert.True(target.ShowsTranscript);
        Assert.Equal(new MeetingChatTextRange(9, 12), target.Locate("You: hi\n\nFriday works"));
        Assert.Equal(new MeetingChatTextRange(17, 12), target.Locate("Others: moved on\nFriday works"));
        Assert.Null(target.Locate("nothing here"));
        var transcript = "You: hi\n\nOthers: ok\r\nYou: Friday works";
        Assert.Equal(0, MeetingChatDocumentTarget.TranscriptMessageIndex(transcript, new(2, 1)));
        Assert.Equal(1, MeetingChatDocumentTarget.TranscriptMessageIndex(transcript, new(9, 1)));
        Assert.Equal(2, MeetingChatDocumentTarget.TranscriptMessageIndex(transcript, new(25, 3)));
        Assert.Null(MeetingChatDocumentTarget.TranscriptMessageIndex(transcript, new(99, 1)));
    }
}
