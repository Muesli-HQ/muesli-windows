using System.Text.Json.Nodes;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Chat;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Tests;

// What the app sends back to a provider of the provider's own settings calls. Payloads go through the real parsers and
// the real request builders of every native wire; no request leaves the test.
public sealed class ChatSettingsReplayTests : IDisposable
{
    private const string Secret = "sk-PRIVATEKEY0123456789";
    private const string Final = """{"status":"conversation","markdown":"Checked."}""";
    private const string Withheld = ChatSettingsReplay.Withheld;

    private readonly MuesliPersistenceStore _persistence = MuesliPersistenceStore.OpenInMemory();
    private readonly List<ChatSettingsCall> _ran = [];
    private readonly List<string> _results = [];
    private readonly List<string> _shown = [];
    private MuesliSettings _settings = new() { OllamaModel = "qwen3:8b", LmStudioModel = "qa-local" };
    private int _saves;

    public void Dispose() => _persistence.Dispose();

    private ChatSettingsCatalog Catalog() => new(() => _settings, settings => { _saves++; _settings = settings; }, new ChatSettingsHost
    {
        Confirm = (_, _) => throw new InvalidOperationException("Nothing here may be asked."), IsProviderReady = (_, _) => true, IsModelReady = _ => true
    });

    private static JsonObject Arguments(string action, string key, string? value = null) => new() { ["action"] = action, ["key"] = key, ["value"] = value };
    private static string Str(JsonNode? node) => node!.GetValue<string>();
    private static List<JsonObject> Of(JsonArray items, string kind) => items.OfType<JsonObject>().Where(item => MeetingNativeToolTransport.Str(item["type"]) == kind).ToList();

    /// <summary>One model step: what it calls and what it says around that.</summary>
    private sealed record Step(params (string Id, string Name, JsonObject Arguments)[] Calls)
    {
        public string Text { get; init; } = "";
        public string? Reasoning { get; init; }
    }

    private sealed class Wire(string wire, params Step[] steps) : IMeetingTextGenerator
    {
        private int _next;
        public List<JsonArray> Items { get; } = [];
        /// <summary>The request bodies as they would be posted.</summary>
        public List<JsonObject> Bodies { get; } = [];
        public List<string> Notes { get; } = [];
        public int? ChatContextTokens { get; init; } = 131_072;
        private bool Responses => wire is "responses" or "stream";
        private bool IsOllama => wire.StartsWith("ollama", StringComparison.Ordinal);
        public string Provider => Responses ? "chatgpt" : IsOllama ? "ollama" : "lmstudio";
        public string Model => "qa-local";
        public bool SupportsNativeTools => true;

        public Task<string> GenerateAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken)
        {
            Assert.StartsWith("Write a short working note", request.System);
            Notes.Add(request.User);
            return Task.FromResult("Looked at settings.");
        }

        public Task<MeetingNativeToolResponse> GenerateNativeAsync(MeetingNativeToolRequest request, CancellationToken cancellationToken)
        {
            Items.Add((JsonArray)request.InputItems.DeepClone());
            // Throws when a result lost its call, a call lost its result or their order changed.
            Bodies.Add(Responses ? MeetingNativeToolTransport.RequestBody(request, Model, stream: wire == "stream")
                : LocalChatToolTransport.Body(request, new MuesliSettings { MeetingSummaryProvider = Provider }, new LocalChatCapabilities(IsOllama, true, null)));
            var step = request.AllowTools && _next < steps.Length ? steps[_next++] : new Step { Text = Final };
            return Task.FromResult(Responses ? Response(step) : Local(step));
        }

        private MeetingNativeToolResponse Response(Step step)
        {
            var output = new JsonArray();
            if (step.Calls.Length > 0)
                output.Add(new JsonObject
                {
                    ["type"] = "reasoning", ["id"] = $"rs_{_next}", ["encrypted_content"] = $"opaque-{_next}",
                    ["summary"] = step.Reasoning is { } summary ? new JsonArray(new JsonObject { ["type"] = "summary_text", ["text"] = summary }) : new JsonArray()
                });
            if (step.Text.Length > 0)
                output.Add(new JsonObject { ["type"] = "message", ["id"] = $"msg_{_next}", ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = step.Text }) });
            foreach (var (id, name, arguments) in step.Calls)
                output.Add(new JsonObject { ["type"] = "function_call", ["id"] = "fc_" + id, ["call_id"] = id, ["name"] = name, ["arguments"] = arguments.ToJsonString(), ["status"] = "completed" });
            if (wire == "responses") return MeetingNativeToolTransport.ParseResponse(new JsonObject { ["status"] = "completed", ["output"] = output }.ToJsonString());
            var stream = new MeetingNativeResponseAccumulator();
            for (var index = 0; index < output.Count; index++)
                Assert.Null(stream.Apply(new JsonObject { ["type"] = "response.output_item.done", ["output_index"] = index, ["item"] = output[index]!.DeepClone() }));
            return stream.Apply(new JsonObject { ["type"] = "response.completed", ["response"] = new JsonObject { ["id"] = "r" } })!;
        }

        private MeetingNativeToolResponse Local(Step step)
        {
            var message = new JsonObject { ["role"] = "assistant", ["content"] = step.Text };
            if (step.Reasoning is { } reasoning) message[IsOllama ? "thinking" : "reasoning_content"] = reasoning;
            if (step.Calls.Length > 0)
                message["tool_calls"] = new JsonArray(step.Calls.Select(call => (JsonNode)new JsonObject
                {
                    ["type"] = "function", ["id"] = call.Id,
                    ["function"] = new JsonObject { ["name"] = call.Name, ["arguments"] = wire == "ollama" ? call.Arguments.DeepClone() : call.Arguments.ToJsonString() }
                }).ToArray());
            return LocalChatToolTransport.Parse(IsOllama ? new JsonObject { ["done"] = true, ["message"] = message }
                : new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["finish_reason"] = step.Calls.Length > 0 ? "tool_calls" : "stop", ["message"] = message }) }, IsOllama);
        }
    }

    private async Task<string> AskAsync(IMeetingTextGenerator provider, bool steerable = false, string question = "Find my preference")
    {
        var store = new MeetingChatStore(_persistence.Database);
        var catalog = Catalog();
        var engine = new MeetingChatEngine(store, new MeetingChatServices
        {
            Settings = async (call, token) =>
            {
                _ran.Add(call);
                _results.Add(await catalog.ExecuteAsync(call, token));
                return _results[^1];
            }
        });
        var session = store.CreateSession(MeetingChatScopePolicy.Empty, "Chat", allowsRequestedMeetingDiscovery: true);
        var turn = store.BeginTurn(session.Id, question, MeetingChatScopePolicy.Empty, "test", "test", Guid.NewGuid(), skillRecentMeetingScope: MeetingChatScope.All);
        await engine.AnswerAsync(turn, provider, isDraft: false, new MeetingChatProgress { ToolStarted = (title, detail, _) => _shown.Add($"{title}: {detail}") },
            steerable ? new ChatTurnControl(turn.AttemptId!.Value) : null);
        return store.Turns(session.Id).Single().OriginalAnswer!;
    }

    public static TheoryData<string> Wires => ["responses", "stream", "ollama", "ollama-string", "openAI"];

    [Theory]
    [MemberData(nameof(Wires))]
    public async Task ASearchRunsAsAskedAndIsNotSentBack(string wire)
    {
        const string query = "microphone " + Secret;
        var provider = new Wire(wire, new Step(("qa-id-101", ChatSettingsCall.Name, Arguments("list", query))), new Step(("qa-id-102", ChatSettingsCall.Name, Arguments("get", "theme"))));
        Assert.Equal("Checked.", await AskAsync(provider));

        // The local search used the original words, once, and its real result reached the model.
        Assert.Equal([new ChatSettingsCall(ChatSettingsAction.List, query), new ChatSettingsCall(ChatSettingsAction.Get, "theme")], _ran);
        Assert.Contains("dictation_microphone", _results[0]);
        Assert.Equal(3, provider.Bodies.Count);
        Assert.All(provider.Bodies, body => Assert.DoesNotContain("PRIVATE", body.ToJsonString()));
        Assert.Equal(["Find settings: settings search", "Inspect setting: theme"], _shown);
        Assert.Equal(0, _saves);

        // Everything the protocol needs is still there, in order.
        var last = provider.Items[^1];
        Assert.Equal(["qa-id-101", "qa-id-102"], Of(last, "function_call_output").Select(item => Str(item["call_id"])));
        Assert.Equal(_results, Of(last, "function_call_output").Select(item => Str(item["output"])));
        List<JsonNode> arguments;
        if (wire is "responses" or "stream")
        {
            Assert.Equal(["", "reasoning", "function_call", "function_call_output", "reasoning", "function_call", "function_call_output"], last.Select(item => MeetingNativeToolTransport.Str(item!["type"]) ?? ""));
            Assert.Equal(["opaque-1", "opaque-2"], Of(last, "reasoning").Select(item => Str(item["encrypted_content"])));
            var calls = Of(last, "function_call");
            Assert.Equal([("fc_qa-id-101", "qa-id-101", "completed"), ("fc_qa-id-102", "qa-id-102", "completed")], calls.Select(call => (Str(call["id"]), Str(call["call_id"]), Str(call["status"]))));
            arguments = calls.Select(call => JsonNode.Parse(Str(call["arguments"]))!).ToList();
        }
        else
        {
            var functions = Of(last, "local_chat_assistant").Select(item => item["message"]!["tool_calls"]![0]!["function"]!).ToList();
            Assert.All(functions, function => Assert.Equal(ChatSettingsCall.Name, Str(function["name"])));
            // Ollama takes an object and the compatible servers take text, as before.
            arguments = functions.Select(function => wire == "openAI" ? JsonNode.Parse(Str(function["arguments"]))! : Assert.IsType<JsonObject>(function["arguments"])).ToList();
        }
        Assert.Equal([Arguments("list", Withheld).ToJsonString(), Arguments("get", "theme").ToJsonString()], arguments.Select(item => item.ToJsonString()));
    }

    [Theory]
    [MemberData(nameof(Wires))]
    public async Task ABatchKeepsItsOrderItsPairsAndOtherToolsCalls(string wire)
    {
        var other = new JsonObject { ["query"] = "Ada  Lovelace \"x\"", ["n"] = 1.50 };
        var provider = new Wire(wire, new Step(("a", "another_tool", other), ("b", ChatSettingsCall.Name, Arguments("list", Secret)), ("c", ChatSettingsCall.Name, Arguments("set", "PRIVATE Person", Secret)),
            ("d", ChatSettingsCall.Name, new JsonObject { ["action"] = "list", ["key"] = Secret, [Secret] = 1 })));
        await AskAsync(provider);
        Assert.DoesNotContain("PRIVATE", provider.Bodies[1].ToJsonString());
        Assert.Equal(["a", "b", "c", "d"], Of(provider.Items[1], "function_call_output").Select(item => Str(item["call_id"])));
        Assert.Equal(2, _ran.Count);
        var functions = wire is "responses" or "stream" ? Of(provider.Items[1], "function_call")
            : Assert.Single(Of(provider.Items[1], "local_chat_assistant"))["message"]!["tool_calls"]!.AsArray().Select(call => call!["function"]!.AsObject()).ToList();
        Assert.Equal(["another_tool", ChatSettingsCall.Name, ChatSettingsCall.Name, ChatSettingsCall.Name], functions.Select(function => Str(function["name"])));
        Assert.Equal(other.ToJsonString(), functions[0]["arguments"] is JsonObject given ? given.ToJsonString() : Str(functions[0]["arguments"]));
    }

    [Theory]
    [MemberData(nameof(Wires))]
    public async Task WhatTheModelSaysAroundTheCallDoesNotSendItBackEither(string wire)
    {
        var provider = new Wire(wire,
            new Step(("a", ChatSettingsCall.Name, Arguments("list", "Augusta-Lovelace " + Secret))) { Text = $"Looking for '{Secret.ToLowerInvariant()}'.", Reasoning = "They gave me augusta-lovelace. Search for it." },
            // It may still think of it in a later step, which has another call.
            new Step(("b", ChatSettingsCall.Name, Arguments("get", "theme"))) { Reasoning = $"{Secret} was not a setting." });
        Assert.Equal("Checked.", await AskAsync(provider));
        Assert.Equal(2, _ran.Count);
        Assert.Equal("Augusta-Lovelace " + Secret, _ran[0].Key);
        Assert.All(provider.Bodies, body =>
        {
            Assert.DoesNotContain("PRIVATEKEY", body.ToJsonString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Lovelace", body.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        });
        var last = provider.Items[^1].ToJsonString(MeetingNativeToolTransport.Wire);
        if (wire is "responses" or "stream")
        {
            // Reasoning belongs to its encrypted original and is not edited, so none of that step is sent again. Its results are.
            Assert.All(provider.Items[^1], item => Assert.Null(item!["type"]));
            var texts = provider.Items[^1].Select(item => Str(item!["content"]![0]!["text"])).ToList();
            Assert.Equal(3, texts.Count);
            Assert.Equal($"Quoted result of your earlier tool call: muesli_settings Find settings: settings search\n{_results[0]}", texts[1]);
            Assert.Equal($"Quoted result of your earlier tool call: muesli_settings Inspect setting: theme\n{_results[1]}", texts[2]);
            return;
        }
        Assert.Contains($"Looking for '{Withheld}'.", last);
        Assert.Contains($"They gave me {Withheld}. Search for it.", last);
        Assert.Contains($"{Withheld} was not a setting.", last);
        Assert.Equal(["a", "b"], Of(provider.Items[^1], "function_call_output").Select(item => Str(item["call_id"])));
    }

    [Fact]
    public async Task OrdinaryWordsOfTheRequestLeaveReasoningAsItIs()
    {
        var provider = new Wire("responses", new Step(("a", ChatSettingsCall.Name, Arguments("list", "lavender backdrop"))) { Reasoning = "They want a lavender backdrop." });
        await AskAsync(provider, question: "Use a lavender backdrop");
        // The question says it in every request, so taking it out of the reasoning would protect nothing.
        Assert.Contains("They want a lavender backdrop.", provider.Items[1].ToJsonString());
        Assert.Equal(Arguments("list", Withheld).ToJsonString(MeetingNativeToolTransport.Wire), Str(Assert.Single(Of(provider.Items[1], "function_call"))["arguments"]));
    }

    [Theory]
    [InlineData("responses")]
    [InlineData("ollama")]
    public async Task AWorkingNoteKeepsQuotedResultsAndNotTheSearch(string wire)
    {
        var steps = ChatSettingsCatalog.Ids.Take(8).Select((id, index) => new Step(($"c{index}", ChatSettingsCall.Name, Arguments("get", id))) { Reasoning = "Not " + Secret })
            .Prepend(new Step(("first", ChatSettingsCall.Name, Arguments("list", "microphone " + Secret))) { Reasoning = "Try " + Secret }).ToArray();
        var provider = new Wire(wire, steps) { ChatContextTokens = 16_384 };
        await AskAsync(provider, steerable: true);
        Assert.NotEmpty(provider.Notes);
        Assert.Contains(provider.Notes, note => note.Contains("dictation_microphone", StringComparison.Ordinal));
        Assert.All(provider.Notes, note => Assert.DoesNotContain("PRIVATE", note));
        Assert.All(provider.Bodies, body => Assert.DoesNotContain("PRIVATE", body.ToJsonString()));
    }

    [Theory]
    [InlineData("""{"action":"list","key":"KEY","value":null}""", """{"action":"list","key":"[not repeated]","value":null}""")]
    [InlineData("""{"action":"list","key":"sk-\u0050RIVATEKEY0123456789","value":null}""", """{"action":"list","key":"[not repeated]","value":null}""")]
    [InlineData("""{"action":"list","key":" all ","value":null}""", """{"action":"list","key":"all","value":null}""")]
    [InlineData("""{"action":"set","key":"meetingSummaryProvider","value":"KEY"}""", """{"action":"set","key":"KNOWN","value":"[not repeated]"}""")]
    [InlineData("""{"action":"set","key":"mute_meeting_detection_KEY","value":"true"}""", """{"action":"set","key":"muted_meeting_apps","value":"[not repeated]"}""")]
    [InlineData("""{"action":"KEY","key":{"a":"KEY"},"value":["KEY"]}""", """{"action":"list","key":"[not repeated]","value":"[not repeated]"}""")]
    [InlineData("""{"action":"get","key":"theme","value":null,"KEY":"KEY"}""", """{"action":"get","key":"theme","value":null}""")]
    [InlineData("""{"key":"a","key":"KEY"}""", """{"action":"list","key":"[not repeated]","value":null}""")]
    [InlineData("list KEY", """{"action":"list","key":"[not repeated]","value":null}""")]
    [InlineData("", """{"action":"list","key":"[not repeated]","value":null}""")]
    public void OnlyWhatTheAppWouldSayItselfIsKept(string arguments, string expected)
    {
        var given = new JsonObject { ["type"] = "function_call", ["call_id"] = "x", ["name"] = ChatSettingsCall.Name, ["arguments"] = arguments.Replace("KEY\"", Secret + "\"").Replace("list KEY", "list " + Secret) };
        var before = given.ToJsonString();
        var kept = Assert.Single(new ChatSettingsReplay("").Redact([given])!);
        Assert.Equal(expected.Replace("KNOWN", ChatSettingsCatalog.Id("meetingSummaryProvider") ?? Withheld), Str(kept["arguments"]));
        // The provider's own output, from which the call is run, is not touched.
        Assert.Equal(before, given.ToJsonString());
    }

    [Fact]
    public async Task TheReplacementIsNeverAValueWorthSaving()
    {
        // A model copies what it sees in its own history.
        var before = _settings;
        foreach (var id in ChatSettingsCatalog.Ids)
        {
            var result = await Catalog().ExecuteAsync(new(ChatSettingsAction.Set, id, Withheld));
            Assert.DoesNotContain("\"outcome\":\"changed\"", result);
        }
        Assert.Equal(0, _saves);
        Assert.Same(before, _settings);
    }

    private sealed class TextOnly(params string[] replies) : IMeetingTextGenerator
    {
        public List<string> Prompts { get; } = [];
        public string Provider => "ollama";
        public string Model => "qa-local";
        public Task<string> GenerateAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken)
        {
            Prompts.Add(request.System + request.User);
            return Task.FromResult(Prompts.Count <= replies.Length ? replies[Prompts.Count - 1] : Final);
        }
    }

    [Theory]
    [InlineData("""{"tool":"muesli_settings","action":"list","key":"sk-PRIVATEKEY0123456789","value":null}""", 1)]
    [InlineData("""{"tool":"muesli_settings","action":"list","key":"sk-PRIVATEKEY0123456789"}""", 0)]
    [InlineData("""{"tool":"muesli_settings","action":"set","key":"theme","value":null,"note":"sk-PRIVATEKEY0123456789"}""", 0)]
    public async Task TheTextProtocolDoesNotSendItBack(string reply, int runs)
    {
        var provider = new TextOnly(reply);
        Assert.Equal("Checked.", await AskAsync(provider));
        Assert.Equal(runs, _ran.Count);
        Assert.All(_ran, call => Assert.Equal(Secret, call.Key));
        Assert.Equal(2, provider.Prompts.Count);
        Assert.DoesNotContain("PRIVATE", provider.Prompts[1]);
    }
}
