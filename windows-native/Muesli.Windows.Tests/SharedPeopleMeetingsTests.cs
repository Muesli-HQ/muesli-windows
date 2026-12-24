using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class SharedPeopleMeetingsTests
{
    [Fact]
    public void MeetingsAreListedNewestFirstWithThePeopleTheyShare()
    {
        var people = new MeetingPeopleDirectory(
            [
                new MeetingPerson("ada", "Ada", [], ["now", "old", "new"]),
                new MeetingPerson("sam", "Sam", [], ["now", "new"]),
                new MeetingPerson("lee", "Lee", [], ["old", "other"])
            ], [], []);
        var day = new DateTime(2026, 5, 1, 9, 0, 0, DateTimeKind.Utc);
        PersistedMeeting Meeting(string id, int days) => new() { Id = id, Title = id, CreatedAt = day.AddDays(days) };

        var shared = SharedPeopleMeetings.Find("now", people, [Meeting("now", 3), Meeting("old", 0), Meeting("new", 2), Meeting("other", 1)]);

        Assert.Equal(["new", "old"], shared.Select(meeting => meeting.Id));
        Assert.Equal(["Ada", "Sam"], shared[0].Names);
        Assert.Equal(["Ada"], shared[1].Names);
        Assert.StartsWith("Ada, Sam · ", shared[0].Detail);
        Assert.Empty(SharedPeopleMeetings.Find("alone", people, [Meeting("now", 3)]));
    }
}
