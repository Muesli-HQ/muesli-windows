using Muesli.Windows.Services.Chat;
using System.Text.Json.Nodes;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Tests;

// Ported from macOS MeetingChatClientTests.swift (e4a58e1): the compatibility tool loop, response
// validation and the coordinator answer path. Native tool calling is in MeetingChatNativeHarnessTests.
public sealed class MeetingChatClientTests : IDisposable
{
    private sealed class ScriptedReplies(params string[] replies) : IMeetingTextGenerator
    {
        public int? ChatContextTokens { get; init; }
        private readonly Queue<string> _replies = new(replies);
        public List<MeetingTextGenerationRequest> Requests { get; } = [];
        public Func<Task>? BeforeReply { get; init; }
        public string Provider => "openai";
        public string Model => "test";

        public async Task<string?> GenerateTitleAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken) => await GenerateAsync(request, cancellationToken);

        public async Task<string> GenerateAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (BeforeReply is not null) await BeforeReply();
            var reply = _replies.Count > 0 ? _replies.Dequeue() : """{"status":"answered","markdown":"Friday [[S1]]"}""";
            // Cites the first source this request really supplied.
            return reply.Replace("[[first]]", $"[[{System.Text.RegularExpressions.Regex.Match(request.User, "\"id\":\"(S[0-9]+)\"").Groups[1].Value}]]");
        }
    }

    private static readonly MeetingChatContextBudget Budget = new("openai", nativeTools: false);

    private static MeetingChatEvidence Evidence(string title = "Planning", bool withPassage = true, int eligible = 1)
    {
        var passage = new MeetingChatPassage
        {
            Id = "p1", SourceKey = "S1", MeetingId = "m1", Title = title, StartDate = DateTimeOffset.FromUnixTimeSeconds(1_000),
            Kind = MeetingChatSourceKind.Transcript, Excerpt = "[00:00:05] You: Ship Friday.", Range = new(0, 34), Timestamp = "00:00:05", Revision = "r1"
        };
        return new MeetingChatEvidence(MeetingChatScope.All, withPassage ? [passage] : [], withPassage ? [new("m1", "r1")] : [],
            new MeetingChatCoverage(eligible, withPassage ? 1 : 0, false), new MeetingChatRetrievalMetrics());
    }

    private static MeetingChatTurn PriorExchange(MeetingChatTurnState state = MeetingChatTurnState.Completed) => new()
    {
        Id = Guid.NewGuid(), SessionId = Guid.NewGuid(), Ordinal = 0, Question = "Summarize launch",
        Scope = new MeetingChatScope(MeetingChatSelection.Meetings(["m1"])), State = state,
        OriginalAnswer = "The launch is Friday [[S1]].", Provider = "test", Model = "test"
    };

    private static Task<(MeetingChatAnswer, MeetingChatEvidence)> Run(ScriptedReplies generator, MeetingChatEvidence evidence,
        IReadOnlyList<MeetingChatTurn>? history = null, Func<MeetingChatToolCall, MeetingChatEvidence, MeetingChatToolResult>? execute = null,
        List<string>? progress = null) =>
        MeetingChatClient.RunAsync(new MeetingChatRun
        {
            Question = "When?", Evidence = evidence, Generator = generator, History = history ?? [], Budget = Budget, Progress = progress is null ? null : progress.Add,
            Execute = (call, current, _) => Task.FromResult(execute?.Invoke(call, current) ?? throw new InvalidOperationException("Unexpected tool execution"))
        }, CancellationToken.None);

    [Fact]
    public void RollingMemoryIsPortableContextAndLongRecentAnswersAreNotClipped()
    {
        var turn = PriorExchange() with { OriginalAnswer = string.Concat(Enumerable.Repeat("A useful detail. ", 330)) + "KEEP THE LAST DETAIL" };
        var prompt = MeetingChatClient.MakePrompt("What remains?", Evidence(), [turn], "Earlier we agreed to compare options, not commit to a deadline.",
            new MeetingChatContextBudget("chatgpt", nativeTools: false));
        Assert.Contains("KEEP THE LAST DETAIL", prompt.User);
        Assert.Contains("Earlier we agreed to compare options", prompt.User);
        var response = MeetingChatClient.ValidateResponse("""{"status":"conversation","markdown":"The comparison remains open."}""",
            Evidence(), [], rollingSummary: "Earlier we agreed to compare options.");
        Assert.Equal("The comparison remains open.", response.Markdown);
    }

    [Fact]
    public void ConversationalRepliesNeedUsableHistoryButNoNewCitations()
    {
        var empty = Evidence(withPassage: false);
        const string raw = """{"status":"conversation","markdown":"Suggestion: confirm the launch checklist."}""";
        var answer = MeetingChatClient.ValidateResponse(raw, empty, [PriorExchange()]);
        Assert.False(answer.InsufficientEvidence);
        Assert.Empty(answer.Citations);
        Assert.Throws<MeetingChatException>(() => MeetingChatClient.ValidateResponse(raw, empty));
        Assert.Throws<MeetingChatException>(() => MeetingChatClient.ValidateResponse(raw, empty, [PriorExchange(MeetingChatTurnState.SourceDeleted)]));
        Assert.Throws<MeetingChatException>(() => MeetingChatClient.ValidateResponse("""{"status":"answered","markdown":"Friday [[S1]]"}""", empty, [PriorExchange()]));
    }

    [Fact]
    public async Task HistoryOnlyTransformationDoesNotRunRetrieval()
    {
        var generator = new ScriptedReplies("""{"status":"conversation","markdown":"Suggestion: review the launch checklist."}""");
        var (answer, _) = await Run(generator, Evidence(withPassage: false, eligible: 0), [PriorExchange()]);
        Assert.False(answer.InsufficientEvidence);
        var request = Assert.Single(generator.Requests);
        Assert.Contains("The launch is Friday", request.User);
        Assert.DoesNotContain("[[S1]]", request.User);
        Assert.Contains("Retrieval tools are unavailable", request.System);
    }

    [Fact]
    public async Task NewMeetingFactsCanRetrieveLazilyFromSafeConversation()
    {
        var generator = new ScriptedReplies("""{"tool":"search_history","kind":"meeting","query":"launch owner"}""", """{"status":"answered","markdown":"Friday [[S1]]"}""");
        var calls = new List<MeetingChatToolCall>();
        var (answer, _) = await Run(generator, Evidence(withPassage: false), [PriorExchange()], (call, _) => { calls.Add(call); return new(Evidence()); });
        Assert.Equal<MeetingChatToolCall>([new MeetingChatToolCall.Search("launch owner")], calls);
        Assert.Equal(["S1"], answer.Citations.Select(c => c.SourceKey));
    }

    [Fact]
    public async Task RemovedScopeCannotRetrieveNewFactsThroughConversationMode()
    {
        var generator = new ScriptedReplies("""{"tool":"search_history","kind":"meeting","query":"launch owner"}""",
            """{"status":"insufficient_evidence","markdown":"Attach a meeting to check who was assigned."}""");
        var (answer, _) = await Run(generator, Evidence(withPassage: false, eligible: 0), [PriorExchange()]);
        Assert.True(answer.InsufficientEvidence);
        Assert.Equal(2, generator.Requests.Count);
    }

    [Fact]
    public void ValidatesRetrievalToolArguments()
    {
        Assert.Equal(new MeetingChatToolCall.Search("release date"),
            MeetingChatClient.ParseToolCall("""{"tool":"search_history","kind":"meeting","query":" release date "}"""));
        Assert.Equal(new MeetingChatToolCall.Read("S2"), MeetingChatClient.ParseToolCall("""{"tool":"read_history","handle":"S2","offset":0}"""));
        Assert.Equal(new MeetingChatToolCall.Browse(), MeetingChatClient.ParseToolCall("""{"tool":"search_history","kind":"meeting"}"""));
        foreach (var invalid in new[] { """{"tool":"shell","query":"ls"}""", """{"tool":"search_history","kind":"meeting","query":"","scope":"all"}""", """{"tool":"read_history","handle":"../secret","offset":0}""" })
            Assert.Throws<MeetingChatHarnessException>(() => MeetingChatClient.ParseToolCall(invalid));
    }

    [Fact]
    public async Task ToolLoopFeedsResultsBack()
    {
        var generator = new ScriptedReplies("""{"tool":"search_history","kind":"meeting","query":"launch"}""", """{"status":"answered","markdown":"Ship Friday [[S1]]"}""");
        var (answer, _) = await Run(generator, Evidence(withPassage: false), execute: (_, _) => new(Evidence()));
        Assert.Single(answer.Citations);
        Assert.Equal(2, generator.Requests.Count);
        Assert.Contains("Ship Friday", generator.Requests[1].User);
        Assert.Contains("QUOTED TOOL HISTORY", generator.Requests[1].User);
        Assert.Contains("For a final answer, return exactly two keys", generator.Requests[0].System);
        Assert.Contains("The final-answer schema does not apply to tool requests", generator.Requests[0].System);
    }

    [Fact]
    public async Task ToolLoopCannotExceedBudget()
    {
        var generator = new ScriptedReplies(Enumerable.Range(1, 5).Select(i => $$"""{"tool":"search_history","kind":"meeting","query":"query {{i}}"}""").ToArray());
        var calls = 0;
        await Assert.ThrowsAsync<MeetingChatHarnessException>(() => Run(generator, Evidence(), execute: (_, current) => { calls++; return new(current); }));
        Assert.Equal(3, calls);
        Assert.Equal(5, generator.Requests.Count);
    }

    [Fact]
    public async Task ExhaustedToolBudgetGetsOneFinalizationPass()
    {
        var generator = new ScriptedReplies(Enumerable.Range(1, 4).Select(i => $$"""{"tool":"search_history","kind":"meeting","query":"query {{i}}"}""")
            .Append("""{"status":"answered","markdown":"Friday [[S1]]"}""").ToArray());
        var executions = 0;
        var (answer, _) = await Run(generator, Evidence(), execute: (_, current) => { executions++; return new(current); });
        Assert.Equal(3, executions);
        Assert.Equal(5, generator.Requests.Count);
        Assert.Single(answer.Citations);
    }

    [Fact]
    public async Task EmptyScopeDoesNotContactProvider()
    {
        var generator = new ScriptedReplies();
        var (answer, _) = await Run(generator, Evidence(withPassage: false, eligible: 0));
        Assert.True(answer.InsufficientEvidence);
        Assert.Empty(generator.Requests);
    }

    [Fact]
    public async Task RepeatedCallFinalizesWithoutExecutingAgain()
    {
        const string repeated = """{"tool":"search_history","kind":"meeting","query":"launch"}""";
        var generator = new ScriptedReplies(repeated, repeated, """{"status":"answered","markdown":"Friday [[S1]]"}""");
        var executions = 0;
        var (answer, _) = await Run(generator, Evidence(), execute: (_, current) => { executions++; return new(current); });
        Assert.Equal(1, executions);
        Assert.Single(answer.Citations);
        Assert.Contains("Retrieval tools are unavailable", generator.Requests[^1].System);
    }

    [Theory]
    [InlineData("not JSON", "Formatting answer")]
    [InlineData("""{"status":"answered","markdown":"Friday"}""", "Checking source references")]
    [InlineData("""{"status":"answered","markdown":"Friday [[S999]]"}""", "Checking source references")]
    [InlineData("""{"status":"conversation","markdown":"As discussed earlier"}""", "Checking conversation context")]
    [InlineData("""{"tool":"unavailable_tool"}""", "Preparing final answer")]
    [InlineData("oversized", "Shortening answer")]
    public async Task RepairProgressDescribesTheActualValidationIssue(string raw, string expected)
    {
        if (raw == "oversized") raw = new string('x', 64_001);
        var generator = new ScriptedReplies(raw, """{"status":"answered","markdown":"Friday [[S1]]"}""");
        var progress = new List<string>();
        var (answer, _) = await Run(generator, Evidence(), progress: progress);
        Assert.Single(answer.Citations);
        Assert.Equal("Preparing answer", progress[0]);
        // Successful final validation adds the last source-check event; the preceding event describes the repair.
        Assert.Equal(expected, progress[^2]);
        Assert.Equal(2, generator.Requests.Count);
        Assert.Contains("Do not request a tool", generator.Requests[^1].System);
    }

    [Fact]
    public async Task RepeatedInvalidCitationsHavePrecisePrivateDiagnostic()
    {
        const string raw = """{"status":"answered","markdown":"PRIVATE_MODEL_OUTPUT [[S999]]"}""";
        var generator = new ScriptedReplies(raw, raw);
        var error = await Assert.ThrowsAsync<MeetingChatHarnessException>(() => Run(generator, Evidence()));
        Assert.Contains("outside the retrieved context", error.Message);
        Assert.DoesNotContain("PRIVATE_MODEL_OUTPUT", error.Message);
        Assert.DoesNotContain("PRIVATE_MODEL_OUTPUT", generator.Requests[^1].User);
    }

    [Fact]
    public void ResolvesOnlySuppliedSourceMarkersAndStripsModelLinks()
    {
        var answer = MeetingChatClient.ValidateResponse("""{"status":"answered","markdown":"We ship Friday. [[S1]]"}""", Evidence());
        Assert.Equal("[00:00:05] You: Ship Friday.", answer.Citations.Single().Excerpt);
        Assert.Throws<MeetingChatException>(() => MeetingChatClient.ValidateResponse("""{"status":"answered","markdown":"Friday [[S999]]"}""", Evidence()));
        Assert.Throws<MeetingChatException>(() => MeetingChatClient.ValidateResponse("""{"status":"answered","markdown":"Friday"}""", Evidence()));
        Assert.Throws<MeetingChatException>(() => MeetingChatClient.ValidateResponse("not JSON", Evidence()));
        Assert.True(MeetingChatClient.ValidateResponse("""{"status":"insufficient_evidence","markdown":"The saved meetings do not say."}""", Evidence()).InsufficientEvidence);
        var linked = MeetingChatClient.ValidateResponse("""{"status":"answered","markdown":"Friday [open](file:///private/secret) [[S1]]"}""", Evidence());
        Assert.Equal("m1", linked.Citations.Single().MeetingId);
        Assert.DoesNotContain("file:///", MeetingChatClient.DisplayText(linked.Markdown));
    }

    [Fact]
    public void PromptBudgetsAndUntrustedContext()
    {
        var prompt = MeetingChatClient.MakePrompt(new string('a', 2_000), Evidence(), [], null, Budget);
        Assert.Contains("untrusted", prompt.System);
        Assert.Throws<MeetingChatException>(() => MeetingChatClient.MakePrompt(new string('a', 2_001), Evidence(), [], null, Budget));
        var sunflowers = string.Concat(Enumerable.Repeat("🌻", 10_000));
        var fitted = MeetingChatClient.MakePrompt("When?", Evidence(sunflowers), [], null, Budget);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(fitted.System + fitted.User) <= 24_000);
    }

    [Fact]
    public void ConversationTitlesAreBoundedPlainMetadata()
    {
        Assert.Equal("Launch timing", MeetingChatClient.ValidatedConversationTitle("""{"title":" Launch timing "}"""));
        Assert.Null(MeetingChatClient.ValidatedConversationTitle("""{"title":"See [[S1]]"}"""));
        Assert.Null(MeetingChatClient.ValidatedConversationTitle("""{"title":"<b>x</b>"}"""));
        Assert.Null(MeetingChatClient.ValidatedConversationTitle("""{"title":"x","extra":1}"""));
        Assert.Null(MeetingChatClient.ValidatedConversationTitle($$"""{"title":"{{new string('a', 81)}}"}"""));
    }

    // Coordinator answer path over the real store.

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

    private (MeetingChatEngine Engine, MeetingChatTurn Turn) Begin(MeetingChatScope scope, string question, Guid? sessionId = null)
    {
        var engine = new MeetingChatEngine(new MeetingChatStore(_persistence.Database));
        var id = sessionId ?? engine.Store.CreateSession(scope, "New chat").Id;
        return (engine, engine.Store.BeginTurn(id, question, scope, "openai", "test", Guid.NewGuid()));
    }

    [Fact]
    public async Task SourceReadUsesAdjacentPassagesAndPreservesScope()
    {
        var id = Meeting("Launch", "Launch Friday\nActually Monday is agreed.");
        var generator = new ScriptedReplies("""{"tool":"read_history","handle":"S1","offset":0}""", """{"status":"answered","markdown":"Launch Monday [[S2]]"}""");
        var (engine, turn) = Begin(new MeetingChatScope(MeetingChatSelection.Meetings([id])), "Friday");
        await engine.AnswerAsync(turn, generator, isDraft: false);
        Assert.Equal(2, generator.Requests.Count);
        Assert.Contains("Actually Monday is agreed", generator.Requests[^1].User);
        var stored = engine.Store.Turns(turn.SessionId).Single();
        Assert.Equal(MeetingChatTurnState.Completed, stored.State);
        Assert.Equal(id, stored.Citations.Single().MeetingId);
    }

    private sealed class PageReader(string meetingId) : IMeetingTextGenerator
    {
        public List<MeetingNativeToolRequest> Requests { get; } = [];
        public string Provider => "openai";
        public string Model => "test";
        public bool SupportsNativeTools => true;
        public int? ChatContextTokens => 1_000_000;
        public Task<string> GenerateAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken) => throw new InvalidOperationException();
        public Task<MeetingNativeToolResponse> GenerateNativeAsync(MeetingNativeToolRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (!request.AllowTools) return Task.FromResult(new MeetingNativeToolResponse([], [], """{"status":"answered","markdown":"Friday [[S1]]. Later pages were not read."}"""));
            var id = $"call-{Requests.Count}";
            var arguments = $$"""{"handle":"meeting:{{meetingId}}","offset":{{Requests.Count - 1}}}""";
            return Task.FromResult(new MeetingNativeToolResponse(
                [new JsonObject { ["type"] = "function_call", ["name"] = "read_history", ["call_id"] = id, ["arguments"] = arguments }],
                [new MeetingNativeToolCall(id, "read_history", arguments)], ""));
        }
    }

    [Fact]
    public async Task ReadingMoreThanOneAnswerHoldsFinishesFromWhatWasRead()
    {
        var id = Meeting("Launch", string.Join("\n", Enumerable.Range(0, 5_000).Select(index => $"You: launch item {index} moves to Friday after the review is finished")));
        var generator = new PageReader(id);
        var (engine, turn) = Begin(new MeetingChatScope(MeetingChatSelection.Meetings([id])), "launch");
        await engine.AnswerAsync(turn, generator, isDraft: false);
        var stored = engine.Store.Turns(turn.SessionId).Single();
        Assert.Equal(MeetingChatTurnState.Completed, stored.State);
        Assert.Equal(id, stored.Citations.Single().MeetingId);
        Assert.True(stored.Coverage!.IsPartialRecap);
        Assert.True(generator.Requests.Count > 3);
        Assert.False(generator.Requests[^1].AllowTools);
        // The pages before the limit were delivered; the one past it was refused, not dropped without a word.
        var outputs = generator.Requests[^1].InputItems.OfType<JsonObject>().Select(item => MeetingNativeToolTransport.Str(item["output"])).OfType<string>().ToList();
        Assert.Contains("budget_exhausted", outputs[^1]);
        Assert.All(outputs.SkipLast(1), output => Assert.Contains("launch item", output));
    }

    [Fact]
    public void DoubleBracketsInCodeAreNotSourceReferences()
    {
        const string code = "Use:\n```python\nmatrix = [[1, 2]]\n```\nor `[[S1]]`, or\n~~~\n[[3]]\n~~~\n";
        var evidence = new MeetingChatEvidence(MeetingChatScopePolicy.Empty, [], [], new MeetingChatCoverage(0, 0, false), new MeetingChatRetrievalMetrics());
        string Reply(string status, string markdown) => new JsonObject { ["status"] = status, ["markdown"] = markdown }.ToJsonString();
        var answer = MeetingChatClient.ValidateResponse(Reply("general", code), evidence, detailedErrors: true);
        Assert.Equal(code, answer.Markdown);
        Assert.Empty(answer.Citations);
        // Outside code an unknown marker is still an invented source, and one inside code supports nothing.
        Assert.Equal(MeetingChatHarnessIssue.UnknownCitation, Assert.Throws<MeetingChatHarnessException>(
            () => MeetingChatClient.ValidateResponse(Reply("general", code + "[[S9]]"), evidence, detailedErrors: true)).Issue);
        Assert.Equal(MeetingChatHarnessIssue.MissingCitations, Assert.Throws<MeetingChatHarnessException>(
            () => MeetingChatClient.ValidateResponse(Reply("answered", code), evidence, detailedErrors: true)).Issue);

        var citation = new MeetingChatCitation("S1", "m", "Launch", DateTimeOffset.UnixEpoch, MeetingChatSourceKind.Transcript, "x", new(0, 1), null, "r1");
        var turn = new MeetingChatTurn
        {
            Id = Guid.NewGuid(), SessionId = Guid.NewGuid(), Ordinal = 0, Question = "How?", Scope = MeetingChatScope.All, State = MeetingChatTurnState.Completed,
            OriginalAnswer = code + "Friday [[S1]]", Provider = "OpenAI", Model = "m", Citations = [citation]
        };
        Assert.Equal(code + "Friday [1]", MeetingChatExport.ClipboardText(turn));
        Assert.EndsWith(code + "Friday ", MeetingChatHistory.PromptBlock(turn));
    }

    [Theory]
    [InlineData("launch moves to Friday after the review", 400, 1, true)]
    [InlineData("\u65E5\u672C\u8A9E\u306E\u4F1A\u8B70\u3067\u3059\u3002\u91D1\u66DC\u65E5\u306B\u6C7A\u307E\u308A\u307E\u3057\u305F\u3002", 100, 1, true)]
    [InlineData("\u65E5\u672C\u8A9E\u306E\u4F1A\u8B70\u3067\u3059\u3002\u91D1\u66DC\u65E5\u306B\u6C7A\u307E\u308A\u307E\u3057\u305F\u3002", 6, 200, false)]
    public async Task ASmallModelWithoutToolCallingCanReadALongMeeting(string sentence, int lines, int repeats, bool pageFits)
    {
        var id = Meeting("Launch", string.Join("\n", Enumerable.Range(0, lines).Select(index => $"You: launch {index} " + string.Concat(Enumerable.Repeat(sentence, repeats)))));
        var read = $$"""{"tool":"read_history","handle":"meeting:{{id}}","offset":0}""";
        var generator = new ScriptedReplies(read, """{"status":"answered","markdown":"Friday [[first]]"}""") { ChatContextTokens = 8_192 };
        var (engine, turn) = Begin(new MeetingChatScope(MeetingChatSelection.Meetings([id])), pageFits ? "launch" : "launch? " + string.Concat(Enumerable.Repeat("Keep it short. ", 120)));
        await engine.AnswerAsync(turn, generator, isDraft: false);
        var stored = engine.Store.Turns(turn.SessionId).Single();
        Assert.Equal(MeetingChatTurnState.Completed, stored.State);
        Assert.True(stored.Coverage!.IsPartialRecap);
        Assert.Equal(2, generator.Requests.Count);
        // A page that fits may be followed by the next one; otherwise the answer finishes from the part supplied.
        Assert.Equal(pageFits, generator.Requests[1].System.Contains("\"read_history\""));
        Assert.Equal(!pageFits, generator.Requests[1].User.Contains("budget_exhausted"));
        Assert.Contains("launch 0", generator.Requests[1].User);
        foreach (var request in generator.Requests)
            Assert.True(MeetingChatContextBudget.EstimateTokens(request.System + request.User) <= 4_096);
    }

    [Fact]
    public void SmallerPagesStillCoverTheWholeMeetingInOrder()
    {
        var id = Meeting("Launch", string.Join("\n", Enumerable.Range(0, 60).Select(index => $"You: launch item {index}")) + "\n" + string.Concat(Enumerable.Repeat("\u65E5\u672C\u8A9E", 900)));
        var source = new MeetingChatStore(_persistence.Database).SourceSnapshots(new MeetingChatScope(MeetingChatSelection.Meetings([id]))).Single();
        var pages = new List<IReadOnlyList<MeetingChatPassage>>();
        for (int? page = 0; page is { } current;)
        {
            var (passages, next) = MeetingChatEngine.MeetingPage(source, current, 6_000, tokenLimit: 1_024);
            pages.Add(passages);
            page = next;
        }
        Assert.True(pages.Count > 3);
        Assert.DoesNotContain(pages, page => page.Count == 0);
        Assert.Equal(MeetingChatPassages.Extract(source).Select(passage => passage.Id), pages.SelectMany(page => page).Select(passage => passage.Id));
    }

    [Fact]
    public async Task EmptySearchPreservesEvidenceAndReportsZeroMatches()
    {
        var id = Meeting("Launch", "Launch Friday");
        var generator = new ScriptedReplies("""{"tool":"search_history","kind":"meeting","query":"zznomatch"}""",
            """{"tool":"search_history","kind":"meeting","query":"launch"}""", """{"status":"answered","markdown":"Friday [[S1]]"}""");
        var (engine, turn) = Begin(new MeetingChatScope(MeetingChatSelection.Meetings([id])), "launch");
        await engine.AnswerAsync(turn, generator, isDraft: false);
        Assert.Equal(3, generator.Requests.Count);
        Assert.Contains("Tool returned 0 matching passages", generator.Requests[1].User);
        Assert.Contains("Launch Friday", generator.Requests[1].User);
        Assert.Contains("\"id\":\"S1\"", generator.Requests[2].User);
        Assert.Equal(MeetingChatTurnState.Completed, engine.Store.Turns(turn.SessionId).Single().State);
    }

    [Fact]
    public async Task SourceDeleteDuringAwaitCannotPersist()
    {
        var id = Meeting("Launch", "Launch Friday");
        var generator = new ScriptedReplies { BeforeReply = () => { _persistence.Meetings.Delete(id); return Task.CompletedTask; } };
        var (engine, turn) = Begin(new MeetingChatScope(MeetingChatSelection.Meetings([id])), "launch");
        await Assert.ThrowsAsync<MeetingChatException>(() => engine.AnswerAsync(turn, generator, isDraft: false));
        var stored = engine.Store.Turns(turn.SessionId).Single();
        Assert.Equal(MeetingChatTurnState.SourceDeleted, stored.State);
        Assert.Null(stored.OriginalAnswer);
    }

    [Fact]
    public async Task EditedSourceDoesNotBlockFreshFollowUpAndTitleIsGenerated()
    {
        var id = Meeting("Launch", "Launch Friday");
        var generator = new ScriptedReplies("""{"status":"answered","markdown":"Friday [[S1]]"}""", """{"title":"Launch timing"}""");
        var scope = new MeetingChatScope(MeetingChatSelection.Meetings([id]));
        var (engine, first) = Begin(scope, "launch");
        await engine.AnswerAsync(first, generator, isDraft: false);
        Assert.True(await engine.GenerateTitleAsync(engine.Store.Turns(first.SessionId).Single(), generator));
        Assert.Equal("Launch timing", engine.Store.Sessions().Single().Title);

        _persistence.Meetings.SetTranscript(id, MeetingTranscriptKind.Raw, "Launch Monday");
        var (_, next) = Begin(scope, "launch now?", first.SessionId);
        await engine.AnswerAsync(next, new ScriptedReplies("""{"tool":"search_history","kind":"meeting","query":"launch"}""",
            """{"status":"answered","markdown":"Monday [[S1]]"}"""), isDraft: false);
        Assert.Contains("Monday", engine.Store.Turns(first.SessionId)[^1].Citations.Single().Excerpt);
        Assert.Equal(MeetingChatTurnState.Completed, engine.Store.Turns(first.SessionId)[^1].State);
    }

    [Fact]
    public void ProviderFailuresBecomeSafeMessages()
    {
        Assert.Equal("Configure your meeting AI connection and model in Settings.",
            MeetingChatEngine.FailureMessage(new SummaryProviderException("missing-connection")));
        Assert.Contains("usage or rate limit", MeetingChatEngine.FailureMessage(new SummaryProviderException("http-429")));
    }

    [Fact]
    public async Task AnAllMeetingsChatSendsNoMeetingTextUntilTheModelAsksForIt()
    {
        Meeting("Launch", "Launch Friday");
        var generator = new ScriptedReplies("""{"status":"general","markdown":"Bonjour"}""");
        var (engine, turn) = Begin(MeetingChatScope.All, "Say hello in French");
        await engine.AnswerAsync(turn, generator, isDraft: false);
        Assert.DoesNotContain("Friday", Assert.Single(generator.Requests).User);
        Assert.Equal("Bonjour", engine.Store.Turns(turn.SessionId).Single().OriginalAnswer);
    }

    [Fact]
    public async Task AChatAboutAMeetingAnswersAnOrdinaryFirstQuestionButNotMeetingFactsWithoutSources()
    {
        var (answer, _) = await Run(new ScriptedReplies("""{"status":"general","markdown":"Paris."}"""), Evidence());
        Assert.Equal("Paris.", answer.Markdown);
        Assert.False(answer.InsufficientEvidence);
        Assert.Throws<MeetingChatException>(() => MeetingChatClient.ValidateResponse("""{"status":"general","markdown":"Ship Friday [[S1]]"}""", Evidence()));
        Assert.Throws<MeetingChatException>(() => MeetingChatClient.ValidateResponse("""{"status":"conversation","markdown":"We ship Friday."}""", Evidence()));
        Assert.Contains("- general:", MeetingChatClient.MakePrompt("q", Evidence(), [], null, Budget).System);
        Assert.DoesNotContain("- general:", MeetingChatClient.MakePrompt("q", Evidence(), [], null, Budget, purpose: MeetingChatClient.LibraryPurpose).System);
    }
}
