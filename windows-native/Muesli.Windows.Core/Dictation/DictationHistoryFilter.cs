using Muesli.Windows.Core.Insights;

namespace Muesli.Windows.Services;

/// <summary>One app in the Dictations app filter. <see cref="Id"/> is <see cref="DictationApps.NormalizeId"/>.</summary>
public sealed record DictationAppChoice(string Id, string Name);

/// <summary>The date ranges of the macOS history filters, in menu order.</summary>
public enum DictationDateRange
{
    AllTime,
    LastTwoDays,
    LastWeek,
    LastTwoWeeks,
    LastMonth,
    LastThreeMonths
}

/// <summary>The figures for the dictations a filter shows, by the same rules as the all-time ones.</summary>
public sealed record DictationFilterStats(int Count, int Words, int AverageWordsPerMinute)
{
    public string Summary =>
        $"{Count:N0} {(Count == 1 ? "dictation" : "dictations")} · {Words:N0} {(Words == 1 ? "word" : "words")}" +
        (AverageWordsPerMinute == 0 ? "" : $" · {AverageWordsPerMinute:N0} avg WPM");
}

/// <summary>
/// The receiving-app and date filters of the Dictations page. They read only what is already saved with each
/// dictation: a private dictation was never saved, so it cannot appear here, and nothing new is recorded.
/// </summary>
/// <remarks>
/// A dictation without an app (nothing was pasted, or it was saved before apps were recorded) belongs to
/// "All apps" only.
/// </remarks>
public sealed class DictationHistoryFilter
{
    public const string AllApps = "All apps";

    private IReadOnlyList<PersistedDictation> _all = [];

    public IReadOnlyList<DictationAppChoice> Apps { get; private set; } = [];
    public IReadOnlyList<DictationDateRange> DateRanges { get; private set; } = [DictationDateRange.AllTime];

    /// <summary>The chosen app, or null for all of them.</summary>
    public DictationAppChoice? App { get; private set; }
    public DictationDateRange DateRange { get; private set; }

    public string AppLabel => App?.Name ?? AllApps;
    public string DateLabel => Label(DateRange);
    public bool IsActive => App is not null || DateRange != DictationDateRange.AllTime;

    public static string Label(DictationDateRange range) => range switch
    {
        DictationDateRange.LastTwoDays => "Last 2 days",
        DictationDateRange.LastWeek => "Last week",
        DictationDateRange.LastTwoWeeks => "Last 2 weeks",
        DictationDateRange.LastMonth => "Last month",
        DictationDateRange.LastThreeMonths => "Last 3 months",
        _ => "All time"
    };

    /// <summary>
    /// Takes the history as it is now. A choice stays while it is still offered; deleting the last dictation of
    /// the chosen app, or the ones old enough for the chosen range, returns that filter to its default.
    /// </summary>
    public void Load(IReadOnlyList<PersistedDictation> dictations, DateTime now)
    {
        _all = dictations;
        Apps = AppsIn(dictations);
        DateRanges = RangesIn(dictations, now);
        App = App is null ? null : Apps.FirstOrDefault(app => app.Id == App.Id);
        if (!DateRanges.Contains(DateRange)) DateRange = DictationDateRange.AllTime;
    }

    /// <summary>Chooses an app by id, or all apps with null. An app that is not in the history means all apps.</summary>
    public void ChooseApp(string? id)
    {
        var wanted = DictationApps.NormalizeId(id);
        App = wanted is null ? null : Apps.FirstOrDefault(app => app.Id == wanted);
    }

    public void ChooseDateRange(DictationDateRange range) =>
        DateRange = DateRanges.Contains(range) ? range : DictationDateRange.AllTime;

    public void Clear()
    {
        App = null;
        DateRange = DictationDateRange.AllTime;
    }

    /// <summary>The dictations both filters allow, ordered by time.</summary>
    public IReadOnlyList<PersistedDictation> Apply(DateTime now, bool oldestFirst = false)
    {
        IEnumerable<PersistedDictation> query = _all;
        if (App is { } app) query = query.Where(item => DictationApps.NormalizeId(item.AppId) == app.Id);
        if (Threshold(DateRange, now) is { } threshold) query = query.Where(item => item.Timestamp >= threshold);
        return oldestFirst
            ? query.OrderBy(item => item.Timestamp).ToList()
            : query.OrderByDescending(item => item.Timestamp).ToList();
    }

    public static DictationFilterStats Measure(IReadOnlyList<PersistedDictation> dictations)
    {
        var words = dictations.Sum(item => LibraryMetrics.CountWords(item.Text));
        var duration = dictations.Sum(item => (long)Math.Max(0, item.DurationMs));
        return new DictationFilterStats(dictations.Count, words, LibraryMetrics.AverageWordsPerMinute(words, duration));
    }

    /// <summary>
    /// Each app once, by name. The newest dictation names it, because an app can be renamed by an update. Two
    /// apps that use one name are told apart by their id.
    /// </summary>
    private static IReadOnlyList<DictationAppChoice> AppsIn(IReadOnlyList<PersistedDictation> dictations)
    {
        var apps = dictations
            .Select(item => (Id: DictationApps.NormalizeId(item.AppId), Name: DictationApps.NormalizeName(item.AppName), item.Timestamp))
            .Where(item => item.Id is not null)
            .GroupBy(item => item.Id!, StringComparer.Ordinal)
            .Select(group => new DictationAppChoice(
                group.Key,
                group.OrderByDescending(item => item.Timestamp).Select(item => item.Name).FirstOrDefault(name => name is not null) ?? group.Key))
            .ToList();
        var shared = apps.GroupBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase)
            .Where(group => group.Count() > 1)
            .SelectMany(group => group.Select(app => app.Id))
            .ToHashSet(StringComparer.Ordinal);
        return apps
            .Select(app => shared.Contains(app.Id) ? app with { Name = $"{app.Name} ({app.Id})" } : app)
            .OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(app => app.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>As on the Meetings page: a range is offered only when the history is old enough for it to matter.</summary>
    private static IReadOnlyList<DictationDateRange> RangesIn(IReadOnlyList<PersistedDictation> dictations, DateTime now)
    {
        var ranges = new List<DictationDateRange> { DictationDateRange.AllTime };
        if (dictations.Count == 0) return ranges;
        var days = (now.Date - dictations.Min(item => item.Timestamp).Date).Days;
        if (days >= 1) ranges.Add(DictationDateRange.LastTwoDays);
        if (days >= 3) ranges.Add(DictationDateRange.LastWeek);
        if (days >= 8) ranges.Add(DictationDateRange.LastTwoWeeks);
        if (days >= 15) ranges.Add(DictationDateRange.LastMonth);
        if (days >= 31) ranges.Add(DictationDateRange.LastThreeMonths);
        return ranges;
    }

    private static DateTime? Threshold(DictationDateRange range, DateTime now) => range switch
    {
        DictationDateRange.LastTwoDays => now.AddDays(-2),
        DictationDateRange.LastWeek => now.AddDays(-7),
        DictationDateRange.LastTwoWeeks => now.AddDays(-14),
        DictationDateRange.LastMonth => now.AddMonths(-1),
        DictationDateRange.LastThreeMonths => now.AddMonths(-3),
        _ => null
    };
}
