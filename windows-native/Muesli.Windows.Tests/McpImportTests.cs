using System.Text;
using System.Text.Json.Nodes;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Mcp;

namespace Muesli.Windows.Tests;

// Ported from the import cases of macOS MeetingChatNativeBudgetTests (e4a58e1). Neither command is run: a stand-in
// returns what each prints.
public sealed class McpImportTests : IDisposable
{
    private sealed class Commands(Func<McpProcessStart, string> reply, int exitCode = 0) : IMcpProcessLauncher
    {
        public List<McpProcessStart> Started { get; } = [];
        public int Running;

        public IMcpProcess Start(McpProcessStart start)
        {
            Started.Add(start);
            Running++;
            return new Process(this, reply(start), exitCode);
        }

        private sealed class Process(Commands owner, string output, int exitCode) : IMcpProcess
        {
            public Stream Input { get; } = new MemoryStream();
            public Stream Output { get; } = new MemoryStream(Encoding.UTF8.GetBytes(output));
            public Task<int> WaitForExitAsync(CancellationToken cancellationToken) => Task.FromResult(exitCode);
            public void Dispose() => owner.Running--;
        }
    }

    private readonly string _home = Directory.CreateTempSubdirectory("muesli-mcp-home-").FullName;
    private readonly string _project;

    public McpImportTests()
    {
        _project = Directory.CreateDirectory(Path.Combine(_home, "Project")).FullName;
        File.WriteAllText(Path.Combine(_home, "codex.exe"), "");
    }

    public void Dispose() => Directory.Delete(_home, recursive: true);

    private McpImportDiscovery Discovery(IMcpProcessLauncher launcher, string? claude = "claude.exe") =>
        new(launcher, () => claude, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["USERPROFILE"] = _home, ["PATH"] = _home, ["PATHEXT"] = ".EXE" });

    [Fact]
    public async Task CodexServersAreListedWithoutCredentialsAndReadInFullWhenChosen()
    {
        const string server = """{"name":"files","enabled":true,"transport":{"type":"stdio","command":"npx","args":["-y","secret"],"cwd":"tools"},"enabled_tools":["read"]}""";
        var commands = new Commands(start => start.Arguments.Contains("list")
            ? "[" + server.Replace(""","enabled_tools":["read"]""", "") + """
              ,
               {"name":"off","enabled":false,"transport":{"type":"stdio","command":"x"}},
               {"name":"signed-in","auth_status":"o_auth","transport":{"type":"streamable_http","url":"https://example.com/mcp"}},
               {"name":"old","transport":{"type":"sse","url":"https://example.com/sse"}}]
              """ : server);
        var discovery = Discovery(commands);
        var rows = await discovery.DiscoverAsync(McpImportSource.Codex, _project, default);
        Assert.Equal([("files", null), ("off", "Disabled in Codex"), ("old", "Unsupported server configuration"), ("signed-in", "Requires a separate sign-in")], rows.Select(row => (row.Name, row.Unavailable)));
        Assert.Equal("npx", rows[0].Detail);

        var definition = await discovery.DefinitionAsync(rows[0], McpImportSource.Codex, _project, default);
        Assert.Equal(Path.Combine(_project, "tools"), definition.Transport.Cwd);
        Assert.True(definition.Permits("read") && !definition.Permits("write"));
        Assert.Equal(["mcp", "get", "--json", "--", "files"], commands.Started[1].Arguments);
        Assert.All(commands.Started, start => Assert.Equal((_project, "1"), (start.WorkingDirectory, start.Environment["NO_COLOR"])));
        await Assert.ThrowsAsync<McpConnectionException>(() => discovery.DefinitionAsync(rows[1], McpImportSource.Codex, _project, default));
        Assert.Equal(0, commands.Running);
    }

    [Fact]
    public async Task ClaudeServersTakeTheirExactValuesFromTheNearestConfiguration()
    {
        // Claude Code writes Windows folders with forward slashes.
        var key = _project.Replace('\\', '/').ToUpperInvariant();
        File.WriteAllText(Path.Combine(_home, ".claude.json"), new JsonObject
        {
            ["mcpServers"] = Servers("user", "shared", "both"),
            ["projects"] = new JsonObject { [key] = new JsonObject { ["mcpServers"] = Servers("local", "both") } }
        }.ToJsonString());
        File.WriteAllText(Path.Combine(_project, ".mcp.json"), new JsonObject { ["mcpServers"] = Servers("project", "shared", "both") }.ToJsonString());
        static JsonObject Servers(string scope, params string[] names) =>
            new(names.Select(name => KeyValuePair.Create(name, (JsonNode?)new JsonObject { ["command"] = scope + ".exe", ["args"] = new JsonArray("--a - b: c") })));

        var rows = await Discovery(new Commands(_ => """
            Checking MCP server health…

            shared: shared.exe --a - b: c - ✓ Connected
            both: both.exe - ✗ Failed to connect
            waiting: x - ⏸ Pending approval
            hosted: https://example.com (HTTP) - ! Needs authentication
            claude.ai Drive: https://drive.example.com - ✓ Connected
            """)).DiscoverAsync(McpImportSource.ClaudeCode, _project, default);
        Assert.Equal(["both", "claude.ai Drive", "hosted", "shared", "waiting"], rows.Select(row => row.Name));
        Assert.Equal(["local.exe", "", "", "project.exe", ""], rows.Select(row => row.Detail));
        Assert.Equal((_project, "--a - b: c"), (rows[0].Definition!.Transport.Cwd, Assert.Single(rows[0].Definition!.Transport.Args!)));
        Assert.All(rows.Where(row => row.Detail.Length == 0), row => Assert.NotNull(row.Unavailable));
    }

    [Theory]
    [InlineData("""{"type":"sse","url":"https://example.com"}""")]
    [InlineData("""{"type":"http","url":"https://example.com","oauth":{}}""")]
    [InlineData("""{"type":"http","url":"https://example.com","headersHelper":"x"}""")]
    [InlineData("""{"type":"http","url":"http://example.com"}""")]
    [InlineData("""{"command":["x"]}""")]
    public void ClaudeServersMuesliCannotOpenAreRefused(string fields) =>
        Assert.Throws<McpConnectionException>(() => McpImportDiscovery.ClaudeDefinition("a", (JsonObject)JsonNode.Parse(fields)!, _home));

    [Fact]
    public async Task ProblemsWithACommandAreReportedAndItIsEnded()
    {
        async Task<string> Failure(Commands commands, string? claude = "claude.exe", McpImportSource source = McpImportSource.ClaudeCode)
        {
            var message = (await Assert.ThrowsAsync<McpConnectionException>(() => Discovery(commands, claude).DiscoverAsync(source, null, default))).Message;
            Assert.Equal(0, commands.Running);
            return message;
        }
        Assert.Equal("Claude Code could not read the MCP configuration for this folder.", await Failure(new Commands(_ => "", exitCode: 1)));
        Assert.Equal("The server list is too large.", await Failure(new Commands(_ => new string('x', 4_000_001))));
        Assert.Equal("Couldn’t find the installed Claude Code CLI.", await Failure(new Commands(_ => ""), claude: null));
        Assert.Equal("Codex returned an unreadable server list.", await Failure(new Commands(_ => "{}"), source: McpImportSource.Codex));
        File.Delete(Path.Combine(_home, "codex.exe"));
        Assert.Equal("Couldn’t find the installed Codex CLI.", await Failure(new Commands(_ => "[]"), source: McpImportSource.Codex));
        File.WriteAllText(Path.Combine(_home, ".claude.json"), "{");
        Assert.Equal("Claude Code’s configuration could not be read.", await Failure(new Commands(_ => "a: b - ok")));
    }

    [Theory]
    [InlineData("a b", "https://example.com", "", "")]
    [InlineData("a", "http://example.com", "", "")]
    [InlineData("a", "https://example.com", "token", "TOKEN")]
    [InlineData("a", "https://example.com", "two\nlines", "")]
    public void AHostedServerIsCheckedBeforeItIsAdded(string name, string url, string token, string variable) =>
        Assert.Throws<McpConnectionException>(() => McpImportDiscovery.Remote(name, url, token, variable));
}
