using System.Text.Json;

namespace Muesli.Windows.Services.Persistence;

/// <summary>Words, remembered corrections and voice shortcuts share one lossless record format.</summary>
public sealed class SqliteDictionaryRepository(MuesliDatabase database)
{
    public IReadOnlyList<DictionaryEntryRecord> List() => Read(null);

    /// <summary>
    /// The vocabulary rules for a phrase. Shortcuts are never returned: a remembered correction must
    /// not be able to rewrite one.
    /// </summary>
    public IReadOnlyList<DictionaryEntryRecord> FindPhrase(string phrase) =>
        Read(DictionaryCorrectionService.PhraseKey(phrase));

    private IReadOnlyList<DictionaryEntryRecord> Read(string? key) => database.Read(connection =>
    {
        using var command = Db.Command(connection,
            "SELECT id, phrase, replacement, matching_threshold, kind, aliases_json, import_source, is_enabled FROM dictionary_entries " +
            (key is null ? "" : "WHERE phrase_key = $key AND kind = 'vocabulary' ") + "ORDER BY sort_order, id;");
        if (key is not null) command.Bind("$key", key);
        using var reader = command.ExecuteReader();
        var result = new List<DictionaryEntryRecord>();
        while (reader.Read()) result.Add(new DictionaryEntryRecord
        {
            Id = reader.GetString(0), Phrase = reader.GetString(1), Replacement = reader.GetString(2),
            MatchingThreshold = reader.GetDouble(3),
            Kind = PersistenceEnums.DictionaryKind(reader.GetString(4)),
            Aliases = ReadAliases(reader.GetString(5)),
            ImportSource = reader.Text(6),
            IsEnabled = reader.GetInt64(7) != 0
        });
        return result;
    });

    public void Upsert(DictionaryEntryRecord entry, int? sortOrder = null)
    {
        Validate([entry]);
        database.Write(connection =>
        {
            using var command = Db.Command(connection, """
                INSERT INTO dictionary_entries (id, phrase, phrase_key, replacement, matching_threshold, sort_order,
                    kind, aliases_json, import_source, is_enabled)
                VALUES ($id, $phrase, $key, $replacement, $threshold,
                    COALESCE($order, (SELECT sort_order FROM dictionary_entries WHERE id = $id),
                        (SELECT COALESCE(MAX(sort_order), -1) + 1 FROM dictionary_entries)),
                    $kind, $aliases, $source, $enabled)
                ON CONFLICT(id) DO UPDATE SET phrase = excluded.phrase, phrase_key = excluded.phrase_key,
                    replacement = excluded.replacement, matching_threshold = excluded.matching_threshold,
                    sort_order = excluded.sort_order, kind = excluded.kind, aliases_json = excluded.aliases_json,
                    import_source = excluded.import_source, is_enabled = excluded.is_enabled;
                """);
            command.Bind("$id", entry.Id).Bind("$phrase", entry.Phrase)
                .Bind("$key", DictionaryCorrectionService.PhraseKey(entry.Phrase))
                .Bind("$replacement", entry.Replacement).Bind("$order", (long?)sortOrder)
                .Bind("$kind", PersistenceEnums.ToStorage(entry.Kind))
                .Bind("$aliases", JsonSerializer.Serialize(entry.Aliases))
                .Bind("$source", entry.ImportSource)
                .Bind("$enabled", entry.IsEnabled);
            command.Parameters.AddWithValue("$threshold", entry.MatchingThreshold);
            command.ExecuteNonQuery();
        });
    }

    public bool Delete(string id) => database.Write(connection =>
        Db.Command(connection, "DELETE FROM dictionary_entries WHERE id = $id;").Bind("$id", id).Execute() > 0);

    /// <summary>Compatibility with the dictionary editor's complete-list save; only changed rows are written.</summary>
    public void Replace(IReadOnlyList<DictionaryEntryRecord> entries)
    {
        Validate(entries);
        using var transaction = database.BeginTransaction();
        var old = List();
        var incoming = entries.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in old.Where(entry => !incoming.Contains(entry.Id))) Delete(entry.Id);
        var oldById = old.Select((entry, index) => (entry, index)).ToDictionary(x => x.entry.Id);
        for (var index = 0; index < entries.Count; index++)
            if (!oldById.TryGetValue(entries[index].Id, out var previous) ||
                previous.entry != entries[index] || previous.index != index)
                Upsert(entries[index], index);
        transaction.Commit();
    }

    internal static void Validate(IReadOnlyList<DictionaryEntryRecord> entries)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
            if (entry is null || string.IsNullOrWhiteSpace(entry.Id) || !ids.Add(entry.Id) ||
                entry.Phrase is null || entry.Replacement is null || !double.IsFinite(entry.MatchingThreshold) ||
                !Enum.IsDefined(entry.Kind) || entry.Aliases.Any(string.IsNullOrWhiteSpace))
                throw new PersistenceException("Dictionary data contains an invalid or duplicate identifier or value; nothing was imported.");
    }

    private static string[] ReadAliases(string json)
    {
        try
        {
            return (JsonSerializer.Deserialize<string?[]>(json) ?? []).Where(alias => !string.IsNullOrWhiteSpace(alias)).Select(alias => alias!).ToArray();
        }
        catch (JsonException)
        {
            // Every dictation reads the dictionary: one damaged row must not stop them all.
            return [];
        }
    }
}
