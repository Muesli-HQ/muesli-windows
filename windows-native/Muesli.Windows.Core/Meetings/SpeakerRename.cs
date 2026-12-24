using System.Globalization;

namespace Muesli.Windows.Services;

public enum SpeakerSuggestionState
{
    Available,
    Current,
    InUse,
    Invalid
}

public sealed record SpeakerSuggestion(string Name, string? Email, bool IsInMeeting);

public sealed record SpeakerRename
{
    public const string CollisionError = "That speaker name is already used in this transcript.";
    private const CompareOptions LooseName = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;

    public required string Source { get; init; }
    public required string Current { get; init; }
    public IReadOnlyList<string> OtherLabels { get; init; } = [];
    public IReadOnlyList<SpeakerSuggestion> People { get; init; } = [];

    public bool IsRenamed => !string.Equals(Source, Current, StringComparison.Ordinal);
    public bool CanRevert => IsRenamed && !OtherLabels.Any(label => SameName(label, Source));
    public string InitialDraft => SpeakerTranscript.IsGenericLabel(Current) ? "" : Current;
    public string Placeholder => SpeakerTranscript.IsGenericLabel(Current) ? $"Name for {Current}" : "Speaker name";
    public string RevertLabel => $"Not {Current} (revert)";

    public static bool CanRename(string? sourceLabel) =>
        !string.IsNullOrWhiteSpace(sourceLabel) && !sourceLabel.Trim().Equals("You", StringComparison.OrdinalIgnoreCase);

    public static SpeakerRename For(
        string transcript,
        IReadOnlyDictionary<string, string> aliases,
        string source,
        IReadOnlyList<MeetingParticipant> participants,
        IReadOnlyList<MeetingPerson> knownPeople)
    {
        string Shown(string label) => aliases.TryGetValue(label, out var name) && !string.IsNullOrWhiteSpace(name) ? name.Trim() : label;
        var inMeeting = participants.Select(person => new SpeakerSuggestion(person.DisplayName, person.Email, true)).ToList();
        var elsewhere = knownPeople
            .Where(person => !inMeeting.Any(added => SamePerson(added, person)))
            .Select(person => new SpeakerSuggestion(person.Name, person.Email, false));
        return new SpeakerRename
        {
            Source = source,
            Current = Shown(source),
            OtherLabels = SpeakerTranscript.Labels(transcript, SpeakerAliasService.KnownLabels(aliases))
                .Where(label => !string.Equals(label, source, StringComparison.Ordinal))
                .Select(Shown)
                .Distinct(StringComparer.Ordinal)
                .ToList(),
            People = inMeeting.Concat(elsewhere)
                .Where(person => !SameName(person.Name, "You") && !SameName(person.Name, "Me"))
                .ToList()
        };
    }

    public string? Error(string draft) =>
        string.IsNullOrWhiteSpace(draft) ? null : SpeakerTranscript.LabelError(draft, Current) ?? Collision(draft);

    public bool CanApply(string draft)
    {
        var name = SpeakerTranscript.CleanLabel(draft);
        return name.Length > 0
            && !string.Equals(name, Current, StringComparison.Ordinal)
            && SpeakerTranscript.LabelError(draft, Current) is null
            && Collision(draft) is null;
    }

    public SpeakerSuggestionState StateOf(SpeakerSuggestion person)
    {
        if (SpeakerTranscript.LabelError(person.Name, Current) is not null) return SpeakerSuggestionState.Invalid;
        if (Collision(person.Name) is not null) return SpeakerSuggestionState.InUse;
        return CanApply(person.Name) ? SpeakerSuggestionState.Available : SpeakerSuggestionState.Current;
    }

    public IReadOnlyList<SpeakerSuggestion> Matching(string query)
    {
        var term = query.Trim();
        if (term.Length == 0) return People;
        var compare = CultureInfo.CurrentCulture.CompareInfo;
        return People
            .Where(person => compare.IndexOf(person.Name, term, LooseName) >= 0 || compare.IndexOf(person.Email ?? "", term, LooseName) >= 0)
            .OrderByDescending(person => compare.IsPrefix(person.Name, term, LooseName))
            .ToList();
    }

    public string? AddToPeopleLabel(string draft)
    {
        var name = SpeakerTranscript.CleanLabel(draft);
        if (!CanApply(draft) || SpeakerTranscript.IsGenericLabel(name)) return null;
        var matches = People.Where(person => SameName(person.Name, name)).ToList();
        if (matches.Any(person => person.IsInMeeting)) return null;
        return matches.Count == 1 ? "Also link to this meeting" : "Also add to People and this meeting";
    }

    public string? EmailFor(string draft)
    {
        var matches = People.Where(person => SameName(person.Name, SpeakerTranscript.CleanLabel(draft))).ToList();
        return matches.Count == 1 ? matches[0].Email : null;
    }

    private string? Collision(string draft)
    {
        var name = SpeakerTranscript.CleanLabel(draft);
        return !SameName(name, Current) && OtherLabels.Any(label => SameName(label, name)) ? CollisionError : null;
    }

    private static bool SamePerson(SpeakerSuggestion added, MeetingPerson person) =>
        added.Email is { } email && person.Emails.Contains(email, StringComparer.OrdinalIgnoreCase) || SameName(added.Name, person.Name);

    private static bool SameName(string first, string second) =>
        string.Compare(SpeakerTranscript.CleanLabel(first), SpeakerTranscript.CleanLabel(second), CultureInfo.InvariantCulture, LooseName) == 0;
}
