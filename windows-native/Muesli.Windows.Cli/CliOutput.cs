using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Muesli.Windows.Cli;

/// <summary>
/// The JSON every data command prints: the macOS muesli-cli's envelope, pretty-printed with sorted
/// keys, one document per run, on stdout for failures as well as successes.
/// </summary>
public static class CliOutput
{
    /// <summary>The version of this output contract, not of the library's database schema.</summary>
    public const int ContractVersion = 1;

    private static readonly JsonSerializerOptions PayloadOptions = new()
    {
        // An absent value is an absent key, as on macOS, so a caller tests for the key.
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions DocumentOptions = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string Timestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>The history commands' dates: UTC with milliseconds, as the macOS tool writes them.</summary>
    public static string PreciseTimestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static string Success(string command, object data, string databasePath, IEnumerable<string> warnings, CliHost host) =>
        Render(new JsonObject
        {
            ["ok"] = true,
            ["command"] = command,
            ["data"] = JsonSerializer.SerializeToNode(data, data.GetType(), PayloadOptions),
            ["meta"] = Meta(databasePath, warnings, host)
        });

    public static string Failure(string command, CliException error, string databasePath, CliHost host)
    {
        var body = new JsonObject { ["code"] = error.Code, ["message"] = error.Message };
        if (error.Fix is not null)
        {
            body["fix"] = error.Fix;
        }

        return Render(new JsonObject
        {
            ["ok"] = false,
            ["command"] = command,
            ["error"] = body,
            ["meta"] = Meta(databasePath, [], host)
        });
    }

    private static JsonObject Meta(string databasePath, IEnumerable<string> warnings, CliHost host) => new()
    {
        ["schemaVersion"] = ContractVersion,
        ["generatedAt"] = Timestamp(host.Now()),
        ["dbPath"] = databasePath,
        ["warnings"] = new JsonArray([.. warnings.Select(warning => (JsonNode)warning)])
    };

    private static string Render(JsonNode document) =>
        EscapeNonAscii(Sorted(document)!.ToJsonString(DocumentOptions));

    private static JsonNode? Sorted(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject source:
                var sorted = new JsonObject();
                foreach (var property in source.OrderBy(property => property.Key, StringComparer.Ordinal).ToList())
                {
                    sorted[property.Key] = Sorted(property.Value?.DeepClone());
                }

                return sorted;
            case JsonArray source:
                return new JsonArray([.. source.Select(item => Sorted(item?.DeepClone()))]);
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>
    /// Keeps the output pure ASCII. Windows PowerShell 5.1 decodes a program's output with the
    /// console code page, which would garble a transcript's accented or non-Latin text; an escaped
    /// character survives every shell and parses back to the same string. Outside string literals
    /// JSON is ASCII already, so every character replaced here is inside one.
    /// </summary>
    private static string EscapeNonAscii(string json)
    {
        var builder = new StringBuilder(json.Length);
        foreach (var character in json)
        {
            if (character < 0x7F)
            {
                builder.Append(character);
            }
            else
            {
                builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }
}
