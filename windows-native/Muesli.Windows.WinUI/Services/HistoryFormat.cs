using System.ComponentModel;
using System.Globalization;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Services;

/// <summary>A dictation row's text with macOS "Show more" / "Show less".</summary>
public sealed class ExpandableText(string full) : INotifyPropertyChanged
{
    public string Full { get; } = full;
    public bool CanExpand { get; } = HistoryFormat.CanExpand(full);

    public bool IsExpanded
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            foreach (var name in new[] { nameof(IsExpanded), nameof(Shown), nameof(MaxLines), nameof(ToggleLabel), nameof(ToggleName) })
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    public string Shown => IsExpanded ? Full : HistoryFormat.Collapsed(Full);

    /// <summary>Three lines while collapsed, unlimited when expanded or short (macOS lineLimit).</summary>
    public int MaxLines => IsExpanded || !CanExpand ? 0 : 3;

    public string ToggleLabel => IsExpanded ? "Show less" : "Show more";
    public string ToggleName => IsExpanded ? "Collapse dictation text" : "Show full dictation text";

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed record HistoryScope(int DateIndex = 0, DictationApp? App = null)
{
    public bool IsActive => DateIndex > 0 || App is not null;

    public string DateLabel => HistoryFormat.DateFilters.ElementAtOrDefault(DateIndex) ?? HistoryFormat.DateFilters[0];

    public string AppLabel => App?.Name ?? "All apps";

    public IEnumerable<T> Apply<T>(
        IEnumerable<T> items, Func<T, DateTime> timestamp, Func<T, DictationApp?> app, DateTime now)
    {
        var start = HistoryFormat.DateFilterStart(DateIndex, now)?.ToUniversalTime();
        return items.Where(item =>
            (start is null || timestamp(item).ToUniversalTime() >= start) &&
            (App is null || string.Equals(App.Id, app(item)?.Id, StringComparison.OrdinalIgnoreCase)));
    }

    public string EmptyTitle(string noun) => App is null ? $"No {noun} yet" : $"No {noun} for {App.Name}";
}

public static class TimelineSearch
{
    public static IReadOnlySet<string> MatchingIds(
        WinUiLibrarySnapshot library, IEnumerable<WinUiTimelineEntry> autoType, string query)
    {
        bool Matches(string? text) => text?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true;
        return library.Dictations.Where(dictation => Matches(dictation.Text)).Select(dictation => dictation.Id)
            .Concat(library.Meetings
                .Where(meeting => Matches(meeting.Title) || Matches(meeting.Transcript) || Matches(meeting.Summary) || Matches(meeting.ManualNotes))
                .Select(meeting => meeting.Id))
            .Concat(autoType.Where(entry => Matches(entry.Title)).Select(entry => entry.Id))
            .ToHashSet(StringComparer.Ordinal);
    }
}

/// <summary>
/// macOS history rules shared by Timeline, Dictations and Meetings: <c>HistoryDateFilter</c>, the
/// day headings, and <c>DictationRowView</c>'s "Show more" text.
/// </summary>
public static class HistoryFormat
{
    /// <summary>macOS <c>HistoryDateFilter.allCases</c> labels, in order.</summary>
    public static readonly IReadOnlyList<string> DateFilters =
        ["All time", "Last 2 days", "Last week", "Last 2 weeks", "Last month", "Last 3 months"];

    /// <summary>
    /// macOS <c>availableFilters</c>: a range is offered once the oldest record is old enough for
    /// it to differ from the one before. Always a prefix of <see cref="DateFilters"/>.
    /// </summary>
    public static IReadOnlyList<string> AvailableDateFilters(DateTime? oldest, DateTime now)
    {
        if (oldest is null) return [DateFilters[0]];
        var days = (int)(now - oldest.Value).TotalDays;
        return DateFilters.Take(1 + new[] { 1, 3, 8, 15, 31 }.Count(minimum => days >= minimum)).ToList();
    }

    /// <summary>macOS <c>HistoryDateFilter.fromDate</c> for the filter at <paramref name="index"/>.</summary>
    public static DateTime? DateFilterStart(int index, DateTime now) => index switch
    {
        1 => now.AddDays(-2),
        2 => now.AddDays(-7),
        3 => now.AddDays(-14),
        4 => now.AddMonths(-1),
        5 => now.AddMonths(-3),
        _ => null,
    };

    public static string DayHeading(DateTime day, DateTime today) =>
        day.Date == today.Date ? "TODAY"
        : day.Date == today.Date.AddDays(-1) ? "YESTERDAY"
        : $"{day.ToString("ddd", CultureInfo.CurrentCulture)}, {MeetingBrowser.MonthDay(day, CultureInfo.CurrentCulture)}"
            .ToUpper(CultureInfo.CurrentCulture);

    public static string Time(DateTime timestamp) => timestamp.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);

    public static string DateAndTime(DateTime timestamp) =>
        MeetingBrowser.Timestamp(timestamp.ToLocalTime(), CultureInfo.CurrentCulture);

    /// <summary>macOS <c>canExpandText</c>: over 160 characters or more than two line breaks.</summary>
    public static bool CanExpand(string text) => text.Length > 160 || text.Count(character => character == '\n') > 2;

    /// <summary>macOS <c>displayedText</c> while collapsed: the first 160 characters and "…".</summary>
    public static string Collapsed(string text) => text.Length > 160 ? ShortText.Shorten(text, 160).TrimStart() : text;
}
