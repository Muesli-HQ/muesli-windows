using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Muesli.Windows.ComputerUse;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class CuaPlannerTests
{
    private static readonly object Completed = new { type = "response.completed", response = new { output = Array.Empty<object>() } };

    [Fact]
    public async Task StreamYieldsEveryToolCallInOrder()
    {
        var sse = Sse(
            new { type = "response.output_text.delta", delta = "Opening it." },
            new { type = "response.output_item.done", item = new { type = "function_call", call_id = "c1", name = "launch_app", arguments = "{\"app_name\":\"Notepad\"}" } },
            new { type = "response.output_item.done", item = new { type = "function_call", call_id = "c2", name = "type_text", arguments = "{\"text\":\"hi\"}" } },
            new { type = "response.completed", response = new { output = new object[] { new { type = "function_call", call_id = "c1", name = "launch_app", arguments = "{}" } } } });

        var plan = await ResponsesPlanner.ParseStream(sse, default);

        Assert.Equal(new[] { "launch_app", "type_text" }, plan.Calls.Select(call => call.Name));
        Assert.Equal("c2", plan.Calls[1].CallId);
        Assert.Equal("Notepad", plan.Calls[0].String("app_name"));
        Assert.Equal("Opening it.", plan.Text);
    }

    [Fact]
    public async Task CallsOnlyInTheCompletedEventAreRead()
    {
        var sse = Sse(new { type = "response.completed", response = new { output = new object[] { new { type = "function_call", call_id = "x", name = "finish", arguments = "{\"reason\":\"ok\"}" } } } });
        var plan = await ResponsesPlanner.ParseStream(sse, default);
        Assert.Equal("finish", Assert.Single(plan.Calls).Name);
    }

    [Fact]
    public async Task TextWithoutToolCallIsARepairableError()
    {
        var sse = Sse(new { type = "response.output_text.delta", delta = "I think you should" }, Completed);
        var error = await Assert.ThrowsAsync<CuaInvalidToolCallException>(() => ResponsesPlanner.ParseStream(sse, default));
        Assert.Contains("I think you should", error.Message);
    }

    [Fact]
    public async Task StreamErrorsSurfaceTheMessage()
    {
        var sse = Sse(new { type = "response.failed", response = new { error = new { message = "usage limit reached" } } });
        var error = await Assert.ThrowsAsync<CuaPlannerException>(() => ResponsesPlanner.ParseStream(sse, default));
        Assert.Contains("usage limit reached", error.Message);
    }

    [Fact]
    public void RequestReplaysHistoryAndSendsOnlyTheLatestScreenshot()
    {
        var state = new CuaWindowState("s1", "Notepad", "Notepad", 7, "Untitled - Notepad", new CuaRect(0, 0, 800, 600),
            new CuaScreenshot("shot-1", 800, 600, new CuaRect(0, 0, 800, 600), 1, 1) { ImageDataUrl = "data:image/jpeg;base64,AAAA" },
            null, null, null, null, null,
            [new CuaElement("e1", 1, "Document", "Text editor", "focused", "", "", true, null, "", ["click", "set_value"], 1)],
            DateTimeOffset.UtcNow);
        var history = new[]
        {
            new CuaToolOutcome(1, CuaToolCall.Parse("launch_app", "{\"app_name\":\"Notepad\"}", "c1"), CuaResultStatus.Executed, "Opened Notepad."),
            new CuaToolOutcome(2, CuaToolCall.Parse("type_text", "{}"), CuaResultStatus.Failed, "Invalid tool call."),
        };

        var body = ResponsesPlanner.RequestBody(new CuaPlannerRequest("write hi", 3, 50, state, history), "gpt-test", "low");

        Assert.False(body["store"]!.GetValue<bool>());
        Assert.True(body["parallel_tool_calls"]!.GetValue<bool>());
        Assert.Null(body["max_output_tokens"]);
        Assert.Equal("low", body["reasoning"]!["effort"]!.GetValue<string>());
        var input = body["input"]!.AsArray();
        Assert.Equal(6, input.Count);
        Assert.Equal("c1", input[1]!["call_id"]!.GetValue<string>());
        Assert.Equal("c1", input[2]!["call_id"]!.GetValue<string>());
        Assert.Equal("executed: Opened Notepad.", input[2]!["output"]!.GetValue<string>());
        Assert.Equal(input[3]!["call_id"]!.GetValue<string>(), input[4]!["call_id"]!.GetValue<string>());
        var last = input[5]!["content"]!.AsArray();
        Assert.Contains("[1] Document \"Text editor\" (focused) actions=set_value", last[0]!["text"]!.GetValue<string>());
        Assert.Equal("data:image/jpeg;base64,AAAA", last[1]!["image_url"]!.GetValue<string>());
        Assert.Single(input, item => item?["content"] is JsonArray content && content.Any(part => part?["type"]?.GetValue<string>() == "input_image"));
        Assert.Equal(CuaCatalog.Tools.Count, body["tools"]!.AsArray().Count);

        var chrome = state with { AppName = "Google Chrome", WindowTitle = "Hacker News", Screenshot = null };
        var withOther = ResponsesPlanner.RequestBody(new CuaPlannerRequest("copy", 3, 50, state, history) { OtherApp = chrome }, "gpt-test", "low");
        var parts = withOther["input"]!.AsArray()[5]!["content"]!.AsArray();
        Assert.Contains("Hacker News", parts[0]!["text"]!.GetValue<string>());
        Assert.Contains("Untitled - Notepad", parts[1]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task ChatGptRequestCarriesAccountHeadersAndRetriesTransientFailures()
    {
        var handler = new FakeHandler();
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("{\"detail\":\"upstream\"}") });
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(Sse(
            new { type = "response.output_item.done", item = new { type = "function_call", call_id = "c1", name = "finish", arguments = "{\"reason\":\"ok\"}" } }, Completed)) });

        var planner = ResponsesPlanner.WithChatGpt(new HttpClient(handler), SignedIn(), appVersion: "2.0");
        var plan = await planner.PlanAsync(new CuaPlannerRequest("x", 1, 5, CuaWindowState.Empty("none"), []), default);

        Assert.Equal("finish", plan.Calls[0].Name);
        Assert.Equal(2, handler.Requests.Count);
        var request = handler.Requests[1];
        Assert.Equal("https://chatgpt.com/backend-api/codex/responses", request.RequestUri!.AbsoluteUri);
        Assert.Equal("acct-1", request.Headers.GetValues("ChatGPT-Account-Id").Single());
        Assert.Equal("muesli", request.Headers.GetValues("originator").Single());
        Assert.StartsWith("Muesli/2.0", request.Headers.UserAgent.ToString());
    }

    [Fact]
    public async Task AnAnswerThatStopsEarlyIsNeverActedOn()
    {
        var call = new { type = "response.output_item.done", item = new { type = "function_call", call_id = "c1", name = "launch_app", arguments = "{\"app_name\":\"Notepad\"}" } };
        await Assert.ThrowsAnyAsync<Exception>(() => ResponsesPlanner.ParseStream(Sse(call), default));
        var incomplete = await Assert.ThrowsAsync<CuaPlannerException>(() => ResponsesPlanner.ParseStream(
            Sse(call, new { type = "response.incomplete", response = new { incomplete_details = new { reason = "max_output_tokens" } } }), default));
        Assert.Contains("before its answer was complete", incomplete.Message);
    }

    [Fact]
    public async Task AnAnswerThatStallsEndsAfterTheTimeLimit()
    {
        var handler = new FakeHandler();
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) });
        var planner = ResponsesPlanner.WithChatGpt(new HttpClient(handler), SignedIn(), appVersion: "2.0", answerLimit: TimeSpan.FromMilliseconds(100));
        var error = await Assert.ThrowsAsync<CuaPlannerException>(() =>
            planner.PlanAsync(new CuaPlannerRequest("x", 1, 5, CuaWindowState.Empty("none"), []), default).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Contains("took too long", error.Message);
    }

    [Fact]
    public async Task WithoutASignInThePlannerSaysWhereToSignIn()
    {
        var planner = ResponsesPlanner.WithChatGpt(new HttpClient(new FakeHandler()), new ChatGptAuthManager(new InMemorySecretStore()), appVersion: "2.0");
        var error = await Assert.ThrowsAsync<CuaPlannerException>(() =>
            planner.PlanAsync(new CuaPlannerRequest("x", 1, 5, CuaWindowState.Empty("none"), []), default));
        Assert.Contains("Sign in to ChatGPT in Settings", error.Message);
    }

    [Fact]
    public async Task AnOlderComputerUseSignInBecomesTheSharedOne()
    {
        var secrets = new InMemorySecretStore();
        SaveFormerSignIn(secrets, Jwt("acct-1"), "acct-1");

        var auth = new ChatGptAuthManager(secrets);

        Assert.True(auth.IsSignedIn);
        Assert.Equal(new ChatGptCredential(Jwt("acct-1"), "acct-1"), await auth.GetValidCredentialAsync());
        Assert.False(secrets.IsConfigured(ChatGptAuthManager.FormerQuillSecretKey));
        Assert.False(secrets.IsConfigured($"{ChatGptAuthManager.FormerQuillSecretKey}/0"));
        Assert.True(new ChatGptAuthManager(secrets).IsSignedIn);
        auth.SignOut();
        Assert.False(new ChatGptAuthManager(secrets).IsSignedIn);
    }

    [Fact]
    public async Task TheSharedSignInWinsOverAnOlderComputerUseOne()
    {
        var secrets = new InMemorySecretStore();
        SaveFormerSignIn(secrets, Jwt("acct-notes"), "acct-notes");
        _ = new ChatGptAuthManager(secrets);
        SaveFormerSignIn(secrets, Jwt("acct-other"), "acct-other");

        var auth = new ChatGptAuthManager(secrets);

        Assert.Equal("acct-notes", (await auth.GetValidCredentialAsync()).AccountId);
        auth.SignOut();
        Assert.False(new ChatGptAuthManager(secrets).IsSignedIn);
    }

    private static ChatGptAuthManager SignedIn()
    {
        var secrets = new InMemorySecretStore();
        SaveFormerSignIn(secrets, Jwt("acct-1"), "acct-1");
        return new ChatGptAuthManager(secrets);
    }

    private static void SaveFormerSignIn(ISecretStore secrets, string accessToken, string accountId)
    {
        var json = JsonSerializer.Serialize(new
        {
            AccessToken = accessToken, RefreshToken = "refresh", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), AccountId = accountId
        });
        var parts = json.Chunk(1000).Select(chunk => new string(chunk)).ToArray();
        for (var index = 0; index < parts.Length; index++) secrets.Write($"{ChatGptAuthManager.FormerQuillSecretKey}/{index}", parts[index]);
        secrets.Write(ChatGptAuthManager.FormerQuillSecretKey, parts.Length.ToString());
    }

    private sealed class StalledStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private static string Jwt(string account) => $"h.{Encode(new { chatgpt_account_id = account, pad = new string('p', 1500) })}.s";

    private static string Encode(object payload) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(payload)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static MemoryStream Sse(params object[] events) =>
        new(Encoding.UTF8.GetBytes(string.Concat(events.Select(e => $"event: x\ndata: {JsonSerializer.Serialize(e)}\n\n")) + "data: [DONE]\n\n"));

    private sealed class FakeHandler : HttpMessageHandler
    {
        public Queue<HttpResponseMessage> Responses { get; } = new();
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            return Responses.Dequeue();
        }
    }
}
