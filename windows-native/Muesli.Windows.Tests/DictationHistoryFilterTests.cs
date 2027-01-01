using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.Tests;

/// <summary>The app and date filters of the Dictations page.</summary>
public sealed class DictationHistoryFilterTests
{
    private static readonly DateTime Now = new(2026, 12, 20, 15, 0, 0, DateTimeKind.Local);

    private static PersistedDictation At(string id, double daysAgo, string? appId = null, string? appName = null, string text = "one two three", int durationMs = 1_000) =>
        new(id, Now.AddDays(-daysAgo), text, durationMs, "model", appId, appName);

    private static DictationHistoryFilter Over(params PersistedDictation[] dictations)
    {
        var filter = new DictationHistoryFilter();
        filter.Load(dictations, Now);
        return filter;
    }

    private static string[] Shown(DictationHistoryFilter filter, bool oldestFirst = false) => [.. filter.Apply(Now, oldestFirst).Select(item => item.Id)];

    [Fact]
    public void OneAppIsOneChoiceHoweverItsIdWasWrittenAndTheNewestNameWins()
    {
        var filter = Over(
            At("new", 0, "slack", "Slack"),
            At("old", 1, "SLACK.EXE", "Slack Beta"),
            At("unnamed", .5, " slack.exe ", "  "),
            At("code", 0, "code", "Visual Studio Code"),
            At("nameless", 0, "notepad"));

        Assert.Equal(
            [new DictationAppChoice("notepad", "notepad"), new("slack", "Slack"), new("code", "Visual Studio Code")],
            filter.Apps);

        filter.ChooseApp("Slack.exe");
        Assert.Equal(("slack", "Slack"), (filter.App!.Id, filter.AppLabel));
        Assert.Equal(["new", "unnamed", "old"], Shown(filter));
    }

    [Fact]
    public void AppsThatShareANameAreToldApart()
    {
        var filter = Over(At("a", 0, "outlook", "Outlook"), At("b", 0, "olk", "Outlook"));

        Assert.Equal(["Outlook (olk)", "Outlook (outlook)"], filter.Apps.Select(app => app.Name));
        filter.ChooseApp("olk");
        Assert.Equal(["b"], Shown(filter));
    }

    [Fact]
    public void DictationsWithoutAnAppAreOnlyUnderAllApps()
    {
        var filter = Over(At("slack", 0, "slack", "Slack"), At("legacy", 1), At("blank", 2, " ", "Ghost"));

        Assert.Equal(DictationHistoryFilter.AllApps, filter.AppLabel);
        Assert.False(filter.IsActive);
        Assert.Equal(["slack"], filter.Apps.Select(app => app.Id));
        Assert.Equal(["slack", "legacy", "blank"], Shown(filter));

        filter.ChooseApp("slack");
        Assert.Equal(["slack"], Shown(filter));

        // An app that never received a dictation shows everything rather than an empty page.
        filter.ChooseApp("never-used");
        Assert.False(filter.IsActive);
        Assert.Equal(3, Shown(filter).Length);
    }

    [Fact]
    public void AppDateAndSortCombineAndClearTogether()
    {
        var filter = Over(
            At("s1", 1, "slack", "Slack"), At("s5", 5, "slack", "Slack"), At("s20", 20, "slack", "Slack"),
            At("c1", 1.5, "code", "Code"), At("none", 2));

        filter.ChooseApp("slack");
        filter.ChooseDateRange(DictationDateRange.LastWeek);
        Assert.True(filter.IsActive);
        Assert.Equal("Last week", filter.DateLabel);
        Assert.Equal(["s1", "s5"], Shown(filter));
        Assert.Equal(["s5", "s1"], Shown(filter, oldestFirst: true));

        // Nothing for this app in this range: the page shows its empty state, and both choices stay visible.
        filter.ChooseApp("code");
        filter.ChooseDateRange(DictationDateRange.LastTwoDays);
        Assert.Equal(["c1"], Shown(filter));

        filter.Clear();
        Assert.False(filter.IsActive);
        Assert.Equal(("All apps", "All time"), (filter.AppLabel, filter.DateLabel));
        Assert.Equal(5, Shown(filter).Length);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(3, 3)]
    [InlineData(8, 4)]
    [InlineData(15, 5)]
    [InlineData(31, 6)]
    public void DateChoicesAppearAsTheHistoryGetsOldEnough(int oldest, int choices)
    {
        string[] labels = ["All time", "Last 2 days", "Last week", "Last 2 weeks", "Last month", "Last 3 months"];

        Assert.Equal(labels.Take(choices), Over(At("new", 0), At("old", oldest)).DateRanges.Select(DictationHistoryFilter.Label));
        if (oldest > 0) Assert.True(Over(At("old", oldest - 1)).DateRanges.Count < choices);
        Assert.Equal([DictationDateRange.AllTime], Over().DateRanges);
    }

    [Theory]
    [InlineData(DictationDateRange.LastTwoDays, 2)]
    [InlineData(DictationDateRange.LastWeek, 7)]
    [InlineData(DictationDateRange.LastTwoWeeks, 14)]
    [InlineData(DictationDateRange.LastMonth, 30)]
    [InlineData(DictationDateRange.LastThreeMonths, 91)]
    public void ARangeEndsWhereTheMeetingsOneDoes(DictationDateRange range, int days)
    {
        // December 20 back one month is 30 days, and back three months is 91.
        var filter = Over(At("inside", days), At("outside", days + .01), At("ancient", 400));
        filter.ChooseDateRange(range);
        Assert.Equal(["inside"], Shown(filter));
    }

    [Fact]
    public void AChoiceSurvivesARefreshAndResetsWhenItsDictationsAreDeleted()
    {
        PersistedDictation slack = At("slack", 1, "slack", "Slack"), code = At("code", 1, "code", "Code"), old = At("old", 10, "code", "Code");
        var filter = Over(slack, code, old);
        filter.ChooseApp("slack");
        filter.ChooseDateRange(DictationDateRange.LastTwoWeeks);

        filter.Load([At("newer", 0, "slack", "Slack 5"), slack, code, old], Now);
        Assert.Equal(("Slack 5", DictationDateRange.LastTwoWeeks), (filter.AppLabel, filter.DateRange));
        Assert.Equal(["newer", "slack"], Shown(filter));

        // The last Slack dictation is gone, but the date range still applies.
        filter.Load([code, old], Now);
        Assert.Null(filter.App);
        Assert.Equal(DictationDateRange.LastTwoWeeks, filter.DateRange);

        // Without the old one the range is no longer offered.
        filter.Load([code], Now);
        Assert.False(filter.IsActive);
        Assert.Equal(["code"], Shown(filter));
    }

    [Fact]
    public void FilteredFiguresUseTheAllTimeRules()
    {
        var filter = Over(
            At("a", 0, "slack", "Slack", "one two three four", 2_000),
            At("b", 0, "slack", "Slack", "five", 1_000),
            At("c", 0, "code", "Code", "six seven eight nine ten", -50));
        filter.ChooseApp("slack");

        var stats = DictationHistoryFilter.Measure(filter.Apply(Now));
        Assert.Equal(new DictationFilterStats(2, 5, 100), stats);
        Assert.Equal("2 dictations · 5 words · 100 avg WPM", stats.Summary);

        // Without a duration there is no pace to state.
        filter.ChooseApp("code");
        Assert.Equal("1 dictation · 5 words", DictationHistoryFilter.Measure(filter.Apply(Now)).Summary);
    }

    [Fact]
    public void TheSavedLibraryDrivesTheFilterAndItsAllTimeFiguresStay()
    {
        using var directory = new TestDirectory();
        using var library = new WinUiLibraryContext(MuesliProfilePaths.Isolated(directory.Path));
        library.History.AppendDictation(new("s", DateTime.Now, "one two", 1_000, "model", "Slack.exe", "Slack"));
        library.History.AppendDictation(new("c", DateTime.Now, "three four five", 1_000, "model", "code", "Code"));
        library.History.AppendDictation(new("legacy", DateTime.Now, "six", 1_000, "model"));

        var filter = new DictationHistoryFilter();
        var before = library.ReadSnapshot();
        filter.Load(before.Dictations, DateTime.Now);
        filter.ChooseApp("slack");
        var shown = filter.Apply(DateTime.Now);
        Assert.Equal((1, 2), (DictationHistoryFilter.Measure(shown).Count, DictationHistoryFilter.Measure(shown).Words));

        // With no filter the figures are the same as the all-time ones.
        filter.Clear();
        var all = DictationHistoryFilter.Measure(filter.Apply(DateTime.Now));
        Assert.Equal((before.DictationWords, before.Dictations.Count), (all.Words, all.Count));

        filter.ChooseApp("slack");
        Assert.True(library.DeleteDictation("s"));
        filter.Load(library.ReadSnapshot().Dictations, DateTime.Now);
        Assert.Equal(["code"], filter.Apps.Select(app => app.Id));
        Assert.False(filter.IsActive);
        Assert.Equal(2, filter.Apply(DateTime.Now).Count);
    }

    [Fact]
    public void ThePageOffersBothFiltersBesideTheSortAndNoSecondSearch()
    {
        var page = File.ReadAllText(TestRepositoryLayout.Combine("windows-native", "Muesli.Windows.WinUI", "Pages", "DictationsPage.xaml"));
        var code = File.ReadAllText(TestRepositoryLayout.Combine("windows-native", "Muesli.Windows.WinUI", "Pages", "DictationsPage.xaml.cs"));

        var positions = new[] { "DictationsClearFilters", "DictationsAppFilter", "DictationsDateFilter", "DictationsSort", "DictationsFilterSummary" }
            .Select(id => page.IndexOf($"AutomationId=\"{id}\"", StringComparison.Ordinal)).ToArray();
        Assert.DoesNotContain(-1, positions);
        Assert.Equal(positions.Order(), positions);
        Assert.Contains("AutomationId=\"DictationsEmptyState\"", page);
        Assert.DoesNotContain("SearchBox", page);

        // The choice is spoken even when the pill is only an icon.
        Assert.Contains("$\"Filter by app: {ViewModel.AppFilterLabel}\"", code);
        Assert.Contains("$\"Filter by date: {ViewModel.DateFilterLabel}\"", code);
        Assert.Contains("No matching dictations", code);
    }
}
