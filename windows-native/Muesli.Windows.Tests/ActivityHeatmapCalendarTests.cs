using System.Globalization;
using Muesli.Windows.Core.Insights;

namespace Muesli.Windows.Tests;

public sealed class ActivityHeatmapCalendarTests
{
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");
    private static readonly DateTime Today = new(2026, 12, 24);

    [Fact]
    public void AMonthWithOneColumnBeforeTheNextOneGetsNoLabelSoTwoNamesNeverTouch()
    {
        var months = Months(new DateTime(2026, 9, 26), Today);

        Assert.Equal(new[] { "", "Oct", "Nov", "Dec" }, months.Select(month => month.Label));
        Assert.Equal(1, months[0].Columns);
    }

    [Theory]
    [InlineData(29)]
    [InlineData(89)]
    [InlineData(365)]
    [InlineData(1_300)]
    public void EveryNamedMonthHasRoomForItsNameAndStartsAboveItsFirstWeek(int daysBack)
    {
        var first = Today.AddDays(-daysBack);
        var months = Months(first, Today);

        Assert.All(months.Where(month => month.Label.Length > 0), month => Assert.True(month.Columns >= 2));
        var column = months[0].Columns;
        var start = new DateTime(first.Year, first.Month, 1).AddMonths(1);
        foreach (var month in months.Skip(1))
        {
            var expected = (ActivityHeatmapCalendar.LeadingBlankDays(first) + (start - first).Days) / 7;
            Assert.Equal(expected, column);
            if (month.Label.Length > 0) Assert.Equal(start.ToString("MMM", English), month.Label);
            column += month.Columns;
            start = start.AddMonths(1);
        }

        Assert.Equal(Today.Month, start.AddMonths(-1).Month);
    }

    [Fact]
    public void AMonthThatHasOnlyJustBegunIsStillNamed()
    {
        var last = Months(new DateTime(2026, 9, 3), new DateTime(2026, 12, 1))[^1];
        Assert.Equal(("Dec", 2), (last.Label, last.Columns));
    }

    [Fact]
    public void TheFirstWeekStartsOnSunday()
    {
        Assert.Equal(0, ActivityHeatmapCalendar.LeadingBlankDays(new DateTime(2026, 12, 20)));
        Assert.Equal(4, ActivityHeatmapCalendar.LeadingBlankDays(Today));
    }

    [Fact]
    public void ASingleDayAndAnEmptySpanAreHandled()
    {
        Assert.Equal("Dec", Assert.Single(Months(Today, Today)).Label);
        Assert.Empty(Months(Today, Today.AddDays(-1)));
    }

    private static IReadOnlyList<HeatmapMonth> Months(DateTime first, DateTime last) =>
        ActivityHeatmapCalendar.Months(first, last, English);
}
