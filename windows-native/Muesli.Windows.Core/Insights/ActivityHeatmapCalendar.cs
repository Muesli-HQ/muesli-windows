using System.Globalization;

namespace Muesli.Windows.Core.Insights;

public sealed record HeatmapMonth(string Label, int Columns);

public static class ActivityHeatmapCalendar
{
    private const int DaysPerWeek = 7;
    private const int ColumnsForALabel = 2;

    public static int LeadingBlankDays(DateTime firstDay) => (int)firstDay.DayOfWeek;

    public static IReadOnlyList<HeatmapMonth> Months(DateTime firstDay, DateTime lastDay, CultureInfo? culture = null)
    {
        if (lastDay.Date < firstDay.Date) return [];
        var starts = MonthStarts(firstDay.Date, lastDay.Date)
            .Select(day => (Day: day, Column: ColumnOf(day, firstDay.Date)))
            .ToList();
        var end = ColumnOf(lastDay.Date, firstDay.Date) + 1;
        return starts.Select((start, index) =>
        {
            var isLast = index == starts.Count - 1;
            var columns = (isLast ? end : starts[index + 1].Column) - start.Column;
            var fits = isLast || columns >= ColumnsForALabel;
            return new HeatmapMonth(
                fits ? start.Day.ToString("MMM", culture ?? CultureInfo.CurrentCulture) : "",
                isLast ? Math.Max(columns, ColumnsForALabel) : columns);
        }).Where(month => month.Columns > 0).ToList();
    }

    private static IEnumerable<DateTime> MonthStarts(DateTime firstDay, DateTime lastDay)
    {
        yield return firstDay;
        for (var month = new DateTime(firstDay.Year, firstDay.Month, 1).AddMonths(1); month <= lastDay; month = month.AddMonths(1))
        {
            yield return month;
        }
    }

    private static int ColumnOf(DateTime day, DateTime firstDay) =>
        (LeadingBlankDays(firstDay) + (day - firstDay).Days) / DaysPerWeek;
}
