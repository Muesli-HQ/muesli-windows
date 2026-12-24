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

    [System.Text.Json.Serialization.JsonPropertyName("AppContext")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchAppContextForMigration
    {
        get => null;
        init { if (string.IsNullOrEmpty(AppName) && value is not null) AppName = value.Split('|')[0].Trim(); }
    }

    public string Display => $"{Observed} → {Replacement}";
    [System.Text.Json.Serialization.JsonIgnore]
    public string Detail => AppName.Length == 0 ? $"Seen {OccurrenceCount}x" : $"Seen {OccurrenceCount}x | {AppName}";
}
