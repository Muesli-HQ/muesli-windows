namespace Muesli.Windows.Services;

/// <param name="Observed">The word as it was pasted.</param>
/// <param name="Replacement">What the user corrected it to.</param>
/// <param name="ProducingRuleId">
/// The dictionary rule that turned the dictation into <paramref name="Observed"/>, when that could be
/// shown at the time; accepting the suggestion points that rule at the correction. Saved with the
/// suggestion so the Dictionary page's Add does the same as the card's.
/// </param>
public sealed record DictionarySuggestion(string Observed, string Replacement, string? ProducingRuleId = null)
{
    public string AppName { get; init; } = "";
    public int OccurrenceCount { get; init; } = 1;

    public string Display => $"{Observed} → {Replacement}";
    [System.Text.Json.Serialization.JsonIgnore]
    public string Detail => AppName.Length == 0 ? $"Seen {OccurrenceCount}x" : $"Seen {OccurrenceCount}x | {AppName}";
}

public static class DictionarySuggestionDetector
{
    public static IReadOnlyList<DictionarySuggestion> FromEdit(string original, string edited)
    {
        var before = Tokenize(original);
        var after = Tokenize(edited);
        if (before.Count == 0 || after.Count == 0 || before.Count != after.Count)
        {
            return [];
        }

        var suggestions = new List<DictionarySuggestion>();
        for (var index = 0; index < before.Count; index++)
        {
            if (string.Equals(before[index], after[index], StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (before[index].Length < 2 || after[index].Length < 2)
            {
                continue;
            }

            suggestions.Add(new DictionarySuggestion(before[index], after[index]));
        }

        return suggestions;
    }

    private static List<string> Tokenize(string value) =>
        (value ?? "")
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(token => token.Trim('"', '\'', '.', ',', ';', ':', '!', '?', '(', ')'))
            .Where(token => token.Length > 0)
            .ToList();
}
