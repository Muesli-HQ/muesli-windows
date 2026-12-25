using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Mcp;

namespace Muesli.Windows.Tests;

// Ported from the MCP cases of macOS MeetingChatNativeBudgetTests (e4a58e1). Local servers are the test host in a
// real process; hosted ones are a listener on this PC. Nothing here reaches a real server.
public sealed class McpToolSessionTests : IDisposable
{
    internal static readonly string Host = Path.Combine(AppContext.BaseDirectory, "AutomationTestHost", "Muesli.Automation.TestHost.exe");
    private readonly TestDirectory _directory = new("muesli mcp & tests-");
    private string Folder => _directory.Path;

    public void Dispose() => _directory.Dispose();

    private static McpToolInfo Tool(string name) => new(name, "", """{"type":"object"}""");

    private static McpServerDefinition Local(string mode = "normal", string[]? arguments = null, string? command = null, JsonObject? transport = null)
    {
        var fields = transport ?? [];
        fields["type"] = "stdio";
        fields["command"] = command ?? Host;
        fields["args"] = new JsonArray([.. new[] { "--mcp", mode }.Concat(arguments ?? []).Select(argument => (JsonNode)argument)]);
        return McpServerDefinition.Parse(new JsonObject { ["name"] = "fixture", ["transport"] = fields, ["disabled_tools"] = new JsonArray("hidden") }.ToJsonString());
    }

    private static McpToolSession Session(McpServerDefinition definition, TimeSpan? deadline = null, IReadOnlyDictionary<string, string>? environment = null, int wireLimit = McpToolSession.ToolWireLimit) =>
        new(definition, new McpProcessLauncher(), wireLimit, deadline, environment);

    private static Task<string> Call(McpToolSession session, string tool, string arguments = "{}", CancellationToken cancellationToken = default) =>
        session.CallAsync(Tool(tool), arguments, () => { }, cancellationToken);

    private static async Task<string> Failure(Task call) => (await Assert.ThrowsAsync<McpConnectionException>(() => call)).Message;

    [Fact]
    public async Task InspectingListsOnlyToolsChatCouldUse()
    {
        var tool = Assert.Single(await McpToolSession.InspectAsync(Local(), new McpProcessLauncher(), default));
        Assert.Equal("echo", tool.Name);
        Assert.Equal(500, tool.Description.Length);
        Assert.Equal(["first", "second"], (await McpToolSession.InspectAsync(Local("pages"), new McpProcessLauncher(), default)).Select(item => item.Name));
    }

    [Theory]
    [InlineData("loop", "MCP server repeated a tool page.")]
    [InlineData("duplicates", "The MCP catalog contains duplicate tool names.")]
    [InlineData("no-tools", "This MCP server does not offer tools.")]
    [InlineData("exit", "The MCP server closed its output.")]
    public async Task AnUnusableServerIsReported(string mode, string message) =>
        Assert.Equal(message, await Failure(McpToolSession.InspectAsync(Local(mode), new McpProcessLauncher(), default)));

    [Fact]
    public async Task OneSessionServesSeveralCallsAndRefusesServerRequests()
    {
        await using var session = Session(Local());
        Assert.Equal("""{"title":"Plan"}""", await Call(session, "echo", """{"title":"Plan"}"""));
        Assert.Equal("refused", await Call(session, "ask"));
        // A failed tool does not end the connection, and its text stays out of the message.
        Assert.Equal("The MCP tool returned an error.", await Failure(Call(session, "error")));
        Assert.Equal("The MCP tool returned no text content.", await Failure(Call(session, "image")));
        Assert.Equal("{}", await Call(session, "echo"));
    }

    [Fact]
    public async Task ArgumentsAndResultsAreLimited()
    {
        await using var session = Session(Local());
        foreach (var arguments in new[] { "[]", "null", "text", $$"""{"a":"{{new string('a', 4_096)}}"}""" })
            Assert.Equal("Tool arguments must be a JSON object.", (await Assert.ThrowsAsync<McpConnectionException>(async () => await Call(session, "echo", arguments))).Message);
        Assert.Equal(24_000, (await Call(session, "size", """{"bytes":24000}""")).Length);
        Assert.Equal("The MCP result exceeds the chat limit. Narrow the tool request.", await Failure(Call(session, "size", """{"bytes":24001}""")));
        Assert.Equal("The MCP response exceeded the connection limit.", await Failure(Call(session, "size", """{"bytes":300000}""")));
        // The connection ended there. It is not opened again for this answer.
        Assert.Equal("The MCP response exceeded the connection limit.", await Failure(Call(session, "echo")));
    }

    [Fact]
    public async Task AccessIsCheckedBeforeSendingAndBeforeTheResultIsUsed()
    {
        await using var session = Session(Local());
        await Call(session, "echo");
        for (var allowed = 0; allowed < 3; allowed++)
        {
            var checks = 0;
            Assert.Equal("Withdrawn", await Failure(Task.Run(() => session.CallAsync(Tool("echo"), "{}", () => { if (checks++ == allowed) throw new McpConnectionException("Withdrawn"); }, default))));
        }
    }

    [Theory]
    [InlineData("silent", "echo")]
    [InlineData("normal", "wait")]
    public async Task AServerThatDoesNotAnswerIsEndedAtTheDeadline(string mode, string tool)
    {
        await using var session = Session(Local(mode), TimeSpan.FromSeconds(3));
        var watch = Stopwatch.StartNew();
        Assert.Equal("MCP connection timed out or closed.", await Failure(Call(session, tool)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task StoppingEndsTheServerAndEverythingItStarted()
    {
        var marker = Path.Combine(Folder, "child.txt");
        await using var session = Session(Local());
        using var child = Process.GetProcessById(int.Parse(await Call(session, "spawn", new JsonObject { ["marker"] = marker }.ToJsonString())));
        using var stop = new CancellationTokenSource();
        var waiting = Call(session, "wait", cancellationToken: stop.Token);
        stop.CancelAfter(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        await child.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
        Assert.True(child.HasExited);
        Assert.Equal("The MCP connection has closed.", await Failure(Call(session, "echo")));
    }

    [Fact]
    public async Task ALocalServerGetsOnlyBasicAndDeclaredVariables()
    {
        var environment = new Dictionary<string, string>(McpToolSession.CurrentEnvironment(), StringComparer.OrdinalIgnoreCase) { ["OPENAI_API_KEY"] = "private", ["PASSED_ON"] = "yes" };
        await using var session = Session(Local(transport: new JsonObject { ["env_vars"] = new JsonArray("PASSED_ON"), ["env"] = new JsonObject { ["LITERAL"] = "é=1" }, ["cwd"] = Folder }), environment: environment);
        async Task<string> Variable(string name) => await Call(session, "environment", new JsonObject { ["name"] = name }.ToJsonString());
        Assert.Equal(["unset", "yes", "é=1"], [await Variable("OPENAI_API_KEY"), await Variable("PASSED_ON"), await Variable("LITERAL")]);
        Assert.Equal(environment["SystemRoot"], await Variable("SystemRoot"));
        Assert.Equal(Folder, await Call(session, "folder"));

        await using var missing = Session(Local(transport: new JsonObject { ["env_vars"] = new JsonArray("NOT_SET") }), environment: new Dictionary<string, string>());
        Assert.Contains("NOT_SET", await Failure(Call(missing, "echo")));
    }

    // Launchers such as npx are batch files. cmd.exe must not act on anything in an argument.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArgumentsArriveExactlyAsWritten(bool batch)
    {
        string[] arguments = ["plain", "", "two words", @"C:\folder with space\", "%PATH%", "a&b|c>d<e^f", "(x);y,z=1!", "*?", "ünï"];
        if (!batch) arguments = [.. arguments, "say \"hi\" & more", @"\\""quoted\"""];
        var command = Host;
        if (batch)
        {
            command = Path.Combine(Folder, "launch it.cmd");
            File.WriteAllText(command, $"@echo off\r\n\"{Host}\" %*\r\n");
        }
        await using var session = Session(Local(arguments: arguments, command: command));
        Assert.Equal(arguments, JsonSerializer.Deserialize<string[]>(await Call(session, "arguments")));
    }

    [Fact]
    public async Task ABatchLauncherIsFoundByNameAndEndsWithTheSession()
    {
        File.WriteAllText(Path.Combine(Folder, "tool.cmd"), $"@\"{Host}\" %*\r\n");
        var environment = new Dictionary<string, string>(McpToolSession.CurrentEnvironment(), StringComparer.OrdinalIgnoreCase) { ["PATH"] = Folder };
        await using (var session = Session(Local(command: "tool"), environment: environment)) Assert.Equal("{}", await Call(session, "echo"));
        await using var unsafeArgument = Session(Local(command: "tool", arguments: ["\"&calc"]), environment: environment);
        Assert.Contains(".cmd launcher", await Failure(Call(unsafeArgument, "echo")));
        await using var missing = Session(Local(command: "not-installed"), environment: environment);
        Assert.Equal("MCP executable unavailable. Import an absolute executable path.", await Failure(Call(missing, "echo")));
    }

    /// <summary>A hosted server on this PC. Requests are answered one at a time.</summary>
    private sealed class Hosted : IDisposable
    {
        private HttpListener _listener = new();
        public List<(string Method, string Path, string Body, System.Collections.Specialized.NameValueCollection Headers)> Requests { get; } = [];
        public string Url { get; }

        /// <summary>Handles a request itself when it returns true.</summary>
        public Func<HttpListenerRequest, HttpListenerResponse, JsonObject?, bool>? Override { get; init; }
        public bool Events { get; init; }

        public Hosted()
        {
            for (var attempt = 1; ; attempt++)
            {
                Url = FreeAddress();
                _listener.Prefixes.Add(Url);
                try { _listener.Start(); break; }
                catch (HttpListenerException) when (attempt < 5) { _listener = new(); }
            }
            _ = Task.Run(ServeAsync);
        }

        private static string FreeAddress()
        {
            using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            return $"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        }

        private async Task ServeAsync()
        {
            while (true)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); } catch { return; }
                var body = await new StreamReader(context.Request.InputStream).ReadToEndAsync();
                lock (Requests) Requests.Add((context.Request.HttpMethod, context.Request.Url!.PathAndQuery, body, context.Request.Headers));
                var message = body.Length > 0 ? JsonNode.Parse(body) as JsonObject : null;
                try
                {
                    if (Override?.Invoke(context.Request, context.Response, message) != true) Answer(context.Response, message);
                    context.Response.Close();
                }
                catch { context.Response.Abort(); }
            }
        }

        private void Answer(HttpListenerResponse response, JsonObject? message)
        {
            JsonObject? result = message?["method"]?.GetValue<string>() switch
            {
                "initialize" => new() { ["protocolVersion"] = "2025-11-25", ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() }, ["serverInfo"] = new JsonObject { ["name"] = "hosted", ["version"] = "1" } },
                "tools/call" => new() { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = message["params"]!["arguments"]!.ToJsonString() }) },
                _ => null
            };
            if (result is null) { response.StatusCode = message?["id"] is null ? 202 : 400; return; }
            Write(response, message!, result, Events);
        }

        public static void Write(HttpListenerResponse response, JsonObject request, JsonObject result, bool events = false)
        {
            var text = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), ["result"] = result }.ToJsonString();
            response.ContentType = events ? "text/event-stream" : "application/json";
            response.OutputStream.Write(Encoding.UTF8.GetBytes(events ? $"event: message\ndata: {text}\n\n" : text));
        }

        public void Dispose() => _listener.Close();
    }

    private static bool IsCall(JsonObject? message) => message?["method"]?.GetValue<string>() == "tools/call";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHostedServerIsReachedWithItsCredentialsAndNoListeningRequest(bool events)
    {
        using var server = new Hosted { Events = events };
        await using (var session = Session(McpImportDiscovery.Remote("hosted", server.Url + "mcp?key=1", "secret")))
            Assert.Equal("""{"q":"plan"}""", await Call(session, "search", """{"q":"plan"}"""));
        Assert.All(server.Requests, request => Assert.Equal(("POST", "/mcp?key=1", "Bearer secret"), (request.Method, request.Path, request.Headers["Authorization"])));
    }

    [Fact]
    public async Task AServerOnTheNewerProtocolWorksToo()
    {
        using var server = new Hosted
        {
            Override = (_, response, message) =>
            {
                switch (message?["method"]?.GetValue<string>())
                {
                    case "server/discover":
                        Hosted.Write(response, message, new() { ["resultType"] = "complete", ["supportedVersions"] = new JsonArray("2026-07-28"), ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() }, ["ttlMs"] = 0, ["cacheScope"] = "private" });
                        return true;
                    case "tools/call":
                        Hosted.Write(response, message, new() { ["resultType"] = "complete", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "new" }) });
                        return true;
                    default: return false;
                }
            }
        };
        await using var session = Session(McpImportDiscovery.Remote("hosted", server.Url));
        Assert.Equal("new", await Call(session, "search"));
        Assert.DoesNotContain(server.Requests, request => request.Body.Contains("\"initialize\""));
    }

    [Fact]
    public async Task AReplyOverTheLimitEndsTheConnection()
    {
        // Sent in pieces without a length, so only counting what arrives can stop it.
        using var server = new Hosted
        {
            Override = (_, response, message) =>
            {
                if (!IsCall(message)) return false;
                response.SendChunked = true;
                response.ContentType = "application/json";
                for (var piece = 0; piece < 40; piece++) response.OutputStream.Write(new byte[10_000]);
                return true;
            }
        };
        await using var session = Session(McpImportDiscovery.Remote("hosted", server.Url));
        Assert.Equal("The MCP response exceeded the connection limit.", await Failure(Call(session, "search")));
    }

    [Fact]
    public async Task RedirectsNeverCarryCredentialsToAnotherServer()
    {
        using var other = new Hosted();
        using var server = new Hosted
        {
            Override = (request, response, message) =>
            {
                if (!IsCall(message) || request.Url!.AbsolutePath == "/moved") return false;
                response.StatusCode = 307;
                response.RedirectLocation = message!["params"]!["name"]!.GetValue<string>() == "same" ? "/moved" : other.Url;
                return true;
            }
        };
        await using var session = Session(McpImportDiscovery.Remote("hosted", server.Url, "secret"));
        Assert.Equal("""{"a":1}""", await Call(session, "same", """{"a":1}"""));
        Assert.Equal("MCP request failed. Check the server, its credentials, and its tool arguments.", await Failure(Call(session, "other")));
        Assert.Empty(other.Requests);
    }

    [Theory]
    [InlineData("https://a.example/x", "https://A.example:443/y", true)]
    [InlineData("https://a.example/x", "http://a.example/x", false)]
    [InlineData("https://a.example/x", "https://b.example/x", false)]
    [InlineData("https://a.example/x", "https://a.example:444/x", false)]
    [InlineData("https://a.example/x", "https://user@a.example/x", false)]
    public void OnlyTheSameServerMayRedirect(string origin, string destination, bool permitted) =>
        Assert.Equal(permitted, McpOriginBoundHttp.PermitsRedirect(new Uri(origin), new Uri(destination)));

    [Fact]
    public async Task ARefusedSignInIsReportedWithoutTheServersText()
    {
        using var server = new Hosted
        {
            Override = (_, response, _) =>
            {
                response.StatusCode = 401;
                response.OutputStream.Write("private detail"u8);
                return true;
            }
        };
        await using var session = Session(McpImportDiscovery.Remote("hosted", server.Url));
        Assert.Equal("Couldn’t start the MCP connection. Check the server and its credentials.", await Failure(Call(session, "search")));
    }
}
