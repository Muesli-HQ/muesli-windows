using System.Text;
using System.Text.Json.Nodes;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Chat;
using Muesli.Windows.Services.Mcp;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Tests;

// Ported from the MCP cases of macOS MeetingChatClientTests and MeetingChatNativeBudgetTests (e4a58e1): what chat
// may do with a connection, on both answer paths. The server is the test host in a real process.
public sealed class MeetingChatMcpTests : IDisposable
{
    /// <summary>One scripted model for both paths: function calling, or the JSON protocol in plain text.</summary>
    private sealed class Model(bool native, params (string? Tool, string Body)[] replies) : IMeetingTextGenerator
    {
        private readonly Queue<(string? Tool, string Body)> _replies = new(replies);
        public List<string> Requests { get; } = [];
        public List<IReadOnlyList<string>?> Statuses { get; } = [];
        public Action<int>? BeforeReply { get; init; }

        /// <summary>Answers from the request instead of the script: its text, and whether a tool may be called.</summary>
        public Func<string, bool, (string? Tool, string Body)>? Reply { get; init; }
        public string Provider => native ? "chatgpt" : "openai";
        string IMeetingTextGenerator.Model => "test";
        public bool SupportsNativeTools => native;
        public Task<string?> GenerateTitleAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        private (string? Tool, string Body) Next(string request, bool toolsAllowed)
        {
            Requests.Add(request);
            BeforeReply?.Invoke(Requests.Count);
            return Reply?.Invoke(request, toolsAllowed) ?? _replies.Dequeue();
        }

        public Task<string> GenerateAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken)
        {
            var (tool, body) = Next(request.System + request.User, !request.System.Contains("Retrieval tools are unavailable"));
            if (tool is null) return Task.FromResult(body);
            var call = (JsonObject)JsonNode.Parse(body)!;
            call["tool"] = tool;
            return Task.FromResult(call.ToJsonString());
        }

        public Task<MeetingNativeToolResponse> GenerateNativeAsync(MeetingNativeToolRequest request, CancellationToken cancellationToken)
        {
            Statuses.Add(request.AllowedAnswerStatuses);
            var (tool, body) = Next(request.Base.System + request.InputItems.ToJsonString(MeetingNativeToolTransport.Wire) + request.Tools.ToJsonString(MeetingNativeToolTransport.Wire), request.AllowTools);
            if (tool is null) return Task.FromResult(new MeetingNativeToolResponse([], [], body));
            var id = "call-" + Requests.Count;
            var output = new JsonArray(new JsonObject { ["type"] = "function_call", ["name"] = tool, ["call_id"] = id, ["arguments"] = body });
            return Task.FromResult(new MeetingNativeToolResponse(output, [new MeetingNativeToolCall(id, tool, body)], ""));
        }
    }

    private readonly string _profile = Directory.CreateTempSubdirectory("muesli-mcp-chat-").FullName;
    private readonly MuesliPersistenceStore _persistence = MuesliPersistenceStore.OpenInMemory();
    private readonly McpConnectionStore _store;
    private readonly McpConnections _connections;
    private McpConnection _connection;

    public MeetingChatMcpTests()
    {
        _store = new McpConnectionStore(_profile, new InMemorySecretStore());
        _connections = new McpConnections(_store, new McpProcessLauncher());
        _connection = _store.Add(McpServerDefinition.Parse(new JsonObject
        {
            ["name"] = "notes", ["transport"] = new JsonObject { ["type"] = "stdio", ["command"] = McpToolSessionTests.Host, ["args"] = new JsonArray("--mcp", "normal") }
        }.ToJsonString()));
        _connection = _store.SetTools(_connection, [Tool("echo"), Tool("size"), Tool("error")]);
    }

    public void Dispose()
    {
        _persistence.Dispose();
        Directory.Delete(_profile, recursive: true);
    }

    private static McpToolInfo Tool(string name) => new(name, $"The {name} tool.", """{"type":"object","title":"schema-marker"}""");
    private static (string?, string) Call(string name, string arguments) => ("call_mcp_tool", new JsonObject { ["name"] = name, ["arguments_json"] = arguments }.ToJsonString());
    private static (string?, string) Final(string status, string markdown = "Done.") => (null, new JsonObject { ["status"] = status, ["markdown"] = markdown }.ToJsonString());

    private async Task<(MeetingChatTurn Turn, MeetingChatCoordinator Chat)> Ask(Model model, bool select = true, MeetingChatScope? scope = null)
    {
        var chat = new MeetingChatCoordinator(new MeetingChatStore(_persistence.Database), () => model, services: new MeetingChatServices { Mcp = _connections });
        if (scope is not null) chat.StartDraft(scope);
        if (select) chat.ComposerMcp = new MeetingChatMcpSelection(_connection.Name, _connection.Revision);
        await chat.SendAsync("What does the plan say?");
        await chat.WaitForIdleAsync();
        return (Assert.Single(chat.Turns), chat);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAnswerFromAConnectionShowsExactlyWhatWasSentWhere(bool native)
    {
        var model = new Model(native, ("describe_mcp_tool", """{"name":"echo"}"""), Call("echo", """{"title":"Plan"}"""), Final("external", "Plan, from echo on notes."));
        var (turn, chat) = await Ask(model);
        Assert.Equal((MeetingChatTurnState.Completed, "Plan, from echo on notes."), (turn.State, turn.OriginalAnswer));
        // The schema is sent only once the model asks for it.
        Assert.Equal([false, true, true], model.Requests.Select(request => request.Contains("schema-marker")));
        Assert.Contains("Plan", model.Requests[2]);
        Assert.Equal(["Inspect tool · notes · echo", "notes · echo"], chat.Activities.Select(activity => activity.Title));
        Assert.Contains("Nothing was sent", chat.Activities[0].Detail);
        Assert.EndsWith("""{"title":"Plan"}""", chat.Activities[1].Detail);
        Assert.Contains(_connection.Destination, chat.Activities[1].Detail);
        Assert.Equal("16 bytes returned", chat.Activities[1].Output);
        // Permission was for this one message.
        Assert.Null(chat.ComposerMcp);
        if (native) Assert.Equal([false, false, true], model.Statuses.Select(statuses => statuses!.Contains("external")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutAChoiceNoConnectionIsOfferedOrReachable(bool native)
    {
        var call = Call("echo", "{}");
        var model = new Model(native, call, call, call, call, call, call);
        var (turn, chat) = await Ask(model, select: false);
        Assert.Equal(MeetingChatTurnState.Failed, turn.State);
        Assert.Empty(chat.Activities);
        Assert.DoesNotContain("call_mcp_tool", model.Requests[0]);
    }

    [Theory]
    [InlineData(true, "hidden", "{}")]
    [InlineData(false, "hidden", "{}")]
    public async Task AToolTheUserDidNotAllowIsNeverCalled(bool native, string tool, string arguments)
    {
        var call = Call(tool, arguments);
        var (turn, chat) = await Ask(new Model(native, call, call, call, call, call, call));
        Assert.Equal(MeetingChatTurnState.Failed, turn.State);
        Assert.Empty(chat.Activities);
    }

    [Fact]
    public void ToolRequestsMustHaveExactlyTheirFieldsAndFitTheLimit()
    {
        Assert.Equal(new MeetingChatToolCall.Mcp("a", null), MeetingChatClient.ParseToolCall("""{"tool":"describe_mcp_tool","name":"a"}"""));
        Assert.Equal(new MeetingChatToolCall.Mcp("a", "{}"), MeetingChatClient.ParseToolCall("""{"tool":"call_mcp_tool","name":"a","arguments_json":"{}"}"""));
        foreach (var refused in new[]
        {
            """{"tool":"describe_mcp_tool","name":"a","arguments_json":"{}"}""", """{"tool":"describe_mcp_tool"}""", """{"tool":"call_mcp_tool","name":"a"}""",
            """{"tool":"call_mcp_tool","name":"a","arguments_json":{}}""", """{"tool":"call_mcp_tool","name":"a","arguments_json":"{}","server":"b"}""",
            """{"tool":"call_mcp_tool","name":"a","arguments_json":"LONG"}""".Replace("LONG", new string('a', 4_097))
        }) Assert.Throws<MeetingChatHarnessException>(() => MeetingChatClient.ParseToolCall(refused));
    }

    // External status says the answer came from outside. It needs a result to have come from there.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExternalStatusNeedsAResultThatSucceeded(bool native)
    {
        var model = new Model(native, Call("error", "{}"), Final("external"), Final("external"), Final("external"), Final("external"), Final("external"));
        var (turn, chat) = await Ask(model);
        Assert.Equal(MeetingChatTurnState.Failed, turn.State);
        Assert.Contains("MCP tool error: The MCP tool returned an error.", model.Requests[1]);
        Assert.DoesNotContain("private detail", model.Requests[1]);
        Assert.Equal("The MCP tool returned an error.", chat.Activities[0].Output);
        var none = new MeetingChatEvidence(MeetingChatScopePolicy.Empty, [], [], new MeetingChatCoverage(0, 0, false), new MeetingChatRetrievalMetrics());
        Assert.Throws<MeetingChatHarnessException>(() => MeetingChatClient.ValidateResponse(Final("external", "See [[S1]]").Item2, none, detailedErrors: true, hasExternalEvidence: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithdrawingAccessWhileAnsweringEndsTheAnswer(bool native)
    {
        var model = new Model(native, Call("echo", """{"n":1}"""), Call("echo", """{"n":2}"""), Final("external"))
        {
            BeforeReply = count => { if (count == 2) _store.SetEnabled(_connection, false); }
        };
        var (turn, chat) = await Ask(model);
        Assert.Equal((MeetingChatTurnState.Failed, "MCP access changed during this turn."), (turn.State, turn.Error));
        Assert.Equal(2, model.Requests.Count);
        Assert.Equal(MeetingChatActivityState.Failed, chat.Activities[1].State);
    }

    [Theory]
    [InlineData(true, 12)]
    [InlineData(false, 12)]
    [InlineData(true, 13)]
    [InlineData(false, 13)]
    public async Task AtMostTwelveCallsAreMadeForOneAnswer(bool native, int attempts)
    {
        var calls = Enumerable.Range(1, attempts).Select(n => Call("echo", $$"""{"n":{{n}}}""")).ToArray();
        var model = new Model(native, [.. calls, Final("external")]);
        var (turn, chat) = await Ask(model);
        Assert.Equal(12, chat.Activities.Count);
        if (attempts == 12) Assert.Equal(MeetingChatTurnState.Completed, turn.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManyLargeResultsNeverOverfillTheModel(bool native)
    {
        var budget = new MeetingChatContextBudget(native ? "chatgpt" : "openai", native, 64_000);
        var calls = 0;
        var model = new Model(native)
        {
            Reply = (request, toolsAllowed) => request.StartsWith("Write a short working note") ? (null, "The first part was read.")
                : toolsAllowed ? Call("size", $$"""{"bytes":24000,"n":{{++calls}}}""") : Final("insufficient_evidence")
        };
        var chat = new MeetingChatCoordinator(new MeetingChatStore(_persistence.Database), () => model, services: new MeetingChatServices { Mcp = _connections })
        {
            ComposerMcp = new MeetingChatMcpSelection(_connection.Name, _connection.Revision)
        };
        await chat.SendAsync("Read it all", contextWindowTokens: 64_000);
        await chat.WaitForIdleAsync();
        Assert.All(model.Requests, request => Assert.True(MeetingChatContextBudget.EstimateTokens(request) <= budget.MaximumInputTokens));
        Assert.Equal(MeetingChatTurnState.Completed, Assert.Single(chat.Turns).State);
        Assert.InRange(chat.Activities.Count, 2, 12);
    }

    [Fact]
    public async Task ToolDefinitionsStayWithinTheRequestLimit()
    {
        var connection = _store.SetTools(_connection, Enumerable.Range(0, 64).Select(index => Tool(index.ToString("D2") + new string('n', 124))).ToList());
        await using var mcp = _connections.Open(new(connection.Name, connection.Revision));
        var tools = new JsonArray([.. ChatLibraryCall.Definitions(library: true, meetings: true), .. new ChatSkillToolSession(null, ChatSkill.Catalog([])).Definitions, ChatSettingsCall.Definition, .. mcp.Definitions]);
        Assert.InRange(Encoding.UTF8.GetByteCount(tools.ToJsonString(MeetingNativeToolTransport.Wire)), 0, 32_768);
    }

    [Fact]
    public async Task AChoiceThatWentStaleKeepsTheQuestionUnsent()
    {
        var model = new Model(native: true, Final("general"));
        var chat = new MeetingChatCoordinator(new MeetingChatStore(_persistence.Database), () => model, services: new MeetingChatServices { Mcp = _connections });
        chat.ComposerDraft = "Ask it";
        chat.ComposerMcp = new MeetingChatMcpSelection(_connection.Name, _connection.Revision);
        _connection = _store.SetTools(_connection, [Tool("echo")]);
        await chat.SendAsync("Ask it");
        await chat.WaitForIdleAsync();
        Assert.Equal("The MCP connection changed. Select it again for this message.", chat.ErrorMessage);
        Assert.Equal(("Ask it", 0), (chat.ComposerDraft, model.Requests.Count));
        Assert.Empty(chat.Sessions);

        _connection = _store.SetEnabled(_connection, false);
        chat.ComposerMcp = new MeetingChatMcpSelection(_connection.Name, _connection.Revision);
        await chat.SendAsync("Ask it");
        Assert.Equal("Enable a tool for this connection first.", chat.ErrorMessage);
        Assert.False(chat.IsBusy);
    }

    [Fact]
    public async Task TryingAgainNeedsTheConnectionToBePickedAgain()
    {
        var model = new Model(native: true, [.. Enumerable.Repeat(((string?)null, "not an answer"), 2), Final("general"), Call("echo", "{}"), Final("external")]);
        var (turn, chat) = await Ask(model);
        Assert.Equal(MeetingChatTurnState.Failed, turn.State);
        await chat.RetryAsync(turn.Id);
        await chat.WaitForIdleAsync();
        Assert.DoesNotContain("call_mcp_tool", model.Requests[2]);

        chat.ComposerMcp = new MeetingChatMcpSelection(_connection.Name, _connection.Revision);
        await chat.RetryAsync(turn.Id);
        await chat.WaitForIdleAsync();
        Assert.Equal("notes · echo", Assert.Single(chat.Activities).Title);
        Assert.Null(chat.ComposerMcp);
    }

    [Fact]
    public async Task AChatWithoutMeetingsToReadCanStillUseAConnection()
    {
        var (turn, _) = await Ask(new Model(false, Call("echo", "{}"), Final("external")), scope: MeetingChatScopePolicy.Empty);
        Assert.Equal((MeetingChatTurnState.Completed, "Done."), (turn.State, turn.OriginalAnswer));
    }

    [Fact]
    public async Task StoppingWhileAServerWorksEndsTheAnswer()
    {
        _connection = _store.SetTools(_connection, [Tool("wait")]);
        var model = new Model(native: true, Call("wait", "{}"));
        var chat = new MeetingChatCoordinator(new MeetingChatStore(_persistence.Database), () => model, services: new MeetingChatServices { Mcp = _connections })
        {
            ComposerMcp = new MeetingChatMcpSelection(_connection.Name, _connection.Revision)
        };
        await chat.SendAsync("Wait");
        for (var tries = 0; tries < 200 && chat.Activities.Count == 0; tries++) await Task.Delay(25);
        chat.Stop();
        await chat.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((MeetingChatTurnState.Stopped, 1), (Assert.Single(chat.Turns).State, model.Requests.Count));
    }

    [Theory]
    [InlineData("Ask @notes now", "Please ask @notes now", 11)] // before the token
    [InlineData("Ask @notes now", "Ask @notes later", 4)]
    [InlineData("Ask @notes now", "Ask @note now", null)]
    [InlineData("Ask @notes now", "Ask @notesx now", null)]
    [InlineData("Ask @notes now", "Ask x@notes now", null)]
    [InlineData("Ask @notes now", "Something else", null)]
    [InlineData("Ask @notes now", "", null)]
    [InlineData("Ask @notes now", "Ask  now @notes", null)]
    public void AnInlineChoiceLastsWhileItsTokenIsUntouched(string before, string after, int? start) =>
        Assert.Equal(start, new MeetingChatMcpSelection("notes", Guid.NewGuid()) { InlineStart = 4 }.AfterEdit(before, after)?.InlineStart);

    [Fact]
    public void TypingANameNeverPicksItAndEachChatKeepsItsOwnChoice()
    {
        var chat = new MeetingChatCoordinator(new MeetingChatStore(_persistence.Database), () => new Model(true), services: new MeetingChatServices { Mcp = _connections });
        chat.ComposerDraft = "@notes";
        Assert.Null(chat.ComposerMcp);
        chat.ComposerMcp = new MeetingChatMcpSelection("notes", _connection.Revision) { InlineStart = 0 };
        chat.ComposerDraft = "@notes hello";
        Assert.NotNull(chat.ComposerMcp);
        chat.ComposerDraft = "hello";
        Assert.Null(chat.ComposerMcp);
        chat.ComposerMcp = new MeetingChatMcpSelection("notes", _connection.Revision);
        chat.StartDraft();
        Assert.Null(chat.ComposerMcp);
    }
}
