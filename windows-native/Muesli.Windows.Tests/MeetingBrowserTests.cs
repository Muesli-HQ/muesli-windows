using System.Collections.ObjectModel;
using System.Globalization;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class MeetingBrowserTests
{
    [Theory]
    [InlineData("dddd, MMMM d, yyyy", "h:mm tt", "Dec 5, 2026 at 3:07 PM")]
    [InlineData("dddd, d MMMM yyyy", "HH:mm", "5 Dec 2026 at 15:07")]
    [InlineData("dd MMMM yyyy", "HH:mm", "05 Dec 2026 at 15:07")]
    public void A_row_shows_the_date_in_the_locale_order_and_no_seconds(string longDate, string shortTime, string expected)
    {
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.DateTimeFormat.LongDatePattern = longDate;
        culture.DateTimeFormat.ShortTimePattern = shortTime;

        Assert.Equal(expected, MeetingBrowser.Timestamp(new DateTime(2026, 12, 5, 15, 7, 42), culture));
    }

    [Theory]
    [InlineData("MMMM d", "Dec 5")]
    [InlineData("d MMMM", "5 Dec")]
    public void A_short_day_follows_the_locale_order(string monthDay, string expected)
    {
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.DateTimeFormat.MonthDayPattern = monthDay;

        Assert.Equal(expected, MeetingBrowser.MonthDay(new DateTime(2026, 12, 5), culture));
    }

    [Fact]
    public void Every_culture_gives_a_date_without_a_weekday()
    {
        var friday = new DateTime(2026, 12, 4, 9, 30, 0);
        foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures)
                     .Where(culture => culture.Calendar is GregorianCalendar))
        {
            var label = MeetingBrowser.Timestamp(friday, culture);
            Assert.DoesNotContain(friday.ToString("dddd", culture), label, StringComparison.Ordinal);
            Assert.Contains("26", string.Concat(label.Select(DigitOrSelf)), StringComparison.Ordinal);
        }

        static string DigitOrSelf(char character) =>
            char.IsDigit(character) ? CharUnicodeInfo.GetDecimalDigitValue(character).ToString(CultureInfo.InvariantCulture) : character.ToString();
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(400, "1s")]
    [InlineData(45_000, "45s")]
    [InlineData(60_000, "1m")]
    [InlineData(59_600, "1m")]
    [InlineData(125_000, "2m 5s")]
    [InlineData(3_600_000, "1h 0m")]
    [InlineData(7_500_000, "2h 5m")]
    public void Durations_match_the_macos_labels(long milliseconds, string expected) =>
        Assert.Equal(expected, MeetingBrowser.Duration(milliseconds));

    [Fact]
    public void Only_a_meeting_worth_noticing_gets_a_badge()
    {
        Assert.Null(MeetingBrowser.StatusBadge(MeetingSessionState.Completed, recovered: false));
        Assert.Equal("Recovered", MeetingBrowser.StatusBadge(MeetingSessionState.Completed, recovered: true)?.Label);
        Assert.Equal(new MeetingStatusBadge("Needs attention", MeetingBadgeTone.Attention),
            MeetingBrowser.StatusBadge(MeetingSessionState.Failed, recovered: false));
        Assert.Equal(new MeetingStatusBadge("Processing", MeetingBadgeTone.Processing),
            MeetingBrowser.StatusBadge(MeetingSessionState.Finalizing, recovered: false));
        Assert.Equal(new MeetingStatusBadge("Recording", MeetingBadgeTone.Recording),
            MeetingBrowser.StatusBadge(MeetingSessionState.DegradedRecording, recovered: false));
    }

    [Fact]
    public void Sync_touches_only_the_rows_that_changed()
    {
        var shown = new ObservableCollection<object>(["a", "b", "c", "d"]);
        var changes = 0;
        shown.CollectionChanged += (_, _) => changes++;

        MeetingBrowser.Sync(shown, ["a", "c", "d"]);
        Assert.Equal(["a", "c", "d"], shown);
        Assert.Equal(1, changes);

        MeetingBrowser.Sync(shown, ["a", "x", "d", "e"]);
        Assert.Equal(["a", "x", "d", "e"], shown);

        MeetingBrowser.Sync(shown, []);
        Assert.Empty(shown);
    }
}
