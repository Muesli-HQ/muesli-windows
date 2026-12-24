using System.Text.Json;
using System.Text.Json.Serialization;

namespace Muesli.Windows.Services;

[JsonConverter(typeof(DictionaryEntryKindConverter))]
public enum DictionaryEntryKind
{
    Vocabulary,
    Shortcut
}

public sealed class DictionaryEntryKindConverter : JsonConverter<DictionaryEntryKind>
{
    public override DictionaryEntryKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var isShortcut = reader.TokenType == JsonTokenType.String &&
            nameof(DictionaryEntryKind.Shortcut).Equals(reader.GetString(), StringComparison.OrdinalIgnoreCase);
        reader.TrySkip();
        return isShortcut ? DictionaryEntryKind.Shortcut : DictionaryEntryKind.Vocabulary;
    }

    public override void Write(Utf8JsonWriter writer, DictionaryEntryKind value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

public sealed record DictionaryEntryRecord
{
    public const double DefaultMatchingThreshold = 0.85;

    public string Id { get; init; } = "";
    public string Phrase { get; init; } = "";
    public string Replacement { get; init; } = "";
    public double MatchingThreshold { get; init; } = DefaultMatchingThreshold;
    public DictionaryEntryKind Kind { get; init; }
    public IReadOnlyList<string> Aliases { get; init => field = value ?? []; } = [];
    public string? ImportSource { get; init; }
    public bool IsEnabled { get; init; } = true;

    [JsonIgnore]
    public bool IsShortcut => Kind == DictionaryEntryKind.Shortcut;

    [JsonIgnore]
    public string TargetWord => IsShortcut || Replacement.Length > 0 ? Replacement : Phrase;

    [JsonIgnore]
    public bool IsSpellingPair =>
        !IsShortcut &&
        !string.IsNullOrWhiteSpace(Phrase) &&
        !string.IsNullOrWhiteSpace(Replacement) &&
        !Phrase.Trim().Equals(Replacement.Trim(), StringComparison.OrdinalIgnoreCase);

    public DictionaryEntryRecord AsPreferredSpelling() => IsSpellingPair
        ? (this with { Phrase = Replacement, Replacement = "", Aliases = [] }).WithAliases([Phrase.Trim(), .. Aliases])
        : this;

    public DictionaryEntryRecord WithAliases(IEnumerable<string> additional)
    {
        var known = new HashSet<string>([Phrase, TargetWord, .. Aliases], StringComparer.OrdinalIgnoreCase);
        return this with { Aliases = [.. Aliases, .. additional.Where(known.Add)] };
    }

    public bool Equals(DictionaryEntryRecord? other) =>
        other is not null &&
        Id == other.Id &&
        Phrase == other.Phrase &&
        Replacement == other.Replacement &&
        MatchingThreshold.Equals(other.MatchingThreshold) &&
        Kind == other.Kind &&
        ImportSource == other.ImportSource &&
        IsEnabled == other.IsEnabled &&
        Aliases.SequenceEqual(other.Aliases, StringComparer.Ordinal);

    public override int GetHashCode() => HashCode.Combine(Id, Phrase, Replacement, MatchingThreshold, Kind, IsEnabled, Aliases.Count);
}
