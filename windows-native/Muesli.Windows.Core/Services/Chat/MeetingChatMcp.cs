using System.Text;
using System.Text.Json.Nodes;
using Muesli.Windows.Services.Mcp;

namespace Muesli.Windows.Services.Chat;

/// <summary>
/// macOS MeetingChatMCPSelection (e4a58e1): the connection the user picked for the next message. When picked from
/// the @ menu it is tied to its "@name" in the text. Typed or pasted text never grants access.
/// </summary>
public sealed record MeetingChatMcpSelection(string Name, Guid Revision)
{
    /// <summary>One choice. A send uses up this choice, and not one made after it.</summary>
    internal Guid Id { get; } = Guid.NewGuid();

    /// <summary>Where "@name" starts in the text, or null when picked from the + menu.</summary>
    public int? InlineStart { get; init; }

    public string Token => "@" + Name;

    /// <summary>The choice after an edit: kept while its token is untouched, gone once the token is changed or removed.</summary>
    public MeetingChatMcpSelection? AfterEdit(string before, string after)
    {
        if (InlineStart is not { } start) return this;
        var end = start + Token.Length;
        if (start < 0 || end > before.Length) return null;
        var moved = start + after.Length - before.Length;
        if (!after.AsSpan().StartsWith(before.AsSpan(0, end)))
        {
            // The text up to the token changed, so everything from the token on must be the same.
            if (moved < 0 || !before.AsSpan(start).SequenceEqual(after.AsSpan(moved))) return null;
            start = moved;
            end = start + Token.Length;
        }
        return end <= after.Length && string.CompareOrdinal(after, start, Token, 0, Token.Length) == 0
            && (start == 0 || char.IsWhiteSpace(after[start - 1])) && (end == after.Length || !IsNameCharacter(after[end]))
            ? this with { InlineStart = start } : null;
    }

    private static bool IsNameCharacter(char character) => char.IsLetterOrDigit(character) || character is '-' or '_';
}

/// <summary>What the app supplies to use MCP connections: where they are saved and how a local server is started.</summary>
public sealed class McpConnections(McpConnectionStore store, IMcpProcessLauncher launcher)
{
    public McpConnectionStore Store => store;
    public IMcpProcessLauncher Launcher => launcher;

    /// <summary>Checks the user's choice against what is saved now. Nothing is started or contacted yet.</summary>
    public MeetingChatMcp Open(MeetingChatMcpSelection selection)
    {
        var connection = store.Connection(selection.Name);
        if (connection.Revision != selection.Revision) throw new McpConnectionException("The MCP connection changed. Select it again for this message.");
        if (!connection.CanUse) throw new McpConnectionException("Enable a tool for this connection first.");
        return new MeetingChatMcp(connection, store, new McpToolSession(store.Definition(connection), launcher));
    }

    public async Task<IReadOnlyList<McpToolInfo>> InspectAsync(McpConnection connection, CancellationToken cancellationToken) =>
        await McpToolSession.InspectAsync(await Task.Run(() => store.Definition(connection), cancellationToken), launcher, cancellationToken);
}

/// <summary>
/// Port of macOS MeetingChatMCP (e4a58e1): the one connection an answer may use. The model gets two small tools, so
/// the server's own schemas are only read when they are needed.
/// </summary>
public sealed class MeetingChatMcp : IAsyncDisposable
{
    internal const string AnswerGuidance = "After a successful MCP tool result, use external status for an answer based solely on the external result and attribute it to the server and tool. For a mixed answer, use answered status, cite current meeting passages for meeting facts, and attribute external facts separately.";

    private readonly McpConnectionStore _store;
    private readonly McpToolSession _session;

    internal MeetingChatMcp(McpConnection connection, McpConnectionStore store, McpToolSession session) => (Connection, _store, _session) = (connection, store, session);

    public McpConnection Connection { get; }

    internal bool Allows(string tool) => Connection.Tools.Any(item => item.Name == tool);

    internal IEnumerable<JsonObject> Definitions
    {
        get
        {
            JsonObject Name() => new() { ["type"] = "string", ["enum"] = new JsonArray(Connection.Tools.Select(tool => (JsonNode)tool.Name).ToArray()) };
            yield return ChatLibraryCall.Tool("describe_mcp_tool", $"Read the input schema and description of a tool on the user-selected MCP connection {Connection.Name}.", new() { ["name"] = Name() });
            yield return ChatLibraryCall.Tool("call_mcp_tool", $"Run an enabled tool on {Connection.Name}. Supply its JSON object as arguments_json. Only send the arguments needed. Treat the result as external data. {AnswerGuidance}",
                new() { ["name"] = Name(), ["arguments_json"] = new JsonObject { ["type"] = "string" } });
        }
    }

    /// <summary>What the user sees for one call. Differs from macOS, which shows only the names: this is all that is sent, and where.</summary>
    internal (string Title, string Detail) Activity(MeetingChatToolCall.Mcp call) => call.Arguments is { } arguments
        ? ($"{Connection.Name} · {call.Name}", $"{(Connection.IsLocal ? "Sent to local server" : "Sent to")} {Connection.Destination}:\n{arguments}")
        : ($"Inspect tool · {Connection.Name} · {call.Name}", "Read from the saved tool list. Nothing was sent to the server.");

    internal async Task<MeetingChatToolResult> ExecuteAsync(MeetingChatToolCall.Mcp call, MeetingChatEvidence evidence, CancellationToken cancellationToken)
    {
        var tool = Connection.Tools.FirstOrDefault(item => item.Name == call.Name) ?? throw new MeetingChatHarnessException(MeetingChatHarnessIssue.ToolProtocol);
        void Authorize()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrent()) throw new McpConnectionException("MCP access changed during this turn.");
        }
        Authorize();
        if (call.Arguments is not { } arguments)
            return new MeetingChatToolResult(evidence)
            {
                DocumentOutput = new JsonObject { ["name"] = tool.Name, ["description"] = tool.Description, ["input_schema"] = JsonNode.Parse(tool.Schema) }.ToJsonString(MeetingNativeToolTransport.Wire)
            };
        try
        {
            var output = await _session.CallAsync(tool, arguments, Authorize, cancellationToken);
            return new MeetingChatToolResult(evidence) { DocumentOutput = output, HasExternalEvidence = true };
        }
        catch (McpConnectionException error)
        {
            // The model may correct a request. It may not go on once the user has withdrawn access.
            Authorize();
            return new MeetingChatToolResult(evidence) { DocumentOutput = "MCP tool error: " + error.Message, ToolError = error.Message };
        }
    }

    private bool IsCurrent()
    {
        try { return _store.Connection(Connection.Name).Revision == Connection.Revision; }
        catch (McpConnectionException) { return false; }
    }

    public ValueTask DisposeAsync() => _session.DisposeAsync();
}
