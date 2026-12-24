using System.Globalization;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Muesli.Windows.Services.Mcp;

/// <summary>
/// Port of macOS MCPToolSession (e4a58e1): one connection per inspection or answer, opened when first needed. No
/// server process or server instruction is shared between conversations. Use it from one caller at a time;
/// closing is safe at any moment.
/// </summary>
public sealed class McpToolSession : IAsyncDisposable
{
    /// <summary>Room for JSON escaping and protocol metadata around the text chat accepts.</summary>
    internal const int ToolWireLimit = 256 * 1024;
    internal const int CatalogWireLimit = 36 * 1024 * 1024;
    public const int MaximumArgumentBytes = 4_096;
    public const int MaximumResultBytes = 24_000;

    // The rest of Muesli's environment, which may hold credentials for other things, is not passed on.
    private static readonly string[] BaseVariables =
    [
        "PATH", "PATHEXT", "SystemRoot", "SystemDrive", "windir", "ComSpec", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "USERNAME",
        "APPDATA", "LOCALAPPDATA", "ProgramData", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "TEMP", "TMP",
        "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS", "OS", "LANG"
    ];

    private readonly McpServerDefinition _definition;
    private readonly IMcpProcessLauncher _launcher;
    private readonly IReadOnlyDictionary<string, string> _environment;
    private readonly int _wireLimit;
    private readonly TimeSpan _deadline;
    private readonly Lock _gate = new();
    private McpClient? _client;
    private IMcpProcess? _process;
    private HttpClient? _http;
    private Task? _closing;
    private McpConnectionException? _failure;

    public McpToolSession(McpServerDefinition definition, IMcpProcessLauncher launcher) : this(definition, launcher, ToolWireLimit) { }

    internal McpToolSession(McpServerDefinition definition, IMcpProcessLauncher launcher, int wireLimit, TimeSpan? deadline = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        _definition = definition;
        _launcher = launcher;
        _wireLimit = wireLimit;
        _deadline = deadline ?? TimeSpan.FromSeconds(30);
        _environment = environment ?? CurrentEnvironment();
    }

    /// <summary>Opens the connection, reads the server's tool list and closes it again. A local server's command runs for this.</summary>
    public static async Task<IReadOnlyList<McpToolInfo>> InspectAsync(McpServerDefinition definition, IMcpProcessLauncher launcher, CancellationToken cancellationToken)
    {
        await using var session = new McpToolSession(definition, launcher, CatalogWireLimit);
        return await session.DiscoverAsync(cancellationToken).ConfigureAwait(false);
    }

    internal Task<IReadOnlyList<McpToolInfo>> DiscoverAsync(CancellationToken cancellationToken) => BoundedAsync<IReadOnlyList<McpToolInfo>>(async (client, token) =>
    {
        var tools = new List<McpToolInfo>();
        var names = new HashSet<string>();
        var cursors = new HashSet<string>();
        string? cursor = null;
        do
        {
            var page = await client.ListToolsAsync(new ListToolsRequestParams { Cursor = cursor }, token).ConfigureAwait(false);
            foreach (var tool in page.Tools.Where(tool => _definition.Permits(tool.Name)))
            {
                var schema = tool.InputSchema.GetRawText();
                if (Encoding.UTF8.GetByteCount(schema) > 32_000 || tool.Name.Length == 0 || Encoding.UTF8.GetByteCount(tool.Name) > 128) continue;
                if (!names.Add(tool.Name)) throw new McpConnectionException("The MCP catalog contains duplicate tool names.");
                var description = new StringInfo(tool.Description ?? "");
                tools.Add(new McpToolInfo(tool.Name, description.LengthInTextElements > 500 ? description.SubstringByTextElements(0, 500) : description.String, schema));
            }
            cursor = page.NextCursor;
            if (cursor is not null && !cursors.Add(cursor)) throw new McpConnectionException("MCP server repeated a tool page.");
            if (tools.Count > 1_024 || cursors.Count > 64) throw new McpConnectionException("The MCP tool catalog is too large.");
        } while (cursor is not null);
        return tools.OrderBy(tool => tool.Name, StringComparer.Ordinal).ToList();
    }, cancellationToken);

    /// <param name="authorized">Throws when this answer may no longer use the connection. Checked right before sending and again before the result is used.</param>
    public Task<string> CallAsync(McpToolInfo tool, string arguments, Action authorized, CancellationToken cancellationToken)
    {
        Dictionary<string, JsonElement>? values = null;
        if (Encoding.UTF8.GetByteCount(arguments) <= MaximumArgumentBytes)
        {
            try { values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments); }
            catch (JsonException) { }
        }
        if (values is null) throw new McpConnectionException("Tool arguments must be a JSON object.");
        authorized();
        return BoundedAsync(async (client, token) =>
        {
            // Newer servers may ask for some arguments to be repeated as headers, which the schema says.
            using (var schema = JsonDocument.Parse(tool.Schema)) client.AddKnownTools([new Tool { Name = tool.Name, InputSchema = schema.RootElement.Clone() }]);
            authorized();
            var result = await client.CallToolAsync(new CallToolRequestParams { Name = tool.Name, Arguments = values }, token).ConfigureAwait(false);
            authorized();
            if (result.IsError == true) throw new McpConnectionException("The MCP tool returned an error.");
            var texts = result.Content.OfType<TextContentBlock>().Select(block => block.Text).ToList();
            if (texts.Count == 0) throw new McpConnectionException("The MCP tool returned no text content.");
            var text = string.Join('\n', texts);
            return Encoding.UTF8.GetByteCount(text) <= MaximumResultBytes ? text : throw new McpConnectionException("The MCP result exceeds the chat limit. Narrow the tool request.");
        }, cancellationToken);
    }

    private async Task<T> BoundedAsync<T>(Func<McpClient, CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_closing is not null) throw _failure ?? new McpConnectionException("The MCP connection has closed.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_deadline);
        try
        {
            // A server that stops reading can block a write that cannot be cancelled. Closing ends it.
            return await Task.Run(async () => await operation(_client ?? await ConnectAsync(deadline.Token).ConfigureAwait(false), deadline.Token).ConfigureAwait(false), deadline.Token)
                .WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            var stopped = deadline.IsCancellationRequested;
            if (stopped || _client is null || _failure is not null) await CloseAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw _failure ?? error as McpConnectionException ?? new McpConnectionException(
                stopped || _closing is not null && _client is not null ? "MCP connection timed out or closed."
                : _client is null ? "Couldn’t start the MCP connection. Check the server and its credentials."
                : "MCP request failed. Check the server, its credentials, and its tool arguments.");
        }
    }

    private async Task<McpClient> ConnectAsync(CancellationToken cancellationToken)
    {
        // No handlers: the server cannot ask Muesli for files, model output or answers from the user. No logger:
        // the SDK's messages can contain requests and replies.
        var client = await McpClient.CreateAsync(CreateTransport(), new McpClientOptions
        {
            ClientInfo = new Implementation { Name = "muesli", Version = "1" }, InitializationTimeout = _deadline
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
        // Closing disposes a client it can see. One that finished connecting too late is disposed here.
        lock (_gate)
            if (_closing is null && client.ServerCapabilities.Tools is not null) return _client = client;
        await client.DisposeAsync().ConfigureAwait(false);
        throw new McpConnectionException(_closing is null ? "This MCP server does not offer tools." : "MCP connection timed out or closed.");
    }

    private IClientTransport CreateTransport()
    {
        var transport = _definition.ResolvedTransport(_environment);
        string Variable(string name) => _environment.GetValueOrDefault(name) is { Length: > 0 } value ? value
            : throw new McpConnectionException($"The MCP server requires environment variable {name} in the process opening it.");

        if (transport.Type == McpServerDefinition.StreamableHttp)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (header, value) in transport.HttpHeaders ?? new Dictionary<string, string>()) headers[header] = value;
            foreach (var (header, name) in transport.EnvHttpHeaders ?? new Dictionary<string, string>()) headers[header] = Variable(name);
            if (transport.BearerTokenEnvVar is { Length: > 0 } token) headers["Authorization"] = "Bearer " + Variable(token);
            var http = new HttpClient(new McpOriginBoundHttp(headers, _wireLimit, Fail)) { Timeout = Timeout.InfiniteTimeSpan };
            Own(null, http);
            // Chat only reads replies to its own requests, so no listening connection is opened or resumed.
            return new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(transport.Url!), TransportMode = HttpTransportMode.StreamableHttp, EnableStandaloneGetStream = false, MaxReconnectionAttempts = 0
            }, http);
        }

        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in BaseVariables)
            if (_environment.TryGetValue(name, out var value)) environment[name] = value;
        foreach (var name in transport.EnvVars ?? []) environment[name] = Variable(name);
        foreach (var (name, value) in transport.Env ?? new Dictionary<string, string>()) environment[name] = value;
        var home = _environment.GetValueOrDefault("USERPROFILE") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var process = _launcher.Start(new McpProcessStart(transport.Command!, transport.Args ?? [], transport.Cwd ?? home, environment));
        Own(process, null);
        return new StreamClientTransport(process.Input, new McpBoundedOutput(process.Output, _wireLimit, Fail));
    }

    /// <summary>A deadline may have closed the session while the server was starting. It must not outlive that.</summary>
    private void Own(IMcpProcess? process, HttpClient? http)
    {
        lock (_gate)
        {
            if (_closing is null)
            {
                (_process, _http) = (process, http);
                return;
            }
        }
        process?.Dispose();
        http?.Dispose();
        throw new McpConnectionException("MCP connection timed out or closed.");
    }

    /// <summary>The server sent too much, or ended its output while the connection was open.</summary>
    private void Fail(bool tooLarge)
    {
        lock (_gate)
        {
            if (_closing is not null) return;
            _failure ??= new McpConnectionException(tooLarge ? "The MCP response exceeded the connection limit." : "The MCP server closed its output.");
        }
        _ = CloseAsync();
    }

    public Task CloseAsync()
    {
        // Started outside the caller's stack: a read that fails reports it from inside the transport being closed.
        lock (_gate) return _closing ??= Task.Run(CloseCoreAsync);
    }

    private async Task CloseCoreAsync()
    {
        // Ending the server first releases any read or write still waiting on it.
        _process?.Dispose();
        if (_client is { } client)
        {
            try { await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch { }
        }
        _http?.Dispose();
    }

    public ValueTask DisposeAsync() => new(CloseAsync());

    internal static IReadOnlyDictionary<string, string> CurrentEnvironment()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry item in Environment.GetEnvironmentVariables())
            if (item is { Key: string name, Value: string value }) values[name] = value;
        // Where command-line tools are commonly installed for one user. An app started from the shell can miss them.
        var folders = new (string Variable, string Folder)[] { ("USERPROFILE", @".local\bin"), ("APPDATA", "npm"), ("LOCALAPPDATA", @"Microsoft\WinGet\Links") }
            .Where(item => values.ContainsKey(item.Variable)).Select(item => Path.Combine(values[item.Variable], item.Folder));
        values["PATH"] = string.Join(';', new[] { values.GetValueOrDefault("PATH", "") }.Concat(folders).Where(folder => folder.Length > 0));
        return values;
    }
}
