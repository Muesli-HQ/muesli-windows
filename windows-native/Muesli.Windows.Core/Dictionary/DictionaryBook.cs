namespace Muesli.Windows.Services;

public sealed record DictionarySaveResult(
    IReadOnlyList<DictionaryEntryRecord> Entries,
    DictionaryEntryRecord? Saved,
    string? Error = null);

public static class DictionaryBook
{
    public const string ChangedElsewhere = "This entry changed while it was open. Reopen it to edit the latest version.";

    public static bool IsAwaitingReview(DictionaryEntryRecord entry) =>
        entry.IsSpellingPair && DictionaryExchangeService.IsShortcutReviewCandidate(entry.Replacement);

    public static IReadOnlyList<DictionaryEntryRecord> Reviews(IReadOnlyList<DictionaryEntryRecord> stored)
    {
        var triggers = stored.Where(entry => entry.IsShortcut)
            .SelectMany(entry => entry.Aliases.Prepend(entry.Phrase))
            .Select(DictionaryExchangeService.WordKey)
            .ToHashSet(StringComparer.Ordinal);
        return stored.Where(entry => IsAwaitingReview(entry) && !triggers.Contains(DictionaryExchangeService.WordKey(entry.Phrase))).ToList();
    }

    public static IReadOnlyList<DictionaryEntryRecord> Settle(IReadOnlyList<DictionaryEntryRecord> stored)
    {
        var reviews = Reviews(stored);
        return [.. DictionaryExchangeService.GroupSpellingPairs(stored.Where(entry => !reviews.Contains(entry))), .. reviews];
    }

    public static DictionarySaveResult Save(
        IReadOnlyList<DictionaryEntryRecord> stored, DictionaryEntryRecord draft, DictionaryEntryRecord? original = null)
    {
        var entries = Settle(stored).ToList();
        var entry = draft.AsPreferredSpelling();
        if (original is null)
        {
            if (!draft.IsSpellingPair && DuplicateMessage(entries, entry) is { } duplicate) return new(stored, null, duplicate);
            entries = draft.IsSpellingPair
                ? AddSpelling(entries, entry.Phrase, entry.Aliases, entry).ToList()
                : [.. entries, entry];
            return new(entries, Holding(entries, entry));
        }

        var index = entries.FindIndex(item => item.Id == original.Id);
        if (index < 0 || !SameEntry(entries, entries[index], original)) return new(stored, null, ChangedElsewhere);
        var renamed = DictionaryExchangeService.KeyOf(entry) != DictionaryExchangeService.KeyOf(entries[index]);
        if (renamed && DuplicateMessage(entries, entry, original.Id) is { } clash) return new(stored, null, clash);
        entries[index] = entry with { Id = original.Id };
        return new(entries, entries[index]);
    }

    public static IReadOnlyList<DictionaryEntryRecord> Remove(IReadOnlyList<DictionaryEntryRecord> stored, string id)
    {
        var entries = Settle(stored);
        if (entries.FirstOrDefault(entry => entry.Id == id) is not { } removed) return stored;
        return removed.IsShortcut
            ? entries.Where(entry => entry.Id != id).ToList()
            : entries.Where(entry => entry.Id != id && !(IsAwaitingReview(entry) && entry.Replacement == removed.TargetWord)).ToList();
    }

    public static IReadOnlyList<DictionaryEntryRecord> MoveToWords(IReadOnlyList<DictionaryEntryRecord> stored, string id)
    {
        var entries = Settle(stored);
        var shortcut = entries.FirstOrDefault(entry => entry.Id == id && entry.IsShortcut);
        if (shortcut is null || string.IsNullOrWhiteSpace(shortcut.Replacement)) return stored;
        return AddSpelling(
            entries.Where(entry => entry.Id != id),
            shortcut.Replacement,
            [shortcut.Phrase, .. shortcut.Aliases],
            shortcut with { Phrase = shortcut.Replacement, Replacement = "", Aliases = [], Kind = DictionaryEntryKind.Vocabulary });
    }

    public static IReadOnlyList<DictionaryEntryRecord> ResolveReview(
        IReadOnlyList<DictionaryEntryRecord> stored, string id, bool addShortcut)
    {
        var pair = Reviews(stored).FirstOrDefault(entry => entry.Id == id);
        if (pair is null) return stored;
        var others = Settle(stored).Where(entry => entry.Id != id);
        if (!addShortcut) return AddSpelling(others, pair.Replacement, [pair.Phrase, .. pair.Aliases], pair.AsPreferredSpelling());

        var trigger = DictionaryExchangeService.WordKey(pair.Phrase);
        return
        [
            .. others.Select(entry => !entry.IsShortcut && entry.TargetWord == pair.Replacement ? Without(entry, trigger) : entry),
            pair with { Kind = DictionaryEntryKind.Shortcut, MatchingThreshold = DictionaryEntryRecord.DefaultMatchingThreshold }
        ];
    }

    public static IReadOnlyList<DictionaryEntryRecord> AcceptSpelling(
        IReadOnlyList<DictionaryEntryRecord> stored, string observed, string spelling)
    {
        if (IsPreferredWord(stored, observed) || IsCovered(stored, observed, spelling)) return stored;
        var target = DictionaryExchangeService.VocabularyKey(spelling);
        var heard = DictionaryExchangeService.WordKey(observed);
        var released = Settle(stored).Select(entry =>
            !entry.IsShortcut && DictionaryExchangeService.VocabularyKey(entry.TargetWord) != target ? Without(entry, heard) : entry);
        return AddSpelling(released, spelling, [observed], new DictionaryEntryRecord { Id = DictionaryExchangeService.NewId(), Phrase = spelling });
    }

    public static bool IsPreferredWord(IEnumerable<DictionaryEntryRecord> entries, string observed)
    {
        var heard = DictionaryExchangeService.WordKey(observed);
        return entries.Any(entry => !entry.IsShortcut && DictionaryExchangeService.WordKey(entry.TargetWord) == heard);
    }

    public static bool IsCovered(IEnumerable<DictionaryEntryRecord> entries, string observed, string spelling)
    {
        var target = DictionaryExchangeService.VocabularyKey(spelling);
        var heard = DictionaryExchangeService.WordKey(observed);
        return entries.Any(entry =>
            DictionaryExchangeService.VocabularyKey(entry.TargetWord) == target &&
            entry.Aliases.Prepend(entry.Phrase).Any(alias => DictionaryExchangeService.WordKey(alias) == heard));
    }

    private static string? DuplicateMessage(
        IEnumerable<DictionaryEntryRecord> entries, DictionaryEntryRecord entry, string? ignoredId = null)
    {
        var key = DictionaryExchangeService.KeyOf(entry);
        if (!entries.Any(item => item.Id != ignoredId && DictionaryExchangeService.KeyOf(item) == key)) return null;
        var name = entry.Phrase.Trim();
        return entry.IsShortcut
            ? $"You already have a shortcut for “{name}”."
            : $"“{name}” is already in your words. Edit it to add another spelling.";
    }

    private static IReadOnlyList<DictionaryEntryRecord> AddSpelling(
        IEnumerable<DictionaryEntryRecord> entries, string spelling, IEnumerable<string> aliases, DictionaryEntryRecord added)
    {
        var result = entries.ToList();
        var key = DictionaryExchangeService.VocabularyKey(spelling);
        var index = result.FindIndex(entry =>
            !entry.IsShortcut && !IsAwaitingReview(entry) && DictionaryExchangeService.VocabularyKey(entry.TargetWord) == key);
        if (index < 0)
        {
            index = result.Count;
            result.Add(added);
        }

        result[index] = result[index].WithAliases(aliases);
        return result;
    }

    private static bool SameEntry(
        IReadOnlyList<DictionaryEntryRecord> entries, DictionaryEntryRecord current, DictionaryEntryRecord original) =>
        current == original ||
        current.AsPreferredSpelling() == original ||
        DictionaryExchangeService.GroupSpellingPairs(entries).Any(entry => entry == original);

    private static DictionaryEntryRecord Holding(IReadOnlyList<DictionaryEntryRecord> entries, DictionaryEntryRecord entry) =>
        entries.FirstOrDefault(item => item.Id == entry.Id) ??
        entries.First(item => DictionaryExchangeService.KeyOf(item) == DictionaryExchangeService.KeyOf(entry));

    private static DictionaryEntryRecord Without(DictionaryEntryRecord entry, string aliasKey) =>
        entry.Aliases.Any(alias => DictionaryExchangeService.WordKey(alias) == aliasKey)
            ? entry with { Aliases = entry.Aliases.Where(alias => DictionaryExchangeService.WordKey(alias) != aliasKey).ToList() }
            : entry;
}
