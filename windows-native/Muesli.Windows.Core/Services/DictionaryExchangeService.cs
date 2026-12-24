using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Muesli.Windows.Services;

public sealed record DictionaryMergeResult(
    IReadOnlyList<DictionaryEntryRecord> Entries,
    int Added,
    int Updated,
    int Skipped);

public static partial class DictionaryExchangeService
{
    private const int SupportedWindowsVersion = 1;
    private const string InvalidFile = "The file is not a valid Muesli dictionary.";

    public static void Export(string path, IEnumerable<DictionaryEntryRecord> entries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var destination = Path.GetFullPath(path);
        var temporary = $"{destination}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporary, Encode(entries));
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static IReadOnlyList<DictionaryEntryRecord> Read(string path) => Decode(File.ReadAllBytes(path));

    public static byte[] Encode(IEnumerable<DictionaryEntryRecord> entries)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartArray();
            foreach (var entry in GroupSpellingPairs(entries)) WriteEntry(writer, entry);
            writer.WriteEndArray();
        }

        stream.WriteByte((byte)'\n');
        return stream.ToArray();
    }

    public static IReadOnlyList<DictionaryEntryRecord> Decode(ReadOnlySpan<byte> json)
    {
        try
        {
            using var document = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { AllowTrailingCommas = true });
            return EntriesOf(document.RootElement).EnumerateArray().Select(ReadEntry).ToList();
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException(InvalidFile, exception);
        }
    }

    public static IReadOnlyList<DictionaryEntryRecord> GroupSpellingPairs(IEnumerable<DictionaryEntryRecord> entries)
    {
        var all = entries.ToList();
        var grouped = all.Where(entry => !entry.IsSpellingPair).ToList();
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < grouped.Count; index++)
        {
            if (!grouped[index].IsShortcut) positions.TryAdd(VocabularyKey(grouped[index].TargetWord), index);
        }

        foreach (var spelling in all.Where(entry => entry.IsSpellingPair).Select(entry => entry.AsPreferredSpelling()))
        {
            var key = VocabularyKey(spelling.Phrase);
            if (positions.TryGetValue(key, out var index))
            {
                grouped[index] = grouped[index].WithAliases(spelling.Aliases);
                continue;
            }

            positions[key] = grouped.Count;
            grouped.Add(spelling);
        }

        return grouped;
    }

    public static DictionaryMergeResult Merge(
        IReadOnlyList<DictionaryEntryRecord> imported, IReadOnlyList<DictionaryEntryRecord> existing)
    {
        var merged = DictionaryBook.Settle(existing).ToList();
        var positions = new Dictionary<(DictionaryEntryKind, string), int>();
        for (var index = 0; index < merged.Count; index++)
        {
            if (KeyOf(merged[index]) is { Word.Length: > 0 } key) positions[key] = index;
        }

        var (added, updated, skipped) = (0, 0, 0);
        foreach (var raw in imported.Where(entry => !entry.IsSpellingPair).Concat(imported.Where(entry => entry.IsSpellingPair)))
        {
            var incoming = raw.AsPreferredSpelling();
            if (string.IsNullOrWhiteSpace(incoming.Phrase))
            {
                skipped++;
                continue;
            }

            if (incoming.TargetWord != incoming.Phrase) incoming = incoming with { Phrase = incoming.Phrase.Trim() };
            var key = KeyOf(incoming);
            if (!positions.TryGetValue(key, out var index))
            {
                positions[key] = merged.Count;
                merged.Add(incoming with { Id = NewId() });
                added++;
                continue;
            }

            var current = merged[index];
            var result = raw.IsSpellingPair ? current.WithAliases(incoming.Aliases) : incoming with { Id = current.Id };
            result = result with { ImportSource = (raw.IsSpellingPair ? current.ImportSource : incoming.ImportSource) ?? incoming.ImportSource ?? current.ImportSource };
            if (result == current)
            {
                skipped++;
                continue;
            }

            merged[index] = result;
            updated++;
        }

        return new DictionaryMergeResult(merged, added, updated, skipped);
    }

    public static string NewId() => Guid.NewGuid().ToString("N");

    public static bool IsShortcutReviewCandidate(string expansion)
    {
        if (expansion.Any(char.IsWhiteSpace)) return true;
        var hasScheme = Scheme().IsMatch(expansion);
        if (!hasScheme && !expansion.Contains('.')) return false;
        if (EmailAddress().IsMatch(expansion)) return true;
        if (!Uri.TryCreate(hasScheme ? expansion : "https://" + expansion, UriKind.Absolute, out var address) || address.Host.Length == 0) return false;
        return hasScheme || (address.UserInfo.Length == 0 && DomainName().IsMatch(address.Host));
    }

    public static string VocabularyKey(string spelling) =>
        IsShortcutReviewCandidate(spelling) ? spelling : WordKey(spelling);

    public static string WordKey(string word) =>
        string.Join(' ', word.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    public static (DictionaryEntryKind Kind, string Word) KeyOf(DictionaryEntryRecord entry) =>
        (entry.Kind, entry.IsShortcut ? WordKey(entry.Phrase) : VocabularyKey(entry.TargetWord));

    private static JsonElement EntriesOf(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array) return root;
        if (Find(root, "custom_words") is { ValueKind: JsonValueKind.Array } configured) return configured;
        var document = Find(root, "data") ?? root;
        if (document.ValueKind == JsonValueKind.Array) return document;
        if (Find(document, "version") is { } version && version.GetInt32() != SupportedWindowsVersion)
        {
            throw new InvalidDataException($"Dictionary format version {version.GetInt32()} is not supported.");
        }

        return Find(document, "entries") is { ValueKind: JsonValueKind.Array } entries
            ? entries
            : throw new InvalidDataException(InvalidFile);
    }

    private static DictionaryEntryRecord ReadEntry(JsonElement element)
    {
        var isPortable = Find(element, "word") is not null;
        var phrase = Text(element, isPortable ? "word" : "phrase") ?? throw new InvalidDataException(InvalidFile);
        var replacement = Text(element, "replacement");
        var isShortcut = Text(element, "kind") is { } kind
            ? kind.Equals(nameof(DictionaryEntryKind.Shortcut), StringComparison.OrdinalIgnoreCase)
            : isPortable && replacement == "";
        var threshold = (Find(element, "matching_threshold") ?? Find(element, "matchingThreshold")) is { ValueKind: JsonValueKind.Number } number
            ? number.GetDouble()
            : DictionaryEntryRecord.DefaultMatchingThreshold;
        return new DictionaryEntryRecord
        {
            Id = Text(element, "id") is { Length: > 0 } id ? id : NewId(),
            Phrase = phrase,
            Replacement = replacement ?? "",
            Kind = isShortcut ? DictionaryEntryKind.Shortcut : DictionaryEntryKind.Vocabulary,
            Aliases = Find(element, "aliases") is { ValueKind: JsonValueKind.Array } aliases
                ? aliases.EnumerateArray().Where(alias => alias.ValueKind == JsonValueKind.String).Select(alias => alias.GetString()!).ToList()
                : [],
            MatchingThreshold = Math.Clamp(threshold, DictionaryCorrectionService.MinimumThreshold, DictionaryCorrectionService.MaximumThreshold),
            ImportSource = (Text(element, "import_source") ?? Text(element, "importSource"))?.Trim() is { Length: > 0 } source ? source : null,
            IsEnabled = (Find(element, "is_enabled") ?? Find(element, "isEnabled")) is not { ValueKind: JsonValueKind.False }
        };
    }

    private static void WriteEntry(Utf8JsonWriter writer, DictionaryEntryRecord entry)
    {
        writer.WriteStartObject();
        if (entry.Aliases.Count > 0)
        {
            writer.WriteStartArray("aliases");
            foreach (var alias in entry.Aliases) writer.WriteStringValue(alias);
            writer.WriteEndArray();
        }

        if (entry.ImportSource is not null) writer.WriteString("import_source", entry.ImportSource);
        if (!entry.IsEnabled) writer.WriteBoolean("is_enabled", false);
        writer.WriteString("kind", entry.IsShortcut ? "shortcut" : "vocabulary");
        if (!entry.IsShortcut) writer.WriteNumber("matching_threshold", entry.MatchingThreshold);
        if (entry.IsShortcut || entry.Replacement.Length > 0) writer.WriteString("replacement", entry.Replacement);
        writer.WriteString("word", entry.Phrase);
        writer.WriteEndObject();
    }

    private static string? Text(JsonElement element, string name) =>
        Find(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static JsonElement? Find(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        }

        return null;
    }

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.\-]*://")]
    private static partial Regex Scheme();

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailAddress();

    [GeneratedRegex(@"^(?:[\p{L}\p{N}](?:[\p{L}\p{N}-]*[\p{L}\p{N}])?\.)+[\p{L}]{2,}\.?$")]
    private static partial Regex DomainName();
}
