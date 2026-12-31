namespace Muesli.Windows.Services;

/// <summary>
/// The dictionary editor's fields, in the terms macOS uses: a word is a preferred spelling and its
/// common mishearings; a shortcut is a spoken phrase, the text it inserts and alternate phrases.
/// Converting to and from the stored row lives here, so an edit never drops what it does not show.
/// </summary>
public sealed record DictionaryEntryDraft
{
    public DictionaryEntryKind Kind { get; init; }

    /// <summary>The preferred spelling of a word, or the phrase that triggers a shortcut.</summary>
    public string Phrase { get; init; } = "";

    /// <summary>The text a shortcut inserts. Unused for words.</summary>
    public string Replacement { get; init; } = "";

    /// <summary>Mishearings of a word, or other phrases that trigger the shortcut.</summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];

    /// <summary>Words only.</summary>
    public double MatchingThreshold { get; init; } = 0.85;

    public bool IsEnabled { get; init; } = true;

    public static DictionaryEntryDraft From(DictionaryEntryRecord entry)
    {
        // An older correction is stored heard-first ("museli" writes "Muesli"); the editor shows the
        // spelling first and lists what was heard as a mishearing.
        var correction = DictionaryEntryRules.IsCorrection(entry);
        return new DictionaryEntryDraft
        {
            Kind = entry.Kind,
            Phrase = correction ? entry.Replacement : entry.Phrase,
            Replacement = entry.Kind == DictionaryEntryKind.Shortcut ? entry.Replacement : "",
            Aliases = correction ? [entry.Phrase, .. entry.Aliases] : entry.Aliases,
            MatchingThreshold = entry.MatchingThreshold,
            IsEnabled = entry.IsEnabled
        };
    }

    /// <summary>
    /// Saves this draft into a copy of <paramref name="entries"/>. Returns the new list, or the reason
    /// it was refused. <paramref name="original"/> is the row the editor opened, null for a new one.
    /// </summary>
    public (IReadOnlyList<DictionaryEntryRecord>? Entries, string? Error) Save(
        IReadOnlyList<DictionaryEntryRecord> entries, DictionaryEntryRecord? original)
    {
        var index = -1;
        if (original is not null)
        {
            index = entries.ToList().FindIndex(entry => entry.Id == original.Id);
            // Accepting a suggestion or an import can change the row while its editor is open.
            if (index < 0 || entries[index] != original)
                return (null, "This entry changed while you were editing it. Close the editor and open it again.");
        }

        if (string.IsNullOrWhiteSpace(Phrase))
            return (null, Kind == DictionaryEntryKind.Shortcut ? "Enter the phrase you will say." : "Enter the spelling Muesli should use.");
        var record = ToRecord(original);
        if (DictionaryEntryRules.Validate(record, original, entries) is { } error) return (null, error);
        var updated = entries.ToList();
        if (index >= 0) updated[index] = record;
        else updated.Add(record);
        return (updated, null);
    }

    /// <summary>
    /// Moves a row to the other section without changing its text. The user asks for this; Muesli
    /// never decides by itself that an older correction was meant as a shortcut.
    /// </summary>
    public static (IReadOnlyList<DictionaryEntryRecord>? Entries, string? Error) Move(
        IReadOnlyList<DictionaryEntryRecord> entries, string id)
    {
        var index = entries.ToList().FindIndex(entry => entry.Id == id);
        if (index < 0) return (null, "This entry no longer exists.");
        var original = entries[index];
        if (!CanMove(original)) return (null, "This entry cannot be moved.");
        var moved = original with
        {
            Kind = original.Kind == DictionaryEntryKind.Vocabulary ? DictionaryEntryKind.Shortcut : DictionaryEntryKind.Vocabulary
        };
        if (DictionaryEntryRules.Validate(moved, original, entries) is { } error) return (null, error);
        var updated = entries.ToList();
        updated[index] = moved;
        return (updated, null);
    }

    /// <summary>Only a row with text to write can be either kind, and a word is a single line.</summary>
    public static bool CanMove(DictionaryEntryRecord entry) =>
        entry.Kind == DictionaryEntryKind.Vocabulary
            ? DictionaryEntryRules.IsCorrection(entry)
            : !string.IsNullOrWhiteSpace(entry.Replacement) && !entry.Replacement.Any(char.IsControl);

    private DictionaryEntryRecord ToRecord(DictionaryEntryRecord? original)
    {
        var record = (original ?? new DictionaryEntryRecord { Id = Guid.NewGuid().ToString("N"), Kind = Kind }) with { IsEnabled = IsEnabled };
        var phrase = Phrase.Trim();
        // Rows typed before trimming existed keep their stored text until it is really edited.
        var aliases = Aliases.Where(alias => !string.IsNullOrWhiteSpace(alias))
            .Select(alias => original is not null && original.Aliases.Prepend(original.Phrase).Contains(alias, StringComparer.Ordinal) ? alias : alias.Trim())
            .ToArray();
        if (Kind == DictionaryEntryKind.Shortcut)
        {
            return record with
            {
                Phrase = Keep(original?.Phrase, phrase),
                Replacement = original is not null && LineFeeds(original.Replacement) == LineFeeds(Replacement)
                    ? original.Replacement
                    : LineFeeds(Replacement),
                Aliases = aliases
            };
        }

        record = record with { MatchingThreshold = Math.Clamp(MatchingThreshold, 0, 1) };
        if (original is null || !DictionaryEntryRules.IsCorrection(original) || aliases.Length == 0)
        {
            return record with
            {
                Phrase = Keep(original?.Phrase, phrase),
                // Older imports repeat the word here; it means the same as leaving it empty.
                Replacement = original is not null && !DictionaryEntryRules.IsCorrection(original) &&
                              original.Phrase.Trim() == phrase ? original.Replacement : "",
                Aliases = aliases
            };
        }

        // Still a correction: the phrase whose near misses are matched stays the same while it is listed.
        var heard = Array.IndexOf(aliases, original.Phrase) is var at and >= 0 ? at : 0;
        return record with
        {
            Phrase = aliases[heard],
            Replacement = Keep(original.Replacement, phrase),
            Aliases = [.. aliases[..heard], .. aliases[(heard + 1)..]]
        };
    }

    private static string Keep(string? stored, string edited) => stored?.Trim() == edited ? stored : edited;

    /// <summary>The WinUI text box ends lines with CR and Windows files with CRLF; rows and macOS use LF.</summary>
    private static string LineFeeds(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');
}
