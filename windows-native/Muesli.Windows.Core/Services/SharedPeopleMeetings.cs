using System.Globalization;

namespace Muesli.Windows.Services;

public sealed record SharedPeopleMeeting(string Id, string Title, DateTime CreatedAt, IReadOnlyList<string> Names)
{
    public string Detail => $"{string.Join(", ", Names)} · {MeetingBrowser.Timestamp(CreatedAt.ToLocalTime(), CultureInfo.CurrentCulture)}";
}

public static class SharedPeopleMeetings
{
    public static IReadOnlyList<SharedPeopleMeeting> Find(
        string meetingId,
        MeetingPeopleDirectory people,
        IReadOnlyList<PersistedMeeting> meetings) =>
        people.People
            .Where(person => person.MeetingIds.Contains(meetingId))
            .SelectMany(person => person.MeetingIds.Where(id => id != meetingId).Select(id => (Id: id, person.Name)))
            .GroupBy(item => item.Id, item => item.Name, StringComparer.Ordinal)
            .Join(meetings, group => group.Key, meeting => meeting.Id,
                (group, meeting) => new SharedPeopleMeeting(meeting.Id, meeting.Title, meeting.CreatedAt, group.ToList()))
            .OrderByDescending(meeting => meeting.CreatedAt)
            .ToList();
}
