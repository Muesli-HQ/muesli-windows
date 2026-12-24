using System.Globalization;
using System.Text.Json;

namespace Muesli.Windows.Services;

public sealed record MeetingPerson(
    string Id,
    string Name,
    IReadOnlyList<string> Emails,
    IReadOnlyList<string> MeetingIds)
{
    public string? Email => Emails.Count == 0 ? null : Emails[0];

    public bool Matches(string query) => query
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        .All(term => Emails.Append(Name).Any(value => CultureInfo.CurrentCulture.CompareInfo.IndexOf(
            value, term, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0));
}

public sealed record DuplicateMeetingPeople(MeetingPerson First, MeetingPerson Second, string SharedEmail);

public sealed record MeetingPeopleMerge(
    string Id,
    string TargetId,
    string SourceId,
    string TargetName,
    string SourceName,
    DateTimeOffset MergedAt);

public sealed record MeetingPeopleDirectory(
    IReadOnlyList<MeetingPerson> People,
    IReadOnlyList<DuplicateMeetingPeople> Duplicates,
    IReadOnlyList<MeetingPeopleMerge> Merges);

public static class MeetingPeople
{
    public static string MergesPathFor(string profileRoot) => Path.Combine(profileRoot, "meeting-people-merges.json");

    public static string IdentityOf(MeetingParticipant participant) =>
        $"{participant.Name.Trim().ToUpperInvariant()}|{(participant.Email ?? "").Trim().ToUpperInvariant()}";

    public static MeetingPeopleDirectory Read(string profileRoot, IReadOnlySet<string> meetingIds)
    {
        lock (MeetingParticipants.Gate)
        {
            var merges = ReadMerges(profileRoot);
            var all = MeetingParticipants.ReadAll(profileRoot);
            var people = Collect(all, merges, meetingIds);
            var used = IdentitiesInUse(all, merges);
            return new MeetingPeopleDirectory(
                people,
                Duplicates(people),
                merges.Where(merge => used.Contains(merge.SourceId)).OrderByDescending(merge => merge.MergedAt).ToList());
        }
    }

    public static void Merge(string profileRoot, MeetingPerson target, MeetingPerson source)
    {
        lock (MeetingParticipants.Gate)
        {
            var merges = ReadMergesForChange(profileRoot);
            var sharesEmail = target.Emails.Intersect(source.Emails, StringComparer.OrdinalIgnoreCase).Any();
            var bothCurrent = RootOf(target.Id, merges) == target.Id && RootOf(source.Id, merges) == source.Id;
            if (target.Id == source.Id || !sharesEmail || !bothCurrent)
                throw new InvalidOperationException("These people changed. Review them again before merging.");
            merges.Add(new MeetingPeopleMerge(
                Guid.NewGuid().ToString("N"), target.Id, source.Id, target.Name, source.Name, DateTimeOffset.UtcNow));
            WriteMerges(profileRoot, merges);
        }
    }

    public static void UndoMerge(string profileRoot, string mergeId)
    {
        lock (MeetingParticipants.Gate)
        {
            var merges = ReadMergesForChange(profileRoot);
            if (merges.RemoveAll(merge => merge.Id == mergeId) > 0) WriteMerges(profileRoot, merges);
        }
    }

    public static void Delete(string profileRoot, string personId)
    {
        lock (MeetingParticipants.Gate)
        {
            var merges = ReadMergesForChange(profileRoot);
            var all = MeetingParticipants.ReadAllForChange(profileRoot);
            foreach (var (meetingId, participants) in all.ToList())
            {
                var kept = participants.Where(person => RootOf(IdentityOf(person), merges) != personId).ToList();
                if (kept.Count == 0) all.Remove(meetingId);
                else all[meetingId] = kept;
            }
            MeetingParticipants.WriteAll(profileRoot, all);
            Forget(profileRoot, all, merges);
        }
    }

    internal static void ForgetUnused(string profileRoot, IReadOnlyDictionary<string, List<MeetingParticipant>> all)
    {
        if (File.Exists(MergesPathFor(profileRoot))) Forget(profileRoot, all, ReadMerges(profileRoot));
    }

    internal static void Clear(string profileRoot) => LocalJsonFile.Delete(MergesPathFor(profileRoot));

    private static void Forget(
        string profileRoot,
        IReadOnlyDictionary<string, List<MeetingParticipant>> all,
        List<MeetingPeopleMerge> merges)
    {
        var used = IdentitiesInUse(all, merges);
        if (merges.RemoveAll(merge => !used.Contains(merge.SourceId)) > 0) WriteMerges(profileRoot, merges);
    }

    private static List<MeetingPerson> Collect(
        IReadOnlyDictionary<string, List<MeetingParticipant>> all,
        IReadOnlyList<MeetingPeopleMerge> merges,
        IReadOnlySet<string> meetingIds) =>
        all.Where(entry => meetingIds.Contains(entry.Key))
            .SelectMany(entry => entry.Value.Select(person => (MeetingId: entry.Key, Person: person, Identity: IdentityOf(person))))
            .GroupBy(item => RootOf(item.Identity, merges), StringComparer.Ordinal)
            .Select(group => new MeetingPerson(
                group.Key,
                group.FirstOrDefault(item => item.Identity == group.Key).Person?.DisplayName
                    ?? merges.LastOrDefault(merge => merge.TargetId == group.Key)?.TargetName
                    ?? group.First().Person.DisplayName,
                group.OrderByDescending(item => item.Identity == group.Key)
                    .Select(item => item.Person.Email)
                    .OfType<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                group.Select(item => item.MeetingId).Distinct(StringComparer.Ordinal).ToList()))
            .OrderBy(person => person.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(person => person.Id, StringComparer.Ordinal)
            .ToList();

    private static List<DuplicateMeetingPeople> Duplicates(IReadOnlyList<MeetingPerson> people)
    {
        var duplicates = new List<DuplicateMeetingPeople>();
        var byEmail = people
            .SelectMany((person, order) => person.Emails.Select(email => (email, person, order)))
            .GroupBy(item => item.email, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<(string, string)>();
        foreach (var sharing in byEmail)
        {
            var owners = sharing.OrderBy(item => item.order).ToList();
            for (var first = 0; first < owners.Count; first++)
                for (var second = first + 1; second < owners.Count; second++)
                    if (seen.Add((owners[first].person.Id, owners[second].person.Id)))
                        duplicates.Add(new(owners[first].person, owners[second].person, sharing.Key));
        }
        return duplicates;
    }

    private static string RootOf(string identity, IReadOnlyList<MeetingPeopleMerge> merges) =>
        PathFrom(identity, merges).Last();

    private static HashSet<string> IdentitiesInUse(
        IReadOnlyDictionary<string, List<MeetingParticipant>> all,
        IReadOnlyList<MeetingPeopleMerge> merges) =>
        all.Values.SelectMany(people => people)
            .SelectMany(person => PathFrom(IdentityOf(person), merges))
            .ToHashSet(StringComparer.Ordinal);

    private static List<string> PathFrom(string identity, IReadOnlyList<MeetingPeopleMerge> merges)
    {
        var path = new List<string> { identity };
        while (merges.FirstOrDefault(merge => merge.SourceId == path[^1]) is { } merge && !path.Contains(merge.TargetId))
            path.Add(merge.TargetId);
        return path;
    }

    private static List<MeetingPeopleMerge> ReadMerges(string profileRoot)
    {
        try
        {
            return ReadMergesForChange(profileRoot);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static List<MeetingPeopleMerge> ReadMergesForChange(string profileRoot) =>
        LocalJsonFile.ReadForChange<List<MeetingPeopleMerge>>(MergesPathFor(profileRoot));

    private static void WriteMerges(string profileRoot, List<MeetingPeopleMerge> merges) =>
        LocalJsonFile.Write(MergesPathFor(profileRoot), merges);
}

internal static class LocalJsonFile
{
    public const string DamagedSuffix = ".damaged";

    public static T ReadForChange<T>(string path) where T : new()
    {
        if (!File.Exists(path)) return new T();
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path)) ?? new T();
        }
        catch (JsonException)
        {
            File.Copy(path, path + DamagedSuffix, overwrite: true);
            return new T();
        }
    }

    public static void Delete(string path)
    {
        File.Delete(path);
        File.Delete(path + DamagedSuffix);
    }

    public static void Write<T>(string path, T value)
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value));
        File.Move(temporary, path, overwrite: true);
    }
}
