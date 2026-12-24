namespace Muesli.Windows.Services;

/// <summary>
/// macOS <c>addDictionarySuggestion</c> / accept / dismiss: the rules for the suggestion list in
/// settings, kept pure so the page, the post-paste prompt and the tests share them.
/// </summary>
public static class DictionarySuggestionBook
{
    public const int MaxSuggestions = 50;
    public const int MaxDismissedKeys = 200;
    /// <summary>
    /// Records a detected correction. Returns the stored suggestion to prompt for, or null when the
    /// feature is off, the pair was ignored before, or it is already a dictionary entry.
    /// </summary>
    public static (MuesliSettings Settings, DictionarySuggestion? Prompt) Add(
        MuesliSettings settings, IReadOnlyList<DictionaryEntryRecord> words, DictionarySuggestion suggestion)
    {
        var observed = suggestion.Observed.Trim();
        var replacement = suggestion.Replacement.Trim();
        if (!settings.EnableDictionaryCorrectionPrompts || observed.Length == 0 || replacement.Length == 0 || observed == replacement)
        {
            return (settings, null);
        }

        var key = suggestion.Key;
        if (settings.DismissedDictionarySuggestionKeys.Contains(suggestion.DismissalKey) || IsSettled(words, observed, replacement))
        {
            return (settings, null);
        }

        var list = settings.DictionarySuggestions.ToList();
        var index = list.FindIndex(item => item.Key == key);
        DictionarySuggestion stored;
        if (index >= 0)
        {
            var existing = list[index];
            stored = existing with
            {
                OccurrenceCount = existing.OccurrenceCount + 1,
                AppContext = existing.AppContext.Length == 0 ? suggestion.AppContext : existing.AppContext
            };
            list.RemoveAt(index);
        }
        else
        {
            stored = new DictionarySuggestion(observed, replacement) { AppContext = suggestion.AppContext };
        }
        list.Insert(0, stored);
        return (settings with { DictionarySuggestions = list.Take(MaxSuggestions).ToList() }, stored);
    }

    /// <summary>Adds the correction as a dictionary entry (once) and clears it from the list.</summary>
    public static (MuesliSettings Settings, IReadOnlyList<DictionaryEntryRecord> Words) Accept(
        MuesliSettings settings, IReadOnlyList<DictionaryEntryRecord> words, DictionarySuggestion suggestion)
    {
        var key = suggestion.Key;
        return (settings with
        {
            DictionarySuggestions = settings.DictionarySuggestions.Where(item => item.Key != key).ToList(),
            DismissedDictionarySuggestionKeys = settings.DismissedDictionarySuggestionKeys.Where(item => item != suggestion.DismissalKey).ToList()
        }, DictionaryBook.AcceptSpelling(words, suggestion.Observed.Trim(), suggestion.Replacement.Trim()));
    }

    /// <summary>Ignore: removes the suggestion and never offers the same pair again.</summary>
    public static MuesliSettings Dismiss(MuesliSettings settings, DictionarySuggestion suggestion)
    {
        var key = suggestion.Key;
        var dismissed = settings.DismissedDictionarySuggestionKeys.Where(item => item != suggestion.DismissalKey).Append(suggestion.DismissalKey).TakeLast(MaxDismissedKeys).ToList();
        return settings with
        {
            DictionarySuggestions = settings.DictionarySuggestions.Where(item => item.Key != key).ToList(),
            DismissedDictionarySuggestionKeys = dismissed
        };
    }

    /// <summary>Whether a queued prompt is still worth showing.</summary>
    public static DictionarySuggestion? Pending(MuesliSettings settings, IReadOnlyList<DictionaryEntryRecord> words, string key) =>
        !settings.EnableDictionaryCorrectionPrompts
            ? null
            : settings.DictionarySuggestions.FirstOrDefault(item =>
                item.Key == key &&
                !settings.DismissedDictionarySuggestionKeys.Contains(item.DismissalKey) &&
                !IsSettled(words, item.Observed, item.Replacement));

    public static IReadOnlyList<DictionarySuggestion> Offered(MuesliSettings settings, IReadOnlyList<DictionaryEntryRecord> words) =>
        (settings.DictionarySuggestions ?? []).Where(item => !IsSettled(words, item.Observed, item.Replacement)).ToList();

    private static bool IsSettled(IReadOnlyList<DictionaryEntryRecord> words, string observed, string replacement) =>
        DictionaryBook.IsPreferredWord(words, observed) || DictionaryBook.IsCovered(words, observed, replacement);
}
