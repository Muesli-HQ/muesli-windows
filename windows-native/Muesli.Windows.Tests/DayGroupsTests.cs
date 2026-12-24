using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Xml.Linq;
using Muesli.Windows.Services;
using Xunit;

namespace Muesli.Windows.Tests;

public sealed class DayGroupsTests
{
    private sealed record Row(string Id, DateTime At, string Text = "");

    private static readonly DateTime Noon = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Local);

    private static IReadOnlyList<DayGroup> Build(params Row[] rows) =>
        DayGroups.Build(rows, row => row.At, day => day.ToString("yyyy-MM-dd"));

    private static string Shape(IEnumerable<DayGroup> groups) =>
        string.Join(" ", groups.Select(group => $"{group.Name}:{string.Join(",", group.Cast<Row>().Select(row => row.Id + row.Text))}"));

    [Fact]
    public void Syncing_reaches_the_wanted_list_from_any_earlier_one()
    {
        Row a = new("a", Noon), b = new("b", Noon.AddHours(-1)), c = new("c", Noon.AddDays(-1)), d = new("d", Noon.AddDays(-3));
        Row[][] states = [[], [a], [a, b, c, d], [b, c, d], [a, b, d], [d], [a, b with { Text = "!" }, c, d], [d, c, b, a]];
        foreach (var from in states)
        {
            foreach (var to in states)
            {
                var shown = new ObservableCollection<DayGroup>(Build(from));
                DayGroups.Sync(shown, Build(to));
                Assert.Equal(Shape(Build(to)), Shape(shown));
            }
        }
    }

    [Fact]
    public void A_new_row_changes_only_its_own_place()
    {
        Row old = new("old", Noon.AddHours(-1)), older = new("older", Noon.AddDays(-1)), added = new("new", Noon);
        var shown = new ObservableCollection<DayGroup>(Build(old, older));
        var changes = new List<NotifyCollectionChangedAction>();
        shown.CollectionChanged += (_, change) => changes.Add(change.Action);
        foreach (var group in shown) group.CollectionChanged += (_, change) => changes.Add(change.Action);

        DayGroups.Sync(shown, Build(added, old, older));

        Assert.Equal([NotifyCollectionChangedAction.Add], changes);
    }

    [Theory]
    [InlineData("DictationsPage.xaml", "DictationHistoryList")]
    [InlineData("TimelinePage.xaml", "TimelineList")]
    [InlineData("MeetingsPage.xaml", "MeetingHistoryList")]
    public void The_history_list_owns_the_page_scrolling_so_only_visible_rows_are_built(string page, string listId)
    {
        var root = XDocument.Load(TestRepositoryLayout.Combine("windows-native", "Muesli.Windows.WinUI", "Pages", page)).Root!;
        var list = Assert.Single(root.Descendants(), element => element.Name.LocalName == "ListView");
        Assert.Contains(list.Attributes(), attribute => attribute.Name.LocalName == "AutomationProperties.AutomationId" && attribute.Value == listId);
        Assert.DoesNotContain(list.Ancestors(), element => element.Name.LocalName is "ScrollViewer" or "StackPanel");
    }

    [Theory]
    [InlineData("DictationsPage.xaml", "DictationsEmptyState")]
    [InlineData("TimelinePage.xaml", "TimelineEmptyState")]
    public void The_empty_message_follows_the_filters_instead_of_the_bottom_of_the_window(string page, string emptyStateId)
    {
        var root = XDocument.Load(TestRepositoryLayout.Combine("windows-native", "Muesli.Windows.WinUI", "Pages", page)).Root!;
        var emptyState = Assert.Single(root.Descendants(), element => element.Attributes().Any(attribute => attribute.Value == emptyStateId));
        Assert.Contains(emptyState.Ancestors(), element => element.Name.LocalName == "ListView.Header");
    }
}
