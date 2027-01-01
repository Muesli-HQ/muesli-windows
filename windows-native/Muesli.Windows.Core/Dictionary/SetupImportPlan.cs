namespace Muesli.Windows.Services;

public enum SetupImportStatus
{
    /// <summary>A new entry, or new spellings for a word muesli already knows.</summary>
    New,
    /// <summary>muesli already does this.</summary>
    AlreadyInMuesli,
    /// <summary>muesli does something else for this phrase; importing it replaces that.</summary>
    ReplacesEntry,
    /// <summary>The same entry is offered by another source, or twice by this one.</summary>
    Duplicate,
    /// <summary>Another source gives the same phrase a different result.</summary>
    ConflictsWithSource,
    /// <summary>Would give another word or shortcut a second meaning.</summary>
    SpokenConflict
}

/// <summary>One entry as the user reviews it.</summary>
/// <param name="Entry">What would be imported.</param>
/// <param name="Other">The current result in muesli, or the other source's name.</param>
public sealed record SetupImportItem(DictionaryEntryRecord Entry, SetupImportStatus Status, string Other = "")
{
    /// <summary>Everything except plain additions waits for the user's own choice.</summary>
    public bool SelectedByDefault => Status == SetupImportStatus.New;

    public bool NeedsReview => Status is SetupImportStatus.ReplacesEntry or SetupImportStatus.ConflictsWithSource or SetupImportStatus.SpokenConflict;

    /// <summary>Two items with the same trigger cannot both be imported.</summary>
    public string Trigger => $"{Entry.Kind}|{SetupImportPlan.Key(Entry.Phrase)}";

    /// <summary>All the user was shown. An item that differs in any of it needs a new review.</summary>
    public string Reviewed => string.Join('\u001f', [Entry.Kind.ToString(), Entry.Phrase, Entry.Replacement, Status.ToString(), Other, .. Entry.Aliases]);

    public string Badge => Status switch
    {
        SetupImportStatus.AlreadyInMuesli => "Already in muesli",
        SetupImportStatus.ReplacesEntry => $"Replaces muesli entry (→ {SetupImportPlan.OneLine(Other)})",
        SetupImportStatus.SpokenConflict => "Already used in Vocabulary. Edit that entry first.",
        SetupImportStatus.Duplicate => $"Also in {Other}",
        SetupImportStatus.ConflictsWithSource => $"Conflicts with {Other}",
        _ => ""
    };
}

public sealed record SetupImportResult(IReadOnlyList<DictionaryEntryRecord> Entries, int Added, int Updated, int Skipped)
{
    public string Summary => (Added, Updated) switch
    {
        (0, 0) => "Already up to date",
        (_, 0) => $"Added {Count(Added)}",
        (0, _) => $"Updated {Count(Updated)}",
        _ => $"Added {Count(Added)}, updated {Updated:N0}"
    };

    private static string Count(int entries) => entries == 1 ? "1 entry" : $"{entries:N0} entries";
}

/// <summary>
/// Compares another app's dictionary with muesli's and merges what the user picked (macOS
/// <c>ExternalShortcutConflictResolver</c> and <c>CustomWordDictionaryCodec.merge</c>). An entry
/// already in muesli changes only when the user picks an item marked as replacing it.
/// </summary>
public static class SetupImportPlan
{
    /// <summary>The spoken phrase as the matcher compares it: case and spacing do not matter.</summary>
    public static string Key(string? phrase) =>
        ExactPhrase.Key(phrase).ToLowerInvariant();

    // A shortcut may also be spoken by any of its aliases. Use the dictation matcher's
    // punctuation and whitespace rules here, including when comparing different sources.
    private static IEnumerable<string> Keys(DictionaryEntryRecord entry) =>
        entry.Aliases.Prepend(entry.Phrase).Select(Key).Distinct(StringComparer.Ordinal);

    public static bool Overlaps(DictionaryEntryRecord left, DictionaryEntryRecord right) =>
        Keys(left).Intersect(Keys(right), StringComparer.Ordinal).Any();

    /// <summary>A shortcut's text on one short line, for a list.</summary>
    public static string OneLine(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= 80 ? line : line[..79] + "…";
    }

    /// <param name="sources">The sources under review; the first one listed wins a phrase two of them have.</param>
    /// <returns>One list of items per source, in the same order.</returns>
    public static IReadOnlyList<IReadOnlyList<SetupImportItem>> Review(
        IReadOnlyList<DictionaryEntryRecord> existing,
        IReadOnlyList<(string Name, IReadOnlyList<DictionaryEntryRecord> Entries)> sources)
    {
        var winners = new Dictionary<string, (string Source, DictionaryEntryRecord Entry)>(StringComparer.Ordinal);
        return [.. sources.Select(source => (IReadOnlyList<SetupImportItem>)[.. source.Entries.Select(entry => Compare(source.Name, entry))])];

        SetupImportItem Compare(string source, DictionaryEntryRecord entry)
        {
            var (item, _) = SetupImportPlan.Compare(existing, entry);
            if (item.Status != SetupImportStatus.New) return item;
            foreach (var key in Keys(item.Entry))
            {
                if (!winners.TryGetValue(key, out var winner)) continue;
                var same = winner.Entry.Kind == item.Entry.Kind && Output(winner.Entry) == Output(item.Entry);
                return item with { Status = same ? SetupImportStatus.Duplicate : SetupImportStatus.ConflictsWithSource, Other = winner.Source };
            }
            foreach (var key in Keys(item.Entry)) winners[key] = (source, item.Entry);
            return item;
        }
    }

    /// <summary>Adds the picked entries. Entries already in muesli keep their id and their place.</summary>
    public static SetupImportResult Merge(IReadOnlyList<DictionaryEntryRecord> existing, IEnumerable<DictionaryEntryRecord> picked)
    {
        var entries = existing.ToList();
        var (added, updated, skipped) = (0, 0, 0);
        foreach (var entry in picked)
        {
            // Compared again with what this import has added so far.
            var (item, index) = Compare(entries, entry);
            if (item.Status is SetupImportStatus.AlreadyInMuesli or SetupImportStatus.SpokenConflict) skipped++;
            else if (index < 0)
            {
                entries.Add(item.Entry with { Id = Guid.NewGuid().ToString("N") });
                added++;
            }
            else
            {
                var current = entries[index];
                // Spellings heard for the old result only carry over when it is the same word, such as github and GitHub.
                var heard = Key(Output(current)) == Key(Output(item.Entry)) ? current.Aliases : [];
                entries[index] = item.Status == SetupImportStatus.ReplacesEntry
                    ? item.Entry with { Id = current.Id, Aliases = Combine(item.Entry.Phrase, heard, item.Entry.Aliases) }
                    : current with { Aliases = Combine(current.Phrase, current.Aliases, item.Entry.Aliases) };
                updated++;
            }
        }
        return new SetupImportResult(entries, added, updated, skipped);
    }

    /// <summary>What importing the entry would do, and the entry in muesli it would change (or -1).</summary>
    private static (SetupImportItem Item, int Index) Compare(IReadOnlyList<DictionaryEntryRecord> existing, DictionaryEntryRecord entry)
    {
        var key = Key(entry.Phrase);
        // Replacing a definition can be reviewed explicitly. Claiming an alias of another
        // definition or changing a word to a shortcut needs an edit in Dictionary instead.
        var occupied = existing.Any(current =>
            (current.Kind != entry.Kind || Key(current.Phrase) != key) &&
            (entry.Kind == DictionaryEntryKind.Shortcut ? Overlaps(current, entry) : Hears(current, entry.Phrase)));
        if (occupied)
            return (new SetupImportItem(entry, SetupImportStatus.SpokenConflict), -1);
        if (entry.Kind == DictionaryEntryKind.Shortcut)
        {
            var shortcut = Find(current => Key(current.Phrase) == key && current.Kind == DictionaryEntryKind.Shortcut);
            if (shortcut < 0)
                return (new SetupImportItem(entry, SetupImportStatus.New), -1);

            var current = existing[shortcut];
            if (Output(current) != entry.Replacement)
                return (new SetupImportItem(entry, SetupImportStatus.ReplacesEntry, Output(current)), shortcut);

            // A shortcut can gain a new way to say it without replacing the existing definition.
            var knownShortcut = entry.Aliases.All(alias => Hears(current, alias));
            return (new SetupImportItem(entry, knownShortcut ? SetupImportStatus.AlreadyInMuesli : SetupImportStatus.New), shortcut);
        }

        // A spelling muesli already hears as something else stays with that entry.
        var word = entry with
        {
            Aliases = [.. entry.Aliases.Where(alias => !existing.Any(current => Hears(current, alias) && Output(current) != entry.Phrase))]
        };
        var same = Find(current => current.Kind == DictionaryEntryKind.Vocabulary && Key(current.Phrase) == key);
        if (same >= 0 && Output(existing[same]) != entry.Phrase)
            return (new SetupImportItem(word, SetupImportStatus.ReplacesEntry, Output(existing[same])), same);

        var known = entry.Aliases.Count(alias => existing.Any(current => Hears(current, alias) && Output(current) == entry.Phrase));
        var isKnown = known == word.Aliases.Length && (same >= 0 || known > 0);
        return (new SetupImportItem(word, isKnown ? SetupImportStatus.AlreadyInMuesli : SetupImportStatus.New), same);

        int Find(Func<DictionaryEntryRecord, bool> matches)
        {
            for (var index = 0; index < existing.Count; index++)
                if (matches(existing[index])) return index;
            return -1;
        }
    }

    private static bool Hears(DictionaryEntryRecord entry, string alias) =>
        Key(entry.Phrase) == Key(alias) || (entry.Aliases ?? []).Any(heard => Key(heard) == Key(alias));

    /// <summary>What muesli writes for an entry; a word without a replacement is written as itself.</summary>
    private static string Output(DictionaryEntryRecord entry) =>
        string.IsNullOrWhiteSpace(entry.Replacement) ? entry.Phrase : entry.Replacement;

    /// <summary>The spellings of both lists once each, without the word itself.</summary>
    internal static string[] Combine(string word, IEnumerable<string>? first, IEnumerable<string>? second)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { "", Key(word) };
        return [.. (first ?? []).Concat(second ?? []).Where(alias => seen.Add(Key(alias)))];
    }
}
