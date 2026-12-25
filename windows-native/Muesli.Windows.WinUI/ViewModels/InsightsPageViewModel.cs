using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Insights;
using Muesli.Windows.WinUI.Services;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.ViewModels;

public partial class InsightsPageViewModel(WinUiLibraryContext library) : ObservableObject
{
    public const double HeatmapColumnPitch = 18;

    private const int RankedRowsShown = 5;
    private const int MeetingsMode = 1;

    private InsightsSource? _source;
    private InsightsSnapshot? _snapshot;
    private InsightsRange? _shownRange;
    private int _request;

    [ObservableProperty] public partial int RangeIndex { get; set; } = 1;
    [ObservableProperty] public partial int ActivityModeIndex { get; set; }
    [ObservableProperty] public partial string LifetimeDictationWords { get; private set; } = "0";
    [ObservableProperty] public partial string LifetimeMeetingWords { get; private set; } = "0";
    [ObservableProperty] public partial string LifetimeMeetings { get; private set; } = "0";
    [ObservableProperty] public partial string LifetimeAveragePace { get; private set; } = "—";
    [ObservableProperty] public partial string CurrentStreak { get; private set; } = "0 days";
    [ObservableProperty] public partial string LongestStreak { get; private set; } = "0 days";
    [ObservableProperty] public partial string SelectedDictationWords { get; private set; } = "0";
    [ObservableProperty] public partial string SelectedMeetingWords { get; private set; } = "0";
    [ObservableProperty] public partial string DictationSessions { get; private set; } = "0";
    [ObservableProperty] public partial string CompletedMeetings { get; private set; } = "0";
    [ObservableProperty] public partial string SelectedAveragePace { get; private set; } = "—";
    [ObservableProperty] public partial string ActiveDays { get; private set; } = "0";
    [ObservableProperty] public partial double DictationShare { get; private set; }
    [ObservableProperty] public partial string CurrentStreakNumber { get; private set; } = "0";
    [ObservableProperty] public partial string LongestStreakNumber { get; private set; } = "0";
    [ObservableProperty] public partial string ActiveDaysNumber { get; private set; } = "0";
    [ObservableProperty] public partial string CurrentStreakUnit { get; private set; } = "days";
    [ObservableProperty] public partial string LongestStreakUnit { get; private set; } = "days";
    [ObservableProperty] public partial string ActiveDaysUnit { get; private set; } = "days";
    [ObservableProperty] public partial bool IsStreakBroken { get; private set; } = true;
    [ObservableProperty] public partial bool HasCotypist { get; private set; }
    [ObservableProperty] public partial string CotypistWords { get; private set; } = "0";
    [ObservableProperty] public partial string CotypistAccepted { get; private set; } = "0";
    [ObservableProperty] public partial bool HasCotypistRate { get; private set; }
    [ObservableProperty] public partial string CotypistRate { get; private set; } = "";
    [ObservableProperty] public partial string CotypistRateLabel { get; private set; } = "";
    [ObservableProperty] public partial IReadOnlyList<InsightsDayItem> Days { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<InsightsMonthItem> MonthLabels { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<InsightsWordItem> DictationWords { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<InsightsWordItem> MeetingWords { get; private set; } = [];
    [ObservableProperty] public partial InsightsRanking Models { get; private set; } = InsightsRanking.Empty;
    [ObservableProperty] public partial InsightsRanking Apps { get; private set; } = InsightsRanking.Empty;
    [ObservableProperty] public partial string UsageNote { get; private set; } = "";
    [ObservableProperty] public partial string LoadError { get; private set; } = "";
    [ObservableProperty] public partial string RefreshError { get; private set; } = "";
    [ObservableProperty] public partial bool IsLoading { get; private set; }
    [ObservableProperty] public partial bool IsUpdating { get; private set; }
    [ObservableProperty] public partial bool HasData { get; private set; }
    [ObservableProperty] public partial bool HasLoadError { get; private set; }

    public IReadOnlyList<InsightsWeekdayItem> WeekdayLabels { get; } =
        [.. new[] { "", "Mon", "", "Wed", "", "Fri", "" }.Select(label => new InsightsWeekdayItem(label))];

    public InsightsShareCardData? ShareData { get; private set; }

    public bool IsEmpty => !IsLoading && !HasLoadError && !HasData;
    public bool HasDictationWords => DictationWords.Count > 0;
    public bool HasMeetingWords => MeetingWords.Count > 0;

    partial void OnDictationWordsChanged(IReadOnlyList<InsightsWordItem> value) => OnPropertyChanged(nameof(HasDictationWords));
    partial void OnMeetingWordsChanged(IReadOnlyList<InsightsWordItem> value) => OnPropertyChanged(nameof(HasMeetingWords));
    partial void OnHasDataChanged(bool value) => OnPropertyChanged(nameof(IsEmpty));
    partial void OnHasLoadErrorChanged(bool value) => OnPropertyChanged(nameof(IsEmpty));
    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(IsEmpty));
    partial void OnRangeIndexChanged(int value) => _ = ReloadAsync(readLibrary: false);
    partial void OnActivityModeIndexChanged(int value) => ShowActivity();

    public void Load() => _ = ReloadAsync(readLibrary: true);

    [RelayCommand]
    private Task RefreshAsync() => ReloadAsync(readLibrary: true);

    private sealed record InsightsSource(IReadOnlyList<PersistedDictation> Dictations, InsightsLibrary Library);

    private InsightsRange Range => RangeIndex switch
    {
        0 => InsightsRange.ThirtyDays,
        1 => InsightsRange.NinetyDays,
        2 => InsightsRange.TwelveMonths,
        _ => InsightsRange.AllTime
    };

    private static string RangeLabel(InsightsRange range) => range switch
    {
        InsightsRange.ThirtyDays => "30 days",
        InsightsRange.NinetyDays => "90 days",
        InsightsRange.TwelveMonths => "12 months",
        _ => "All time"
    };

    private InsightsSource ReadSource()
    {
        var latest = library.ReadSnapshot();
        return new InsightsSource(latest.Dictations, new InsightsLibrary(
            latest.Dictations.Select(item => (item.Timestamp.ToLocalTime(), item.Text, item.DurationMs)),
            latest.Meetings
                .Where(item => InsightsLibrary.IsFinished(item.SessionState))
                .Select(item => (item.CreatedAt.ToLocalTime(), item.Transcript))));
    }

    private async Task ReloadAsync(bool readLibrary)
    {
        var request = ++_request;
        var range = Range;
        IsLoading = !HasData;
        IsUpdating = true;
        HasLoadError = false;
        RefreshError = "";
        try
        {
            var known = readLibrary ? null : _source;
            var (source, snapshot) = await Task.Run(() =>
            {
                var read = known ?? ReadSource();
                return (read, read.Library.Snapshot(range, DateTime.Now));
            });
            if (request != _request) return;
            _source = source;
            Show(source, snapshot, range);
        }
        catch (Exception exception)
        {
            if (request != _request) return;
            ShowFailure(exception.Message, range);
        }
        finally
        {
            if (request == _request)
            {
                IsLoading = false;
                IsUpdating = false;
            }
        }
    }

    private void ShowFailure(string message, InsightsRange range)
    {
        if (HasData && _shownRange == range)
        {
            RefreshError = $"Couldn’t refresh: {message} Showing the previous results.";
            return;
        }

        HasData = false;
        LoadError = message;
        HasLoadError = true;
    }

    private void Show(InsightsSource source, InsightsSnapshot snapshot, InsightsRange range)
    {
        _snapshot = snapshot;
        _shownRange = range;
        var (lifetime, selected) = (snapshot.Lifetime, snapshot.Selected);

        LifetimeDictationWords = lifetime.DictationWords.ToString("N0");
        LifetimeMeetingWords = lifetime.MeetingWords.ToString("N0");
        LifetimeMeetings = CompactNumber.Format(lifetime.Meetings);
        LifetimeAveragePace = Pace(lifetime.AverageWpm);
        CurrentStreak = Count(snapshot.CurrentStreakDays, "day", "days");
        LongestStreak = Count(snapshot.LongestStreakDays, "day", "days");

        SelectedDictationWords = CompactNumber.Format(selected.DictationWords);
        SelectedMeetingWords = CompactNumber.Format(selected.MeetingWords);
        DictationShare = selected.DictationWords / (double)Math.Max(1, selected.TotalWords);
        DictationSessions = CompactNumber.Format(selected.DictationSessions);
        CompletedMeetings = CompactNumber.Format(selected.Meetings);
        SelectedAveragePace = Pace(selected.AverageWpm);
        ActiveDays = CompactNumber.Format(snapshot.ActiveDaysInRange);

        CurrentStreakNumber = snapshot.CurrentStreakDays.ToString("N0");
        LongestStreakNumber = snapshot.LongestStreakDays.ToString("N0");
        ActiveDaysNumber = snapshot.ActiveDaysInRange.ToString("N0");
        CurrentStreakUnit = DayUnit(snapshot.CurrentStreakDays);
        LongestStreakUnit = DayUnit(snapshot.LongestStreakDays);
        ActiveDaysUnit = DayUnit(snapshot.ActiveDaysInRange);
        IsStreakBroken = snapshot.CurrentStreakDays == 0;

        ShowActivity();
        BuildCotypist(range);
        BuildUsage(source, range);
        DictationWords = BuildWords(snapshot.DictationWords);
        MeetingWords = BuildWords(snapshot.MeetingWords);
        ShareData = new InsightsShareCardData(
            RangeLabel(range),
            selected.DictationWords,
            selected.MeetingWords,
            selected.Meetings,
            (int)Math.Round(selected.AverageWpm),
            snapshot.CurrentStreakDays,
            snapshot.LongestStreakDays);
        HasData = lifetime.DictationSessions > 0 || lifetime.Meetings > 0;
    }

    private void ShowActivity()
    {
        if (_snapshot is not { DailyActivity: { Count: > 0 } activity }) return;
        var countsMeetings = ActivityModeIndex == MeetingsMode;
        var peak = Math.Max(1, activity.Max(day => countsMeetings ? day.Meetings : day.Words));
        var cells = activity.Select(day =>
        {
            var count = countsMeetings ? day.Meetings : day.Words;
            return new InsightsDayItem(
                $"{day.Date.ToString("dddd", CultureInfo.CurrentCulture)}, {MeetingBrowser.Day(day.Date, CultureInfo.CurrentCulture)}",
                countsMeetings ? Count(count, "meeting", "meetings") : Count(count, "word dictated", "words dictated"),
                HeatLevel(count, peak));
        });
        Days = Enumerable.Repeat(InsightsDayItem.Blank, ActivityHeatmapCalendar.LeadingBlankDays(activity[0].Date))
            .Concat(cells)
            .ToList();
        MonthLabels = ActivityHeatmapCalendar.Months(activity[0].Date, activity[^1].Date)
            .Select(month => new InsightsMonthItem(month.Label, month.Columns * HeatmapColumnPitch))
            .ToList();
    }

    private void BuildCotypist(InsightsRange range)
    {
        var start = InsightsWordAnalyzer.StartDate(range, DateTime.Now.Date);
        var totals = App.CotypistHistory?.InsightsTotals(start is { } day ? new DateTimeOffset(day) : null, DateTimeOffset.Now);
        HasCotypist = totals is not null;
        if (totals is null) return;
        CotypistWords = totals.WordsAccepted.ToString("N0");
        CotypistAccepted = totals.SuggestionsAccepted.ToString("N0");
        HasCotypistRate = totals.AcceptanceRate is not null;
        CotypistRate = totals.AcceptanceRate is { } rate ? rate.ToString("P0") : "";
        var rangeDays = range switch { InsightsRange.ThirtyDays => 30, InsightsRange.NinetyDays => 90, InsightsRange.TwelveMonths => 365, _ => int.MaxValue };
        CotypistRateLabel = rangeDays > totals.RateDays ? $"Taken, last {totals.RateDays} days" : "Of suggestions shown";
    }

    private void BuildUsage(InsightsSource source, InsightsRange range)
    {
        var now = DateTime.Now;
        var sessions = source.Dictations
            .Where(item => item.ModelProfile != ComputerUseConfiguration.HistoryLabel)
            .ToList();
        // Keyed by display name: older builds stored several ids for the same model.
        var routes = sessions.Select(item => item.ModelProfile)
            .Where(profile => !string.IsNullOrWhiteSpace(profile))
            .Distinct()
            .ToDictionary(profile => profile, DictationModelRoute.For);
        var models = InsightsWordAnalyzer.Usage(sessions.Select(item =>
        {
            var route = routes.GetValueOrDefault(item.ModelProfile);
            return (item.Timestamp.ToLocalTime(), item.Text, route?.Id, route?.Name);
        }), range, now);
        var apps = InsightsWordAnalyzer.Usage(
            sessions.Select(item => (item.Timestamp.ToLocalTime(), item.Text, item.AppId, item.AppName)), range, now);

        Models = Rank(
            models.Where(row => row.Id != InsightsUsage.UnknownId).ToList(), "models",
            id => routes.Values.First(route => route.Id == id).Route);
        Apps = Rank(apps, "apps", _ => null);
        var unrecorded = models.FirstOrDefault(row => row.Id == InsightsUsage.UnknownId)?.Sessions ?? 0;
        UsageNote = unrecorded == 0 ? "" :
            $"Model not recorded for {Count(unrecorded, "earlier session", "earlier sessions")}. New dictations on this PC will appear here by model.";
    }

    private static InsightsRanking Rank(IReadOnlyList<InsightsUsage> rows, string noun, Func<string, string?> routeOf)
    {
        var peak = Math.Max(1, rows.FirstOrDefault()?.Sessions ?? 1);
        var items = rows.Select(row => new InsightsUsageItem(
            row.Id == InsightsUsage.UnknownId ? "No destination recorded" : row.Name,
            $"{Count(row.Sessions, "session", "sessions")} · {Count(row.Words, "word", "words")}",
            100.0 * row.Sessions / peak,
            row.Id,
            routeOf(row.Id))).ToList();
        return new InsightsRanking(
            [.. items.Take(RankedRowsShown)],
            [.. items.Skip(RankedRowsShown)],
            $"All {items.Count:N0} {noun}");
    }

    internal static string Count(int value, string singular, string plural) =>
        $"{value:N0} {(value == 1 ? singular : plural)}";

    private static string DayUnit(int days) => days == 1 ? "day" : "days";

    private static string Pace(double wordsPerMinute) => wordsPerMinute <= 0 ? "—" : $"{wordsPerMinute:N0} WPM";

    private static IReadOnlyList<InsightsWordItem> BuildWords(IReadOnlyList<InsightWordCount> words)
    {
        if (words.Count == 0) return [];
        var high = words[0].Count;
        var low = words[^1].Count;
        return words.Select((item, index) => new InsightsWordItem(
            item.Word,
            item.Count,
            WordFontSize(item.Count, high, low),
            index == 0,
            item.Count == high,
            item.Count >= high / 2)).ToList();
    }

    private static double WordFontSize(int count, int high, int low)
    {
        if (high <= low) return 18;
        var ratio = Math.Log(count - low + 1) / Math.Log(high - low + 1);
        return 13 + (ratio * 20);
    }

    private static int HeatLevel(int count, int peak)
    {
        if (count <= 0) return 0;
        var ratio = Math.Log(count + 1) / Math.Log(peak + 1);
        return Math.Clamp((int)Math.Ceiling(ratio * 4), 1, 4);
    }
}

public sealed record InsightsDayItem(string DateLabel, string CountLabel, int Level)
{
    public static InsightsDayItem Blank { get; } = new("", "", -1);

    public bool IsBlank => Level < 0;
    public string AccessibleLabel => IsBlank ? "" : $"{DateLabel}, {CountLabel}";
}

public sealed record InsightsWordItem(string Word, int Count, double DisplaySize, bool IsFirst, bool IsMostUsed, bool IsStrong)
{
    public string UseCount => Count == 1 ? "Used once" : $"Used {Count:N0} times";
    public string AccessibleLabel => Count == 1 ? $"{Word}, used once" : $"{Word}, used {Count:N0} times";
}

public sealed record InsightsMonthItem(string Label, double Width);

public sealed record InsightsUsageItem(string Name, string Detail, double Percent, string AppId, string? Route)
{
    public bool HasRoute => Route is not null;
}

public sealed record InsightsRanking(
    IReadOnlyList<InsightsUsageItem> Top, IReadOnlyList<InsightsUsageItem> More, string MoreLabel)
{
    public static InsightsRanking Empty { get; } = new([], [], "");

    public bool HasRows => Top.Count > 0;
    public bool HasMore => More.Count > 0;
}

public sealed record InsightsWeekdayItem(string Label);
