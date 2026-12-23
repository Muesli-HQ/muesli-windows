using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Muesli.Windows.Services.Mcp;

/// <summary>What the app may show and what chat may use. The server definition, which can hold credentials, is read separately.</summary>
/// <param name="Revision">Changes with every edit, so a choice made against an earlier state is refused.</param>
/// <param name="Enabled">Differs from macOS, which has only per-tool switches: turns a connection off and keeps its tools.</param>
/// <param name="Destination">The command of a local server, or the host of a remote one.</param>
public sealed record McpConnection(string Name, Guid Revision, bool Enabled, bool IsLocal, string Destination, IReadOnlyList<McpToolInfo> Tools)
{
    [JsonIgnore] public bool CanUse => Enabled && Tools.Count > 0;
}

/// <summary>
/// Port of macOS MCPConnectionStore (e4a58e1): one file per connection under the profile's MCP folder.
/// Differs from macOS, which writes imported credentials into that file: here the file holds only what
/// <see cref="McpConnection"/> shows, and the whole definition (URL, arguments, headers, environment) is in the
/// protected credential store.
/// </summary>
public sealed class McpConnectionStore(string profileRoot, ISecretStore secrets)
{
    public const int MaximumTools = 64;

    // Both tool definitions the model gets list every granted name, and the request allows 32 KB for all tools.
    private const int MaximumToolNameBytes = 8_192;

    // Windows allows 2,560 bytes in one credential, which is 1,280 characters.
    private const int PartLength = 1_200;
    private const int MaximumParts = 64;

    private readonly string _directory = Path.Combine(profileRoot, "MCP");

    public (IReadOnlyList<McpConnection> Connections, IReadOnlyList<string> Unreadable) Inventory()
    {
        var connections = new List<McpConnection>();
        var unreadable = new List<string>();
        if (!Directory.Exists(_directory)) return (connections, unreadable);
        foreach (var path in Directory.EnumerateFiles(_directory, "*.json"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (!McpServerDefinition.ValidName(name)) continue;
            try { connections.Add(Read(name)); }
            catch (FileNotFoundException) { }
            catch (Exception error) when (error is IOException or JsonException or McpConnectionException or UnauthorizedAccessException) { unreadable.Add(name); }
        }
        return (connections.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToList(), unreadable.Order(StringComparer.OrdinalIgnoreCase).ToList());
    }

    public McpConnection Connection(string name)
    {
        if (!McpServerDefinition.ValidName(name)) throw new McpConnectionException("Unknown MCP connection.");
        try { return Read(name); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { throw new McpConnectionException("Unknown MCP connection."); }
        catch (Exception error) when (error is IOException or JsonException or McpConnectionException or UnauthorizedAccessException) { throw Unreadable(); }
    }

    /// <summary>The full definition, credentials included. Read it only to open the connection or to show its arguments on request.</summary>
    public McpServerDefinition Definition(McpConnection connection)
    {
        McpServerDefinition definition;
        try
        {
            var parts = new List<string>();
            while (parts.Count < MaximumParts && secrets.Read(Key(connection.Name, parts.Count)) is { Length: > 0 } part) parts.Add(part[1..]);
            definition = McpServerDefinition.Parse(string.Concat(parts));
        }
        catch (Exception error) when (error is McpConnectionException or Win32Exception) { throw Unreadable(); }
        // The file is what the user was shown. A definition that goes elsewhere is not the one they approved.
        return definition.Name == connection.Name && definition.IsLocal == connection.IsLocal && definition.Destination == connection.Destination ? definition : throw Unreadable();
    }

    /// <summary>A new connection starts with no tools allowed.</summary>
    public McpConnection Add(McpServerDefinition definition) => Locked(() =>
    {
        if (!McpServerDefinition.ValidName(definition.Name)) throw new McpConnectionException("Invalid MCP connection name.");
        var (connections, unreadable) = Inventory();
        if (connections.Select(item => item.Name).Concat(unreadable).Contains(definition.Name, StringComparer.OrdinalIgnoreCase))
            throw new McpConnectionException("This connection already exists. Remove it before importing a replacement.");
        // The default JSON encoder writes only ASCII, so a part never ends inside a character.
        var text = definition.Serialize();
        if (text.Length > PartLength * MaximumParts) throw new McpConnectionException("This server definition is too large to store securely.");
        var connection = new McpConnection(definition.Name, Guid.NewGuid(), true, definition.IsLocal, definition.Destination, []);
        try
        {
            DeleteSecrets(definition.Name);
            // The leading character keeps a part made of spaces from being taken for an empty value.
            for (var index = 0; index * PartLength < text.Length; index++)
                secrets.Write(Key(definition.Name, index), "." + text[(index * PartLength)..Math.Min(text.Length, (index + 1) * PartLength)]);
            Write(connection);
        }
        catch
        {
            DeleteSecrets(definition.Name);
            throw;
        }
        return connection;
    });

    /// <summary>Compare and swap against the connection the user was looking at.</summary>
    public McpConnection SetTools(McpConnection seen, IReadOnlyList<McpToolInfo> tools) => Update(seen, current =>
    {
        var definition = Definition(current);
        if (tools.Count > MaximumTools || tools.Select(tool => tool.Name).Distinct().Count() != tools.Count || !tools.All(tool => definition.Permits(tool.Name)))
            throw new McpConnectionException(tools.Count > MaximumTools ? $"Allow at most {MaximumTools} tools for one connection." : "Invalid MCP tool selection.");
        if (tools.Sum(tool => JsonSerializer.SerializeToUtf8Bytes(tool.Name).Length) > MaximumToolNameBytes)
            throw new McpConnectionException("These tool names are too long to use together. Allow fewer tools.");
        return current with { Tools = tools.OrderBy(tool => tool.Name, StringComparer.Ordinal).ToList() };
    });

    public McpConnection SetEnabled(McpConnection seen, bool enabled) => Update(seen, current => current with { Enabled = enabled });

    public void Remove(McpConnection seen) => Locked(() =>
    {
        Current(seen);
        return Delete(seen.Name);
    });

    public void RemoveUnreadable(string name) => Locked(() =>
        McpServerDefinition.ValidName(name) && Inventory().Unreadable.Contains(name) ? Delete(name) : throw Changed());

    private McpConnection Update(McpConnection seen, Func<McpConnection, McpConnection> change) => Locked(() =>
    {
        var updated = change(Current(seen)) with { Revision = Guid.NewGuid() };
        Write(updated);
        return updated;
    });

    private McpConnection Current(McpConnection seen) => Connection(seen.Name) is var current && current.Revision == seen.Revision ? current : throw Changed();

    private bool Delete(string name)
    {
        // Credentials first: if that fails the connection is still listed and can be removed again.
        DeleteSecrets(name);
        File.Delete(FilePath(name));
        return true;
    }

    private void DeleteSecrets(string name)
    {
        var count = 0;
        while (count < MaximumParts && secrets.IsConfigured(Key(name, count))) count++;
        // Last part first, so an interrupted delete leaves a run the next one still finds.
        for (var index = count - 1; index >= 0; index--) secrets.Delete(Key(name, index));
    }

    private McpConnection Read(string name)
    {
        var item = JsonSerializer.Deserialize<McpConnection>(File.ReadAllText(FilePath(name)));
        return item is { Destination: not null, Tools: { Count: <= MaximumTools } tools } && item.Name == name && tools.All(tool => tool is { Name: not null, Description: not null, Schema: not null })
            ? item : throw new McpConnectionException("The saved connection does not match its file.");
    }

    private void Write(McpConnection connection)
    {
        var path = FilePath(connection.Name);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(connection));
        File.Move(temporary, path, overwrite: true);
    }

    private T Locked<T>(Func<T> body)
    {
        Directory.CreateDirectory(_directory);
        for (var attempt = 0; ; attempt++)
        {
            FileStream? held = null;
            try { held = new FileStream(Path.Combine(_directory, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 100) { Thread.Sleep(20); continue; }
            catch (IOException) { throw new McpConnectionException("Another Muesli window is changing connections. Try again."); }
            using (held) return body();
        }
    }

    private string FilePath(string name) => Path.Combine(_directory, name + ".json");
    private static string Key(string name, int part) => $"mcp/{name}/{part}";
    private static McpConnectionException Changed() => new("The connection changed. Refresh and try again.");
    private static McpConnectionException Unreadable() => new("Couldn’t read this connection. Remove it and import it again.");
}
