namespace Muesli.Windows.Services;

/// <summary>What a dictionary row means, and which rows may stand side by side.</summary>
public static class DictionaryEntryRules
{
    public const int MaxPhraseLength = 200;

    /// <summary>
    /// A vocabulary row that maps something heard to a different spelling. Windows has always stored
    /// corrections this way round, and those rows keep their exact shape.
    /// </summary>
    public static bool IsCorrection(DictionaryEntryRecord entry) =>
        entry.Kind == DictionaryEntryKind.Vocabulary && !string.IsNullOrWhiteSpace(entry.Replacement) &&
        entry.Replacement.Trim() != entry.Phrase.Trim();

    /// <summary>The text the entry writes.</summary>
    public static string Target(DictionaryEntryRecord entry) =>
        entry.Kind == DictionaryEntryKind.Shortcut ? entry.Replacement
        : IsCorrection(entry) ? entry.Replacement.Trim()
        : entry.Phrase.Trim();

    public static bool SamePhrase(string? left, string? right) => ExactPhrase.Key(left) == ExactPhrase.Key(right);

    /// <summary>True when the phrase can be said: one of punctuation alone can never match.</summary>
    public static bool IsSpeakable(string? phrase) => ExactPhrase.Create(phrase) is not null;

    /// <summary>The enabled shortcut that this phrase triggers, by its own phrase or by an alias.</summary>
    public static DictionaryEntryRecord? FindShortcut(IEnumerable<DictionaryEntryRecord> entries, string? phrase) =>
        entries.FirstOrDefault(entry => entry.IsEnabled && entry.Kind == DictionaryEntryKind.Shortcut && Claims(entry, phrase));

    public static bool Claims(DictionaryEntryRecord entry, string? phrase) =>
        SamePhrase(entry.Phrase, phrase) || HasAlias(entry, phrase);

    public static bool HasAlias(DictionaryEntryRecord entry, string? phrase) =>
        entry.Aliases.Any(alias => SamePhrase(alias, phrase));

    /// <summary>
    /// Why <paramref name="candidate"/> cannot be saved, or null. A clash that <paramref name="original"/>
    /// already had is left alone, so an older or imported row can still be edited.
    /// </summary>
    public static string? Validate(
        DictionaryEntryRecord candidate, DictionaryEntryRecord? original, IEnumerable<DictionaryEntryRecord> existing)
    {
        var shortcut = candidate.Kind == DictionaryEntryKind.Shortcut;
        if (string.IsNullOrWhiteSpace(candidate.Phrase))
            return shortcut ? "Enter the phrase you will say." : "Enter the spelling Muesli should use.";

        var phrases = candidate.Aliases.Prepend(candidate.Phrase).ToList();
        // Phrases the row already had under the same kind were accepted before.
        var accepted = original is not null && original.Kind == candidate.Kind ? original : null;
        for (var index = 0; index < phrases.Count; index++)
        {
            var phrase = phrases[index];
            if (accepted is not null && accepted.Aliases.Prepend(accepted.Phrase).Contains(phrase, StringComparer.Ordinal)) continue;
            if (phrase.Trim().Length > MaxPhraseLength || phrase.Trim().Any(char.IsControl))
                return $"Keep each phrase on one line, with at most {MaxPhraseLength} characters.";
            // A preferred spelling such as "→" is written, not heard; its aliases are what is said.
            var heard = shortcut || index > 0 || IsCorrection(candidate);
            if (heard && !IsSpeakable(phrase)) return $"“{phrase.Trim()}” cannot be spoken. Start with a letter or number.";
            if (phrases.Take(index).Any(earlier => SamePhrase(earlier, phrase))) return $"“{phrase.Trim()}” is listed twice.";
        }

        if (shortcut && candidate.Replacement.Length == 0 && accepted?.Replacement != "")
            return "Enter the text to insert.";

        foreach (var phrase in phrases)
        {
            if (accepted is not null && Claims(accepted, phrase)) continue;
            if (existing.FirstOrDefault(entry => entry.Id != candidate.Id && Claims(entry, phrase)) is not { } other) continue;
            var said = phrase.Trim();
            if (other.Kind == DictionaryEntryKind.Vocabulary)
                return IsCorrection(other) || !SamePhrase(other.Phrase, phrase)
                    ? $"“{said}” is already in Words, written as “{Target(other)}”. Edit or delete that word first."
                    : $"“{said}” is already in Words. Edit or delete that word first.";
            return SamePhrase(other.Phrase, phrase)
                ? $"“{said}” is already a voice shortcut. Edit or delete that shortcut first."
                : $"“{said}” already triggers the voice shortcut “{other.Phrase.Trim()}”. Edit or delete that shortcut first.";
        }

        return null;
    }

    /// <summary>
    /// Phrases that more than one entry claims and at least one of them is a shortcut. Imported files
    /// may contain them; the shortcut (the first of several) is used in dictation.
    /// </summary>
    public static IReadOnlyList<string> AmbiguousShortcuts(IEnumerable<DictionaryEntryRecord> entries) =>
        entries.Where(entry => entry.IsEnabled)
            .SelectMany(entry => entry.Aliases.Prepend(entry.Phrase)
                .DistinctBy(ExactPhrase.Key)
                .Select(phrase => (Key: ExactPhrase.Key(phrase), Phrase: phrase.Trim(), entry.Kind)))
            .Where(item => item.Key.Length > 0)
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .Where(group => group.Count() > 1 && group.Any(item => item.Kind == DictionaryEntryKind.Shortcut))
            .Select(group => group.First(item => item.Kind == DictionaryEntryKind.Shortcut).Phrase)
            .ToList();
}
