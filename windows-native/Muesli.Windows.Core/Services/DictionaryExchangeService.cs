using System.Text.Json;
using System.Text.Json.Nodes;

namespace Muesli.Windows.Services;

public sealed record DictionaryExchangeDocument(
    int Version,
    DateTimeOffset ExportedAtUtc,
    IReadOnlyList<DictionaryEntryRecord> Entries)
{
    public const int CurrentVersion = 1;
}

public sealed record DictionaryImportConflict(
    DictionaryEntryRecord Existing,
    DictionaryEntryRecord Incoming);

public sealed record DictionaryImportPreview(
    IReadOnlyList<DictionaryEntryRecord> Incoming,
    IReadOnlyList<DictionaryEntryRecord> Additions,
    IReadOnlyList<DictionaryImportConflict> Conflicts,
    IReadOnlyList<string> Errors)
{
    public bool IsValid => Errors.Count == 0;

    /// <summary>
    /// Phrases this import would give to a shortcut and to another entry as well. They are kept,
    /// because macOS allows them; in dictation the shortcut is used.
    /// </summary>
    public IReadOnlyList<string> Ambiguous { get; init; } = [];
}

/// <summary>
/// Versioned, lossless dictionary JSON exchange with validation before mutation. An export holds the
/// Windows document and, beside it, the <c>custom_words</c> array that Muesli for macOS imports.
/// </summary>
public sealed class DictionaryExchangeService
{
    private static readonly JsonSerializerOptions ImportJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };
    private readonly AtomicJsonFile _json;

    public DictionaryExchangeService(Action<string>? report = null) => _json = new AtomicJsonFile(report);

    public void Export(string path, IEnumerable<DictionaryEntryRecord> entries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(entries);
        var exported = entries.ToList();
        var document = new DictionaryExchangeDocument(
            DictionaryExchangeDocument.CurrentVersion,
            DateTimeOffset.UtcNow,
            exported);
        _json.Save(Path.GetFullPath(path), document, AtomicJsonSaveMode.Recoverable, new Dictionary<string, JsonElement>
        {
            ["custom_words"] = JsonSerializer.SerializeToElement(new JsonArray(exported.Select(ToCustomWord).ToArray<JsonNode?>()))
        });
    }

    public DictionaryImportPreview PreviewImport(
        string path,
        IEnumerable<DictionaryEntryRecord> existing)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(existing);
        DictionaryExchangeDocument? document = null;
        IReadOnlyList<DictionaryEntryRecord>? customWords = null;
        try
        {
            using var stream = File.OpenRead(Path.GetFullPath(path));
            using var json = JsonDocument.Parse(stream);
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                customWords = ParseCustomWords(root);
            }
            else if (root.ValueKind == JsonValueKind.Object && TryGetProperty(root, "data", out var data))
            {
                // Before custom_words: a Windows export holds both, and this one is lossless.
                if (!TryGetProperty(root, "schemaVersion", out var schema) ||
                    !schema.TryGetInt32(out var version) ||
                    version != AtomicJsonFile.CurrentSchemaVersion)
                {
                    return new([], [], [], ["The dictionary file has an unsupported envelope version."]);
                }
                document = data.Deserialize<DictionaryExchangeDocument>(ImportJsonOptions);
            }
            else if (root.ValueKind == JsonValueKind.Object && TryGetProperty(root, "custom_words", out var words))
            {
                customWords = ParseCustomWords(words);
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                document = root.Deserialize<DictionaryExchangeDocument>(ImportJsonOptions);
            }

            if (document?.Entries is { } parsed && parsed.Any(entry => entry is null))
                throw new JsonException("Dictionary entries must be objects.");
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return new([], [], [], [$"The dictionary file has invalid content: {exception.Message}"]);
        }
        if (document is null && customWords is null)
        {
            return new([], [], [], ["The dictionary file has an unsupported format."]);
        }

        var errors = new List<string>();
        if (document is not null && document.Version != DictionaryExchangeDocument.CurrentVersion)
        {
            errors.Add($"Dictionary format version {document.Version} is not supported.");
        }

        var incoming = (document?.Entries ?? customWords ?? []).Select(Clean).ToList();
        foreach (var duplicate in incoming
                     .Where(entry => !string.IsNullOrWhiteSpace(entry.Phrase))
                     .GroupBy(Key)
                     .Where(group => group.Count() > 1)
                     .Select(group => group.First())
                     .OrderBy(entry => entry.Phrase, StringComparer.OrdinalIgnoreCase))
        {
            errors.Add($"The import contains duplicate {(duplicate.Kind == DictionaryEntryKind.Shortcut ? "shortcut" : "phrase")} '{duplicate.Phrase.Trim()}'.");
        }

        for (var index = 0; index < incoming.Count; index++)
        {
            var entry = incoming[index];
            if (string.IsNullOrWhiteSpace(entry.Id)) errors.Add($"Entry {index + 1} has no id.");
            if (string.IsNullOrWhiteSpace(entry.Phrase)) errors.Add($"Entry {index + 1} has no phrase.");
            if (!Enum.IsDefined(entry.Kind)) errors.Add($"Entry {index + 1} has an unknown kind.");
            if (!double.IsFinite(entry.MatchingThreshold) || entry.MatchingThreshold is < 0 or > 1)
            {
                errors.Add($"Entry {index + 1} has an invalid matching threshold.");
            }
        }

        var current = existing.ToList();
        var existingByPhrase = current
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Phrase))
            .GroupBy(Key)
            .ToDictionary(group => group.Key, group => group.First());
        var additions = new List<DictionaryEntryRecord>();
        var conflicts = new List<DictionaryImportConflict>();
        foreach (var entry in incoming)
        {
            if (!existingByPhrase.TryGetValue(Key(entry), out var known))
            {
                additions.Add(entry);
            }
            else if (Comparable(Combine(known, entry)) != Comparable(known))
            {
                conflicts.Add(new DictionaryImportConflict(known, entry));
            }
        }

        var preview = new DictionaryImportPreview(incoming, additions, conflicts, errors);
        return !preview.IsValid ? preview : preview with
        {
            Ambiguous = DictionaryEntryRules.AmbiguousShortcuts(Merge(current, preview, replaceConflicts: true))
                .Except(DictionaryEntryRules.AmbiguousShortcuts(current), StringComparer.OrdinalIgnoreCase)
                .ToList()
        };
    }

    /// <summary>Apply a confirmed preview only while its original dictionary is still current.</summary>
    public static IReadOnlyList<DictionaryEntryRecord>? MergeReviewed(
        IReadOnlyList<DictionaryEntryRecord> atReview,
        IReadOnlyList<DictionaryEntryRecord> current,
        DictionaryImportPreview preview) =>
        atReview.SequenceEqual(current) ? Merge(current, preview, replaceConflicts: true) : null;

    public static IReadOnlyList<DictionaryEntryRecord> Merge(
        IEnumerable<DictionaryEntryRecord> existing,
        DictionaryImportPreview preview,
        bool replaceConflicts)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(preview);
        if (!preview.IsValid) throw new InvalidDataException("Invalid dictionary imports cannot be merged.");

        var merged = existing.ToList();
        if (replaceConflicts)
        {
            foreach (var conflict in preview.Conflicts)
            {
                var index = merged.FindIndex(entry => Key(entry) == Key(conflict.Existing));
                if (index < 0) continue;
                // An id in an older backup may since have gone to an entry renamed after the export.
                var taken = merged.Where((_, other) => other != index).Any(entry => entry.Id == conflict.Incoming.Id);
                merged[index] = Combine(merged[index], conflict.Incoming) with { Id = taken ? merged[index].Id : conflict.Incoming.Id };
            }
        }

        var ids = merged.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var addition in preview.Additions)
        {
            merged.Add(ids.Add(addition.Id) ? addition : addition with { Id = NewId(ids) });
        }
        return merged;
    }

    /// <summary>Words and shortcuts are separate lists, so the same phrase may be in both (macOS <c>EntryKey</c>).</summary>
    private static (DictionaryEntryKind Kind, string Phrase) Key(DictionaryEntryRecord entry) =>
        (entry.Kind, entry.Kind == DictionaryEntryKind.Shortcut ? ExactPhrase.Key(entry.Phrase) : entry.Phrase.Trim().ToUpperInvariant());

    /// <summary>The imported definition, without losing aliases or a source that only the existing row knows.</summary>
    private static DictionaryEntryRecord Combine(DictionaryEntryRecord existing, DictionaryEntryRecord incoming) => incoming with
    {
        Aliases = existing.Aliases.Concat(incoming.Aliases).DistinctBy(ExactPhrase.Key).ToArray(),
        ImportSource = incoming.ImportSource ?? existing.ImportSource
    };

    private static DictionaryEntryRecord Comparable(DictionaryEntryRecord entry) => entry with
    {
        Id = "",
        // A word whose replacement repeats it means the same as one without a replacement.
        Replacement = entry.Kind == DictionaryEntryKind.Vocabulary && !DictionaryEntryRules.IsCorrection(entry) ? "" : entry.Replacement,
        // Shortcuts have no threshold.
        MatchingThreshold = entry.Kind == DictionaryEntryKind.Shortcut ? 0 : entry.MatchingThreshold
    };

    /// <summary>Files may be edited by hand: nulls, blank aliases and repeats are dropped here.</summary>
    private static DictionaryEntryRecord Clean(DictionaryEntryRecord entry) => entry with
    {
        Id = entry.Id ?? "",
        Phrase = entry.Phrase ?? "",
        Replacement = entry.Replacement ?? "",
        Aliases = entry.Aliases.Where(alias => !string.IsNullOrWhiteSpace(alias)).Select(alias => alias.Trim()).DistinctBy(ExactPhrase.Key).ToArray(),
        ImportSource = string.IsNullOrWhiteSpace(entry.ImportSource) ? null : entry.ImportSource.Trim()
    };

    private static string NewId(HashSet<string> taken)
    {
        string id;
        do id = $"dictentry_{Guid.NewGuid():N}"; while (!taken.Add(id));
        return id;
    }

    private static JsonObject ToCustomWord(DictionaryEntryRecord entry)
    {
        var word = new JsonObject
        {
            ["id"] = entry.Id,
            ["kind"] = entry.Kind == DictionaryEntryKind.Shortcut ? "shortcut" : "vocabulary",
            ["word"] = entry.Phrase,
            ["matching_threshold"] = entry.MatchingThreshold
        };
        if (entry.Aliases.Length > 0) word["aliases"] = new JsonArray(entry.Aliases.Select(alias => (JsonNode?)alias).ToArray());
        // Left out for a plain word: macOS reads an empty replacement as "remove this phrase".
        if (entry.Kind == DictionaryEntryKind.Shortcut || DictionaryEntryRules.IsCorrection(entry)) word["replacement"] = entry.Replacement;
        if (entry.ImportSource is not null) word["import_source"] = entry.ImportSource;
        if (!entry.IsEnabled) word["is_enabled"] = false;
        return word;
    }

    /// <summary>Reads the macOS format, following <c>CustomWord.init(from:)</c>.</summary>
    private static IReadOnlyList<DictionaryEntryRecord> ParseCustomWords(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array)
            throw new JsonException("custom_words must be an array.");
        var entries = new List<DictionaryEntryRecord>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new JsonException("Dictionary entries must be objects.");
            var phrase = Text(item, "word")?.Trim() ?? "";
            if (phrase.Length == 0) continue;
            var replacement = Text(item, "replacement");
            var kind = Text(item, "kind") switch
            {
                "vocabulary" => DictionaryEntryKind.Vocabulary,
                "shortcut" => DictionaryEntryKind.Shortcut,
                // Files from before macOS had kinds: only an explicitly empty replacement, which
                // removes the phrase, was a shortcut. Everything else was vocabulary.
                null => replacement == "" ? DictionaryEntryKind.Shortcut : DictionaryEntryKind.Vocabulary,
                var other => throw new JsonException($"'{other}' is not a known dictionary entry kind.")
            };
            var id = Text(item, "id");
            var threshold = TryGetProperty(item, "matching_threshold", out var setting) ||
                            TryGetProperty(item, "matchingThreshold", out setting)
                ? setting.ValueKind == JsonValueKind.Null ? .85 : setting.GetDouble() : .85;
            entries.Add(new DictionaryEntryRecord
            {
                Id = string.IsNullOrWhiteSpace(id) ? $"dictentry_{Guid.NewGuid():N}" : id,
                Phrase = phrase,
                // A shortcut's text is literal, so its spacing stays. Without text it writes its own phrase.
                Replacement = kind == DictionaryEntryKind.Shortcut ? replacement ?? phrase : replacement?.Trim() ?? "",
                MatchingThreshold = Math.Clamp(threshold, .70, .95),
                Kind = kind,
                Aliases = Aliases(item),
                ImportSource = Text(item, "import_source"),
                IsEnabled = !TryGetProperty(item, "is_enabled", out var enabled) || enabled.ValueKind != JsonValueKind.False
            });
        }
        return entries;
    }

    private static string[] Aliases(JsonElement item)
    {
        if (!TryGetProperty(item, "aliases", out var aliases) || aliases.ValueKind == JsonValueKind.Null) return [];
        if (aliases.ValueKind != JsonValueKind.Array) throw new JsonException("aliases must be an array of phrases.");
        return aliases.EnumerateArray().Select(alias => alias.GetString() ?? "").ToArray();
    }

    /// <summary>Null when the property is absent or null; any other type than text is an error.</summary>
    private static string? Text(JsonElement item, string name) => TryGetProperty(item, name, out var value) ? value.GetString() : null;

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }
}
