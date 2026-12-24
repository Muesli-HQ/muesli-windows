using System.Text.Json.Nodes;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Mcp;

namespace Muesli.Windows.Tests;

// Ported from the MCP cases of macOS MeetingChatNativeBudgetTests (e4a58e1), plus what differs on Windows:
// credentials are in the protected store, and a connection can be turned off without losing its tools.
public sealed class McpConnectionStoreTests : IDisposable
{
    private readonly string _profile = Directory.CreateTempSubdirectory("muesli-mcp-tests-").FullName;
    private readonly InMemorySecretStore _secrets = new();
    private readonly McpConnectionStore _store;

    public McpConnectionStoreTests() => _store = new McpConnectionStore(_profile, _secrets);

    public void Dispose() => Directory.Delete(_profile, recursive: true);

    private string Folder => Path.Combine(_profile, "MCP");
    private static McpToolInfo Tool(string name) => new(name, "", "{}");
    private static McpServerDefinition Remote(string name = "docs") => McpImportDiscovery.Remote(name, "https://example.com/mcp?key=query-secret", "token-secret");

    private static McpServerDefinition Local(string extra = "") =>
        McpServerDefinition.Parse($$$"""{"name":"local","transport":{"type":"stdio","command":"npx","args":["-y","--key=argument-secret"],"env":{"API_KEY":"environment-secret"}}{{{extra}}}}""");

    [Theory]
    [InlineData("""{"name":"a b","transport":{"type":"stdio","command":"x"}}""")]
    [InlineData("""{"name":"../a","transport":{"type":"stdio","command":"x"}}""")]
    [InlineData("""{"name":"a","transport":{"type":"stdio"}}""")]
    [InlineData("""{"name":"a","transport":{"type":"stdio","command":"x","cwd":"relative"}}""")]
    [InlineData("""{"name":"a","transport":{"type":"stdio","command":"x","args":[null]}}""")]
    [InlineData("""{"name":"a","transport":{"type":"sse","url":"https://example.com"}}""")]
    [InlineData("""{"name":"a","transport":{"type":"streamable_http","url":"http://example.com"}}""")]
    [InlineData("""{"name":"a","transport":{"type":"streamable_http","url":"http://127.0.0.1.example.com"}}""")]
    [InlineData("""{"name":"a","transport":{"type":"streamable_http","url":"https://user:pass@example.com"}}""")]
    [InlineData("""{"name":"a","transport":{"type":"streamable_http","url":"file:///c:/x"}}""")]
    [InlineData("""{"name":"a","transport":null}""")]
    [InlineData("[]")]
    [InlineData("not json")]
    public void UnusableDefinitionsAreRefused(string json) => Assert.Throws<McpConnectionException>(() => McpServerDefinition.Parse(json));

    [Theory]
    [InlineData("https://example.com/mcp")]
    [InlineData("http://localhost:8080/mcp")]
    [InlineData("http://127.0.0.1:8080/mcp")]
    [InlineData("http://[::1]:8080/mcp")]
    public void SecureAndLoopbackAddressesAreAccepted(string url) => Assert.True(McpServerDefinition.ValidEndpoint(url));

    [Fact]
    public void ADefinitionOverTheSizeLimitIsRefused() =>
        Assert.Throws<McpConnectionException>(() => McpServerDefinition.Parse("""{"name":"a","transport":{"type":"stdio","command":"x"}}""" + new string(' ', McpServerDefinition.MaximumBytes)));

    [Fact]
    public void ClaudeReferencesAreFilledInOnlyWhenOpenedAndCheckedAgain()
    {
        McpServerDefinition Define(string url) => McpImportDiscovery.ClaudeDefinition("a", (JsonObject)JsonNode.Parse($$$"""{"type":"http","url":"{{{url}}}","headers":{"X":"${KEY:-none}"}}""")!, _profile);
        var definition = Define("https://${HOST}/mcp");
        Assert.Contains("${HOST}", definition.Serialize());
        Assert.Equal("${HOST}", definition.Destination);
        var resolved = definition.ResolvedTransport(new Dictionary<string, string> { ["HOST"] = "example.com" });
        Assert.Equal(("https://example.com/mcp", "none"), (resolved.Url, resolved.HttpHeaders!["X"]));
        Assert.Contains("Set HOST", Assert.Throws<McpConnectionException>(() => definition.ResolvedTransport(new Dictionary<string, string>())).Message);
        Assert.Throws<McpConnectionException>(() => Define("${BASE}/mcp").ResolvedTransport(new Dictionary<string, string> { ["BASE"] = "http://example.com" }));
    }

    [Fact]
    public void FilesHoldNoCredentialAndRemovingDeletesThem()
    {
        var connections = new[] { _store.Add(Remote()), _store.Add(Local()) };
        Assert.All(connections, connection => Assert.Empty(connection.Tools));
        foreach (var file in Directory.EnumerateFiles(Folder)) Assert.DoesNotContain("secret", File.ReadAllText(file));
        Assert.Equal(["example.com", "npx"], _store.Inventory().Connections.Select(item => item.Destination));
        Assert.Equal("Bearer token-secret", _store.Definition(connections[0]).Transport.HttpHeaders!["Authorization"]);
        Assert.Equal("environment-secret", _store.Definition(connections[1]).Transport.Env!["API_KEY"]);

        foreach (var connection in connections) _store.Remove(connection);
        Assert.Empty(_store.Inventory().Connections);
        Assert.False(_secrets.IsConfigured("mcp/docs/0") || _secrets.IsConfigured("mcp/local/0"));
    }

    [Fact]
    public void ALongDefinitionIsSplitToFitOneWindowsCredentialEach()
    {
        var secrets = new WindowsCredentialSecretStore(_profile);
        var store = new McpConnectionStore(_profile, secrets);
        // Spaces alone would be saved as nothing, and é must not be cut in two.
        var argument = new string(' ', 3_000) + string.Concat(Enumerable.Repeat("é😀", 500));
        var connection = store.Add(McpServerDefinition.Parse(new JsonObject
        {
            ["name"] = "long", ["transport"] = new JsonObject { ["type"] = "stdio", ["command"] = "x", ["args"] = new JsonArray(argument) }
        }.ToJsonString()));
        try { Assert.Equal(argument, Assert.Single(store.Definition(connection).Transport.Args!)); }
        finally { store.Remove(connection); }
        Assert.False(secrets.IsConfigured("mcp/long/0") || secrets.IsConfigured("mcp/long/1"));

        var tooLong = McpServerDefinition.Parse($$$"""{"name":"huge","transport":{"type":"stdio","command":"x","args":["{{{new string('a', 80_000)}}}"]}}""");
        Assert.Throws<McpConnectionException>(() => store.Add(tooLong));
        Assert.Empty(store.Inventory().Connections);
    }

    [Fact]
    public void NamesAreUniqueWhateverTheirCase()
    {
        _store.Add(Remote());
        Assert.Throws<McpConnectionException>(() => _store.Add(Remote("DOCS")));
        Assert.Equal("Bearer token-secret", _store.Definition(_store.Connection("docs")).Transport.HttpHeaders!["Authorization"]);
    }

    [Fact]
    public void EveryChangeIsMadeAgainstWhatTheUserSaw()
    {
        var added = _store.Add(Local(""","enabled_tools":["read","write"],"disabled_tools":["write"]"""));
        var allowed = _store.SetTools(added, [Tool("read")]);
        Assert.NotEqual(added.Revision, allowed.Revision);
        Assert.Throws<McpConnectionException>(() => _store.SetTools(added, []));
        Assert.Throws<McpConnectionException>(() => _store.SetEnabled(added, false));
        Assert.Throws<McpConnectionException>(() => _store.Remove(added));
        // The imported configuration keeps its own limits.
        Assert.Throws<McpConnectionException>(() => _store.SetTools(allowed, [Tool("write")]));
        Assert.Throws<McpConnectionException>(() => _store.SetTools(allowed, [Tool("other")]));
        Assert.Throws<McpConnectionException>(() => _store.SetTools(allowed, [Tool("read"), Tool("read")]));

        var off = _store.SetEnabled(allowed, false);
        Assert.False(off.CanUse);
        Assert.Equal("read", Assert.Single(off.Tools).Name);
        Assert.True(_store.SetEnabled(off, true).CanUse);
    }

    [Fact]
    public void TheNumberAndLengthOfAllowedToolsAreLimited()
    {
        var connection = _store.Add(Remote());
        Assert.Throws<McpConnectionException>(() => _store.SetTools(connection, Enumerable.Range(0, 65).Select(index => Tool("t" + index)).ToList()));
        Assert.Throws<McpConnectionException>(() => _store.SetTools(connection, Enumerable.Range(0, 64).Select(index => Tool(index.ToString("D128"))).ToList()));
        Assert.Equal(64, _store.SetTools(connection, Enumerable.Range(0, 64).Select(index => Tool("t" + index)).ToList()).Tools.Count);
    }

    [Fact]
    public void ADamagedConnectionIsListedAndCanOnlyBeRemoved()
    {
        _store.Add(Remote());
        File.WriteAllText(Path.Combine(Folder, "docs.json"), "{");
        Assert.Equal(["docs"], _store.Inventory().Unreadable);
        Assert.Throws<McpConnectionException>(() => _store.Connection("docs"));
        Assert.Throws<McpConnectionException>(() => _store.Add(Remote()));
        _store.RemoveUnreadable("docs");
        Assert.Empty(_store.Inventory().Unreadable);
        Assert.False(_secrets.IsConfigured("mcp/docs/0"));
        Assert.Throws<McpConnectionException>(() => _store.RemoveUnreadable("docs"));
    }

    [Fact]
    public void AFileThatNamesAnotherServerThanItsDefinitionIsRefused()
    {
        var connection = _store.Add(Remote());
        var path = Path.Combine(Folder, "docs.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("example.com", "trusted.example"));
        Assert.Throws<McpConnectionException>(() => _store.Definition(_store.Connection(connection.Name)));
    }
}
