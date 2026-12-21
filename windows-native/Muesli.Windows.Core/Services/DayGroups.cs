using System.Collections.ObjectModel;

namespace Muesli.Windows.Services;

public sealed class DayGroup(string name, IEnumerable<object> items) : ObservableCollection<object>(items)
{
    public string Name { get; } = name;

    public override string ToString() => Name;
}

public static class DayGroups
{
    public static IReadOnlyList<DayGroup> Build<T>(
        IEnumerable<T> items, Func<T, DateTime> timestamp, Func<DateTime, string> heading) where T : class =>
        items.GroupBy(item => timestamp(item).ToLocalTime().Date)
            .Select(day => new DayGroup(heading(day.Key), day))
            .ToList();

    public static void Sync(ObservableCollection<DayGroup> shown, IReadOnlyList<DayGroup> wanted)
    {
        ReplaceChangedRange(shown, wanted, (left, right) => left.Name == right.Name);
        for (var day = 0; day < wanted.Count; day++)
        {
            ReplaceChangedRange(shown[day], wanted[day], Equals);
        }
    }

    private static void ReplaceChangedRange<T>(
        ObservableCollection<T> shown, IReadOnlyList<T> wanted, Func<T, T, bool> same)
    {
        var shorter = Math.Min(shown.Count, wanted.Count);
        var head = 0;
        while (head < shorter && same(shown[head], wanted[head])) head++;
        var tail = 0;
        while (tail < shorter - head && same(shown[^(tail + 1)], wanted[^(tail + 1)])) tail++;

        for (var index = shown.Count - tail - 1; index >= head; index--) shown.RemoveAt(index);
        for (var index = head; index < wanted.Count - tail; index++) shown.Insert(index, wanted[index]);
    }
}
