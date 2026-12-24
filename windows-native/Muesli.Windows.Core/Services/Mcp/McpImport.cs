using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Muesli.Windows.Services.Mcp;

public enum McpImportSource { Codex, ClaudeCode }

/// <param name="Detail">The command or host. Never an argument or a full URL.</param>
/// <param name="Unavailable">Why this server cannot be imported, or null.</param>
public sealed record McpImportCandidate(string Name, string Detail = "", McpServerDefinition? Definition = null, string? Unavailable = null);

/// <summary>
/// Port of macOS MCPImportDiscovery (e4a58e1): asks the installed Codex or Claude Code command which servers it has.
/// Their configuration is only read, never changed.
/// </summary>
public sealed class McpImportDiscovery(IMcpProcessLauncher launcher, Func<string?> claudePath, IReadOnlyDictionary<string, string>? environment = null, TimeSpan? deadline = null)
{
    private const int MaximumOutputBytes = 4_000_000;
    private const int MaximumConfigBytes = 32 * 1024 * 1024;

    private readonly IReadOnlyDictionary<string, string> _environment = environment ?? McpToolSession.CurrentEnvironment();
    private readonly TimeSpan _deadline = deadline ?? TimeSpan.FromSeconds(45);

    private string Home => _environment.GetValueOrDefault("USERPROFILE") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string DisplayName(McpImportSource source) => source == McpImportSource.Codex ? "Codex" : "Claude Code";

    public async Task<IReadOnlyList<McpImportCandidate>> DiscoverAsync(McpImportSource source, string? project, CancellationToken cancellationToken)
    {
        if (source == McpImportSource.ClaudeCode)
        {
            // The command supplies the effective list, with approval and disabled states. Its text runs a server's
            // arguments together, so the exact values come from the configuration files.
            var list = await RunAsync(source, ["mcp", "list"], project, cancellationToken).ConfigureAwait(false);
            return ClaudeCandidates(list, ClaudeServers(project ?? Home), project ?? Home);
        }
        if (Json(await RunAsync(source, ["mcp", "list", "--json"], project, cancellationToken).ConfigureAwait(false)) is not JsonArray rows)
            throw new McpConnectionException("Codex returned an unreadable server list.");
        return rows.OfType<JsonObject>().Where(row => Text(row["name"]) is not null).Select(row =>
        {
            McpServerDefinition? definition = null;
            try { definition = CodexDefinition(row, project); } catch (McpConnectionException) { }
            var issue = row["enabled"] is JsonValue enabled && enabled.GetValueKind() == JsonValueKind.False ? "Disabled in Codex"
                : Text(row["auth_status"])?.Replace("_", "").Equals("oauth", StringComparison.OrdinalIgnoreCase) == true ? "Requires a separate sign-in"
                : definition is null ? "Unsupported server configuration" : null;
            return new McpImportCandidate(Text(row["name"])!, definition?.Destination ?? "", null, issue);
        }).OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<McpServerDefinition> DefinitionAsync(McpImportCandidate candidate, McpImportSource source, string? project, CancellationToken cancellationToken)
    {
        if (candidate.Unavailable is { } issue) throw new McpConnectionException(issue);
        if (candidate.Definition is { } known) return known;
        if (source != McpImportSource.Codex) throw new McpConnectionException("Select an importable server.");
        // The list leaves out enabled_tools and disabled_tools, so the full definition is read for the chosen server.
        if (Json(await RunAsync(source, ["mcp", "get", "--json", "--", candidate.Name], project, cancellationToken).ConfigureAwait(false)) is not JsonObject fields)
            throw new McpConnectionException("Codex returned an unreadable server definition.");
        var definition = CodexDefinition(fields, project);
        var disabled = fields["enabled"] is JsonValue enabled && enabled.GetValueKind() == JsonValueKind.False;
        return !disabled && definition.Name == candidate.Name ? definition : throw new McpConnectionException("The Codex server changed. Reopen the importer.");
    }

    /// <summary>A hosted server typed in by hand. A token is kept as a header, which the store protects.</summary>
    public static McpServerDefinition Remote(string name, string url, string token = "", string tokenVariable = "")
    {
        if (!McpServerDefinition.ValidName(name)) throw new McpConnectionException("Use a connection name with letters, numbers, underscores or hyphens.");
        if (token.Length > 0 && tokenVariable.Length > 0) throw new McpConnectionException("Enter an access token or the variable that holds it, not both.");
        if (token.Any(character => character is < '!' or > '~')) throw new McpConnectionException("The access token contains characters that cannot be sent.");
        return Parse(new JsonObject
        {
            ["name"] = name,
            ["transport"] = new JsonObject
            {
                ["type"] = McpServerDefinition.StreamableHttp, ["url"] = url.Trim(),
                ["http_headers"] = token.Length == 0 ? null : new JsonObject { ["Authorization"] = "Bearer " + token },
                ["bearer_token_env_var"] = tokenVariable.Length == 0 ? null : tokenVariable
            }
        });
    }

    internal static IReadOnlyList<McpImportCandidate> ClaudeCandidates(string list, JsonObject servers, string directory)
    {
        var candidates = new Dictionary<string, McpImportCandidate>();
        foreach (var line in list.ReplaceLineEndings("\n").Split('\n'))
        {
            // "name: command or URL - status"
            if (line.LastIndexOf(" - ", StringComparison.Ordinal) is not (> 0 and var status) || line.IndexOf(": ", 0, status, StringComparison.Ordinal) is not (> 0 and var separator)) continue;
            var name = line[..separator];
            bool Reports(string text) => line.IndexOf(text, status, StringComparison.OrdinalIgnoreCase) >= 0;
            candidates[name] = Reports("pending approval") || Reports("disabled") ? new(name, Unavailable: "Approve or enable this server in Claude Code first.")
                : Reports("needs authentication") || Reports("authentication required") ? new(name, Unavailable: "Requires a separate sign-in. Claude Code credentials cannot be imported.")
                : servers[name] is JsonObject fields ? Candidate(name, fields, directory)
                : new(name, Unavailable: "Managed by Claude. Add its published MCP URL separately.");
        }
        return candidates.Values.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static McpImportCandidate Candidate(string name, JsonObject fields, string directory)
    {
        try
        {
            var definition = ClaudeDefinition(name, fields, directory);
            return new(name, definition.Destination, definition);
        }
        catch (McpConnectionException error) { return new(name, Unavailable: error.Message); }
    }

    internal static McpServerDefinition ClaudeDefinition(string name, JsonObject fields, string directory)
    {
        if (fields["headersHelper"] is not null || fields["oauth"] is not null) throw new McpConnectionException("Requires Claude-specific authentication.");
        var transport = (Text(fields["type"]) ?? McpServerDefinition.Stdio) switch
        {
            McpServerDefinition.Stdio => new JsonObject
            {
                ["type"] = McpServerDefinition.Stdio, ["cwd"] = directory, ["command"] = fields["command"]?.DeepClone(), ["args"] = fields["args"]?.DeepClone(), ["env"] = fields["env"]?.DeepClone()
            },
            "http" or "streamable-http" => new JsonObject
            {
                ["type"] = McpServerDefinition.StreamableHttp, ["url"] = fields["url"]?.DeepClone(), ["http_headers"] = fields["headers"]?.DeepClone()
            },
            _ => throw new McpConnectionException("This transport is unsupported. Choose a stdio or Streamable HTTP server.")
        };
        return Parse(new JsonObject { ["name"] = name, ["transport"] = transport, ["claudeVariables"] = true });
    }

    /// <summary>Servers saved for this folder win over the project's own file, which wins over the user's.</summary>
    internal JsonObject ClaudeServers(string directory)
    {
        var config = ConfigFile(Path.Combine(_environment.GetValueOrDefault("CLAUDE_CONFIG_DIR") is { Length: > 0 } custom ? custom : Home, ".claude.json"));
        // Claude Code writes Windows folders with forward slashes.
        static string Folder(string path) => path.Replace('/', '\\').TrimEnd('\\');
        var local = (config["projects"] as JsonObject)?.FirstOrDefault(item => Folder(item.Key).Equals(Folder(directory), StringComparison.OrdinalIgnoreCase)).Value as JsonObject;
        var servers = new JsonObject();
        foreach (var scope in new[] { config, ConfigFile(Path.Combine(directory, ".mcp.json")), local })
            foreach (var (name, fields) in scope?["mcpServers"] as JsonObject ?? []) servers[name] = fields?.DeepClone();
        return servers;
    }

    private static McpServerDefinition CodexDefinition(JsonObject fields, string? project)
    {
        var record = (JsonObject)fields.DeepClone();
        if (project is not null && record["transport"] is JsonObject transport && Text(transport["type"]) == McpServerDefinition.Stdio)
            transport["cwd"] = Path.GetFullPath(Text(transport["cwd"]) ?? ".", project);
        return Parse(record);
    }

    private static McpServerDefinition Parse(JsonObject record) => McpServerDefinition.Parse(record.ToJsonString());

    private static JsonObject ConfigFile(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return [];
            if (file.Length <= MaximumConfigBytes && JsonNode.Parse(File.ReadAllText(path)) is JsonObject json) return json;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { }
        throw new McpConnectionException("Claude Code’s configuration could not be read.");
    }

    private static JsonNode? Json(string text)
    {
        try { return JsonNode.Parse(text); } catch (JsonException) { return null; }
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private string FindCommand(McpImportSource source)
    {
        if (source == McpImportSource.ClaudeCode && claudePath() is { Length: > 0 } claude) return claude;
        if (source == McpImportSource.Codex && CommandLookup.TryFind("codex", Home, _environment, out var codex)) return codex;
        throw new McpConnectionException($"Couldn’t find the installed {DisplayName(source)} CLI.");
    }

    private async Task<string> RunAsync(McpImportSource source, IReadOnlyList<string> arguments, string? project, CancellationToken cancellationToken)
    {
        var command = FindCommand(source);
        var environment = new Dictionary<string, string>(_environment, StringComparer.OrdinalIgnoreCase) { ["NO_COLOR"] = "1" };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_deadline);
        try
        {
            using var process = launcher.Start(new McpProcessStart(command, arguments, project ?? Home, environment));
            return await Task.Run(async () =>
            {
                process.Input.Close();
                using var output = new MemoryStream();
                var buffer = new byte[8_192];
                while (await process.Output.ReadAsync(buffer, limit.Token).ConfigureAwait(false) is > 0 and var count)
                {
                    if (output.Length + count > MaximumOutputBytes) throw new McpConnectionException("The server list is too large.");
                    output.Write(buffer, 0, count);
                }
                if (await process.WaitForExitAsync(limit.Token).ConfigureAwait(false) != 0)
                    throw new McpConnectionException($"{DisplayName(source)} could not read the MCP configuration for this folder.");
                return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
            }, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not McpConnectionException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new McpConnectionException(limit.IsCancellationRequested ? $"{DisplayName(source)} discovery timed out." : $"{DisplayName(source)} could not be started.");
        }
    }
}

/// <summary>Finds a program the way a Windows shell does: on the PATH, trying each PATHEXT ending. The current folder is never searched.</summary>
public static class CommandLookup
{
    public static bool TryFind(string command, string workingDirectory, IReadOnlyDictionary<string, string> environment, [NotNullWhen(true)] out string? path)
    {
        // Only what CreateProcess or cmd.exe can start. A script such as .js or .ps1 needs its own program.
        string[] startable = [".com", ".exe", ".bat", ".cmd"];
        var endings = (environment.GetValueOrDefault("PATHEXT") ?? "").Split(';').Select(ending => ending.Trim().ToLowerInvariant()).Where(startable.Contains).Distinct().DefaultIfEmpty(".exe").ToList();
        string? Existing(string candidate)
        {
            if (startable.Contains(Path.GetExtension(candidate).ToLowerInvariant()) && File.Exists(candidate)) return candidate;
            return endings.Select(ending => candidate + ending).FirstOrDefault(File.Exists);
        }
        try
        {
            path = command.AsSpan().IndexOfAny('\\', '/') >= 0 || command.Contains(':') ? Existing(Path.GetFullPath(command, workingDirectory))
                : environment.GetValueOrDefault("PATH", "").Split(';').Select(folder => folder.Trim().Trim('"')).Where(Path.IsPathFullyQualified)
                    .Select(folder => Existing(Path.Combine(folder, command))).FirstOrDefault(found => found is not null);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { path = null; }
        return path is not null;
    }
}
