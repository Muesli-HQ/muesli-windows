using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Muesli.Windows.Services.Mcp;

/// <summary>Every message is written for the user and never quotes a server, a credential or an argument.</summary>
public sealed class McpConnectionException(string message) : Exception(message);

/// <summary>macOS MCPToolInfo. Schema is the tool's JSON input schema as the server sent it.</summary>
public sealed record McpToolInfo(string Name, string Description, string Schema);

public sealed record McpServerTransport
{
    [JsonPropertyName("type")] public string Type { get; init; } = "";
    [JsonPropertyName("command")] public string? Command { get; init; }
    [JsonPropertyName("args")] public IReadOnlyList<string>? Args { get; init; }
    [JsonPropertyName("cwd")] public string? Cwd { get; init; }
    [JsonPropertyName("env")] public IReadOnlyDictionary<string, string>? Env { get; init; }
    [JsonPropertyName("env_vars")] public IReadOnlyList<string>? EnvVars { get; init; }
    [JsonPropertyName("url")] public string? Url { get; init; }
    [JsonPropertyName("http_headers")] public IReadOnlyDictionary<string, string>? HttpHeaders { get; init; }
    [JsonPropertyName("env_http_headers")] public IReadOnlyDictionary<string, string>? EnvHttpHeaders { get; init; }
    [JsonPropertyName("bearer_token_env_var")] public string? BearerTokenEnvVar { get; init; }
}

/// <summary>
/// Port of macOS MCPServerDefinition (e4a58e1): the JSON contract of <c>codex mcp get NAME --json</c>. It can hold
/// credentials, so it is only ever stored in the protected credential store.
/// </summary>
public sealed record McpServerDefinition
{
    public const string Stdio = "stdio";
    public const string StreamableHttp = "streamable_http";
    public const int MaximumBytes = 256_000;

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("transport")] public McpServerTransport Transport { get; init; } = new();

    /// <summary>Claude Code expands ${NAME} in its configuration. The references stay as they are until a connection opens.</summary>
    [JsonPropertyName("claudeVariables")] public bool? ClaudeVariables { get; init; }
    [JsonPropertyName("enabled_tools")] public IReadOnlyList<string>? EnabledTools { get; init; }
    [JsonPropertyName("disabled_tools")] public IReadOnlyList<string>? DisabledTools { get; init; }

    [JsonIgnore] public bool IsLocal => Transport.Type == Stdio;

    /// <summary>The command, or the host a request goes to. Never a path, query or argument, which may carry a key.</summary>
    [JsonIgnore] public string Destination => Transport.Command ?? (Transport.Url is { } url ? Authority(url) : Name);

    public bool Permits(string tool) => (EnabledTools?.Contains(tool) ?? true) && !(DisabledTools?.Contains(tool) ?? false);

    public static bool ValidName(string name) => name.Length is > 0 and <= 100 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public string Serialize() => JsonSerializer.Serialize(this, Json);

    public static McpServerDefinition Parse(string json)
    {
        McpServerDefinition? server = null;
        if (Encoding.UTF8.GetByteCount(json) <= MaximumBytes)
        {
            try { server = JsonSerializer.Deserialize<McpServerDefinition>(json); }
            catch (JsonException) { }
        }
        if (server is not { Transport: { } transport } || !ValidName(server.Name ?? "") || HasNullItems(server))
            throw new McpConnectionException("Use a server definition with a valid connection name and transport.");
        switch (transport.Type)
        {
            case Stdio:
                if (string.IsNullOrWhiteSpace(transport.Command) || transport.Cwd is { } cwd && !Path.IsPathFullyQualified(cwd))
                    throw new McpConnectionException("A stdio server needs an executable and an absolute working directory if specified.");
                break;
            case StreamableHttp:
                if (transport.Url is not { } url || !ValidEndpoint(url) && !(server.ClaudeVariables == true && url.Contains("${", StringComparison.Ordinal)))
                    throw new McpConnectionException("Use HTTPS or a loopback HTTP MCP endpoint.");
                break;
            default:
                throw new McpConnectionException("Supported MCP transports are stdio and streamable_http.");
        }
        return server;
    }

    /// <summary>Reads a file the user picked, without loading more than the limit.</summary>
    public static McpServerDefinition ReadFile(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > MaximumBytes) throw new McpConnectionException("The connection file exceeds the import limit.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return Parse(reader.ReadToEnd());
    }

    /// <summary>JSON null inside a list or map would otherwise pass as a non-null string.</summary>
    private static bool HasNullItems(McpServerDefinition server)
    {
        var t = server.Transport;
        IEnumerable<string>?[] lists = [t.Args, t.EnvVars, t.Env?.Values, t.HttpHeaders?.Values, t.EnvHttpHeaders?.Values, server.EnabledTools, server.DisabledTools];
        return lists.Any(list => list?.Any(item => item is null) == true);
    }

    public static bool ValidEndpoint(string raw) =>
        Uri.TryCreate(raw, UriKind.Absolute, out var url) && url.Host.Length > 0 && url.UserInfo.Length == 0
        && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp && url.Host is "localhost" or "127.0.0.1" or "[::1]");

    private static string Authority(string raw)
    {
        if (Uri.TryCreate(raw, UriKind.Absolute, out var url) && url.Host.Length > 0) return url.Host;
        var rest = raw.IndexOf("://", StringComparison.Ordinal) is >= 0 and var scheme ? raw[(scheme + 3)..] : raw;
        return rest.Split('/', '?', '#')[0].Split('@')[^1];
    }

    /// <summary>The transport with Claude's environment references filled in, checked again once they are.</summary>
    internal McpServerTransport ResolvedTransport(IReadOnlyDictionary<string, string> environment)
    {
        if (ClaudeVariables != true) return Transport;
        string Expand(string input)
        {
            var value = new StringBuilder();
            var position = 0;
            while (input.IndexOf("${", position, StringComparison.Ordinal) is >= 0 and var start)
            {
                value.Append(input, position, start - position);
                var end = input.IndexOf('}', start + 2);
                if (end < 0) throw new McpConnectionException("Invalid Claude environment reference.");
                var reference = input[(start + 2)..end];
                var separator = reference.IndexOf(":-", StringComparison.Ordinal);
                var name = separator < 0 ? reference : reference[..separator];
                if (name.Length == 0 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) throw new McpConnectionException("Invalid Claude environment variable name.");
                var configured = environment.GetValueOrDefault(name);
                if (configured is not null && (configured.Length > 0 || separator < 0)) value.Append(configured);
                else if (separator >= 0) value.Append(reference, separator + 2, reference.Length - separator - 2);
                else throw new McpConnectionException($"Set {name} in the environment that opens this connection.");
                position = end + 1;
            }
            return value.Append(input, position, input.Length - position).ToString();
        }
        Dictionary<string, string>? ExpandAll(IReadOnlyDictionary<string, string>? values) => values?.ToDictionary(item => item.Key, item => Expand(item.Value));
        var url = Transport.Url is { } raw ? Expand(raw) : null;
        if (url is not null && !ValidEndpoint(url)) throw new McpConnectionException("The resolved MCP URL must use HTTPS or loopback HTTP.");
        return Transport with
        {
            Command = Transport.Command is { } command ? Expand(command) : null, Args = Transport.Args?.Select(Expand).ToList(),
            Env = ExpandAll(Transport.Env), Url = url, HttpHeaders = ExpandAll(Transport.HttpHeaders)
        };
    }
}
