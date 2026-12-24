using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Insights;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Shell;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.ViewModels;

public partial class TimelinePageViewModel : ObservableObject
{
    private const string AllActivity = "All activity";
    private const string MeetingActivity = "Meetings";
    private const string DictationActivity = "Dictations";
    private const string AutoTypeActivity = "AutoType";

    private readonly WinUiLibraryContext _library;
    /// <summary>The library's revision when <see cref="Snapshot"/> was read.</summary>
    private long _snapshotRevision;
    private IReadOnlyList<WinUiTimelineEntry> _autoType = [];
    private bool _showsAutoType;

    public TimelinePageViewModel(WinUiLibraryContext library)
    {
        _library = library;
        _snapshotRevision = library.Revision;
        Snapshot = library.ReadSnapshot();
        UpdateApps();
        ApplyFilterAndSort();
    }

    [ObservableProperty]
    public partial WinUiLibrarySnapshot Snapshot { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<WinUiTimelineEntry> Entries { get; private set; } = [];

    /// <summary>
    /// Timeline sections mirror the desktop library: a small date heading followed by one
    /// divided surface containing the activity for that day.  Keeping the grouping in the
    /// view model means the page can stay responsive while filtering and sorting.
    /// </summary>
    [ObservableProperty]
    public partial ObservableCollection<DayGroup> Groups { get; private set; } = [];

    [ObservableProperty]
    public partial int SortIndex { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<string> ActivityOptions { get; private set; } = [AllActivity, MeetingActivity, DictationActivity];

    [ObservableProperty]
    public partial int ActivityIndex { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<DictationApp> AppOptions { get; private set; } = [];

    [ObservableProperty]
    public partial HistoryScope Scope { get; private set; } = new();

    public IReadOnlyList<string> DateOptions => HistoryFormat.DateFilters;

    public int DateIndex
    {
        get => Scope.DateIndex;
        set => Scope = Scope with { DateIndex = Math.Clamp(value, 0, DateOptions.Count - 1) };
    }

    public DictationApp? SelectedApp
    {
        get => Scope.App;
        set => Scope = Scope with { App = value };
    }

    public bool HasAppOptions => AppOptions.Count > 0 || SelectedApp is not null;
    public bool IsFiltered => Scope.IsActive || ActivityIndex > 0;
    public string EmptyTitle => Scope.EmptyTitle("activity");
    public string EmptyMessage => IsFiltered
        ? "Try another activity, app, or time range"
        : "Saved dictations and completed meetings will appear here.";

    public bool HasEntries => Entries.Count > 0;

    public string ResultCountLabel => $"{Entries.Count:N0} {(Entries.Count == 1 ? "item" : "items")}";
    /// <summary>
    /// P2-01 — "words dictated" means dictation words. This card used to print
    /// <c>Snapshot.TotalWords</c> (dictations + meeting transcripts) under that label, which is
    /// why Timeline read 129 next to the Dictations page's 63 for one profile.
    /// </summary>
    public string DictationWordsLabel => Snapshot.DictationWords.ToString("N0");

    public string AveragePaceLabel => Snapshot.AverageWordsPerMinute == 0
        ? "—"
        : $"{Snapshot.AverageWordsPerMinute:N0}";

    [RelayCommand]
    private void Refresh()
    {
        _snapshotRevision = _library.Revision;
        Snapshot = _library.ReadSnapshot();
        if (_showsAutoType) _autoType = _library.ReadAutoTypeEntries();
        UpdateApps();
        ApplyFilterAndSort();
        NotifyDerived();
    }

    /// <summary>
    /// Reloads after a dictation or meeting finished elsewhere, but only republishes the list when
    /// the history actually differs. Engines report changes that add nothing to the library (a
    /// cancelled dictation, a status update), and rebuilding the list each time would throw away
    /// the reader's scroll position and selection for no reason.
    /// </summary>
    public void RefreshIfHistoryChanged()
    {
        // Nothing written since the last read: no query at all. The revision is taken before
        // the read, so a write that lands during it is picked up by the next call.
        var revision = _library.Revision;
        if (revision == _snapshotRevision) return;
        _snapshotRevision = revision;

        var latest = _library.ReadSnapshot();
        var latestAutoType = _showsAutoType ? _library.ReadAutoTypeEntries() : _autoType;
        // Rows are compared by what they show (title, summary line, state, time), not only by
        // totals: a meeting is saved as soon as it is transcribed and gets its title and notes
        // minutes later, which changes the row without changing any count.
        if (latest.TotalWords == Snapshot.TotalWords &&
            latest.TotalDurationMs == Snapshot.TotalDurationMs &&
            latest.Timeline.SequenceEqual(Snapshot.Timeline) &&
            latestAutoType.Select(entry => (entry.Id, entry.Title)).SequenceEqual(_autoType.Select(entry => (entry.Id, entry.Title))))
        {
            return;
        }

        Snapshot = latest;
        _autoType = latestAutoType;
        UpdateApps();
        ApplyFilterAndSort();
        NotifyDerived();
    }

    public void ShowAutoType()
    {
        _showsAutoType = true;
        _autoType = _library.ReadAutoTypeEntries();
        ActivityOptions = [AllActivity, MeetingActivity, DictationActivity, AutoTypeActivity];
        UpdateApps();
        ApplyFilterAndSort();
    }

    [RelayCommand]
    private void RemoveAutoType(WinUiTimelineEntry? entry)
    {
        if (entry?.AutoType is not { } session) return;
        _library.DeleteAutoTypeSession(session.Id);
        Refresh();
    }

    [RelayCommand]
    private void SelectApp(DictationApp? app) => SelectedApp = app;

    [RelayCommand]
    private void ClearFilters()
    {
        ActivityIndex = 0;
        Scope = new HistoryScope();
    }

    private void UpdateApps() =>
        AppOptions = HistoryApps.Distinct(Snapshot.Timeline.Concat(_autoType).Select(entry => entry.TargetApp));

    partial void OnAppOptionsChanged(IReadOnlyList<DictationApp> value) => OnPropertyChanged(nameof(HasAppOptions));

    partial void OnActivityIndexChanged(int value) => ShowFiltered();

    partial void OnScopeChanged(HistoryScope value)
    {
        OnPropertyChanged(nameof(DateIndex));
        OnPropertyChanged(nameof(SelectedApp));
        OnPropertyChanged(nameof(HasAppOptions));
        ShowFiltered();
    }

    private void ShowFiltered()
    {
        Groups = [];
        ApplyFilterAndSort();
        OnPropertyChanged(nameof(IsFiltered));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyMessage));
    }

    partial void OnSnapshotChanged(WinUiLibrarySnapshot value) => NotifyDerived();

    partial void OnSortIndexChanged(int value)
    {
        Groups = [];
        ApplyFilterAndSort();
    }

    partial void OnEntriesChanged(IReadOnlyList<WinUiTimelineEntry> value) => NotifyDerived();

    /// <summary>
    /// Sort order only. P2-05 removed this page's own search field — the shell's single search
    /// entry point routes cross-library queries to <c>SearchPage</c>. The redundant kind filter is
    /// gone too: Timeline is one chronological mixed feed, matching macOS.
    /// </summary>
    private void ApplyFilterAndSort()
    {
        var query = Scope.Apply(
            Snapshot.Timeline.Concat(_autoType).Where(IsSelectedActivity), item => item.Timestamp, item => item.TargetApp, DateTime.Now);
        Entries = SortIndex == 1
            ? query.OrderBy(item => item.Timestamp).ToList()
            : query.OrderByDescending(item => item.Timestamp).ToList();

        DayGroups.Sync(Groups, DayGroups.Build(Entries, item => item.Timestamp, LibraryDayHeading.Relative));
    }

    private bool IsSelectedActivity(WinUiTimelineEntry entry) => ActivityOptions.ElementAtOrDefault(ActivityIndex) switch
    {
        MeetingActivity => entry.IsMeeting,
        DictationActivity => entry.IsDictation,
        AutoTypeActivity => entry.IsAutoType,
        _ => true
    };

    private void NotifyDerived()
    {
        OnPropertyChanged(nameof(Entries));
        OnPropertyChanged(nameof(HasEntries));
        OnPropertyChanged(nameof(ResultCountLabel));
        OnPropertyChanged(nameof(DictationWordsLabel));
        OnPropertyChanged(nameof(AveragePaceLabel));
    }
}

public partial class DictationsPageViewModel : ObservableObject, IDisposable
{
    private readonly WinUiLibraryContext _library;
    private readonly IClipboardService _clipboard;
    private readonly IAppDialogService _dialogs;
    private readonly WinUiDictationContext _dictation;
    private readonly IUiDispatcher _dispatcher;
    private long _loadedRevision;
    private IReadOnlyList<DictationListItem> _allItems = [];

    public DictationsPageViewModel(
        WinUiLibraryContext library,
        IClipboardService clipboard,
        IAppDialogService dialogs,
        WinUiDictationContext dictation,
        IUiDispatcher dispatcher)
    {
        _library = library;
        _clipboard = clipboard;
        _dialogs = dialogs;
        _dictation = dictation;
        _dispatcher = dispatcher;
        _dictation.Changed += OnDictationChanged;
        Reload();
        UpdateDictationState();
    }

    private void OnDictationChanged(object? sender, EventArgs args) => _dispatcher.TryEnqueue(UpdateDictationState);
    public void Dispose() => _dictation.Changed -= OnDictationChanged;

    [ObservableProperty]
    public partial IReadOnlyList<DictationListItem> Items { get; private set; }

    [ObservableProperty]
    public partial ObservableCollection<DayGroup> Groups { get; private set; } = [];

    [ObservableProperty]
    public partial int SortIndex { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<string> DateOptions { get; private set; } = [HistoryFormat.DateFilters[0]];

    [ObservableProperty]
    public partial IReadOnlyList<DictationApp> AppOptions { get; private set; } = [];

    [ObservableProperty]
    public partial HistoryScope Scope { get; private set; } = new();

    public int DateIndex
    {
        get => Scope.DateIndex;
        set => Scope = Scope with { DateIndex = Math.Clamp(value, 0, DateOptions.Count - 1) };
    }

    public DictationApp? SelectedApp
    {
        get => Scope.App;
        set => Scope = Scope with { App = value };
    }

    public bool HasAppOptions => AppOptions.Count > 0 || SelectedApp is not null;
    public bool IsFiltered => Scope.IsActive;
    public string EmptyTitle => Scope.EmptyTitle("dictations");
    public string FilteredEmptyMessage => IsFiltered ? "Try another app or time range" : "";

    [ObservableProperty]
    public partial string StatusMessage { get; private set; } = "";

    [ObservableProperty]
    public partial bool IsStatusOpen { get; set; }

    [ObservableProperty]
    public partial bool IsStatusError { get; private set; }

    [ObservableProperty]
    public partial string DictationWordsLabel { get; private set; } = "0";

    [ObservableProperty]
    public partial string CurrentStreakLabel { get; private set; } = "0";

    [ObservableProperty]
    public partial string AveragePaceLabel { get; private set; } = "—";

    [ObservableProperty]
    public partial bool IsRecording { get; private set; }

    [ObservableProperty]
    public partial bool IsDictationBusy { get; private set; }

    [ObservableProperty]
    public partial string DictationStatus { get; private set; } = "Ready";

    public string RecordButtonLabel => IsRecording ? "Stop Dictation" : "Start Dictation";
    public bool CanToggleDictation => IsRecording || !IsDictationBusy;
    public bool HasActiveRuntimeStatus => IsRecording || IsDictationBusy;

    public bool HasItems => Items.Count > 0;

    public string ResultCountLabel =>
        $"{Items.Count:N0} {(Items.Count == 1 ? "dictation" : "dictations")}";

    /// <summary>
    /// True when <paramref name="id"/> names a dictation currently in this profile's history.
    /// The page uses it to tell a real record id (handed over by a Timeline row activation) from
    /// the shell's navigation tag, so a stale or unknown id never selects the wrong row.
    /// </summary>
    public bool Contains(string? id) =>
        !string.IsNullOrWhiteSpace(id) &&
        _allItems.Any(item => string.Equals(item.Id, id, StringComparison.Ordinal));

    public DictationCorrectionResult Correct(DictationCorrectionSelection selection, string replacement,
        bool remember, IReadOnlyList<DictionaryEntryRecord>? confirmedConflicts)
    {
        selection = DictationCorrectionService.TrimSelection(selection);
        replacement = replacement.Trim();
        var result = _library.CorrectDictation(selection, replacement, remember, confirmedConflicts);
        if (!result.Succeeded) return result;
        var corrected = selection.SourceText.Remove(selection.Start, selection.Length).Insert(selection.Start, replacement);
        _allItems = _allItems.Select(item => item.Id == selection.DictationId
            ? item with { Text = corrected, Words = LibraryMetrics.CountWords(corrected) }
            : item).ToList();
        ApplyFilterAndSort();
        try { Reload(); }
        catch
        {
            ShowStatus(result.Message + " The list could not be refreshed. Reopen Dictations.", isError: true);
            return result;
        }
        ShowStatus(result.Message, isError: false);
        return result;
    }

    [RelayCommand]
    private void Refresh()
    {
        Reload();
        ShowStatus("Dictation history refreshed.");
    }

    [RelayCommand(CanExecute = nameof(CanToggleDictation))]
    private async Task ToggleDictationAsync()
    {
        try
        {
            if (_dictation.IsRecording) await _dictation.StopFromDashboardAsync();
            else await _dictation.StartFromDashboardAsync();
        }
        catch (Exception exception)
        {
            ShowStatus($"Dictation failed: {exception.Message}", isError: true);
        }
        finally
        {
            Reload();
            UpdateDictationState();
        }
    }

    [RelayCommand]
    private async Task CancelDictationAsync()
    {
        await _dictation.CancelAsync();
        UpdateDictationState();
    }

    [RelayCommand]
    private async Task CopyAsync(DictationListItem? item, CancellationToken cancellationToken)
    {
        if (item is null) return;
        try
        {
            await _clipboard.SetTextAsync(item.Text, cancellationToken);
            ShowStatus("Dictation copied to the clipboard.");
        }
        catch (Exception exception)
        {
            ShowStatus($"Could not copy the dictation: {WinUiClipboardService.DescribeFailure(exception)}", isError: true);
        }
    }

    [RelayCommand]
    private async Task DeleteAsync(DictationListItem? item, CancellationToken cancellationToken)
    {
        if (item is null) return;
        // Row actions are revealed on hover, so the confirmation has to repeat which record is
        // about to go: the dialog is the last point at which the user can tell that the pointer
        // was over the row they meant.
        var choice = await _dialogs.ConfirmAsync(
            // macOS wording, plus the record itself: actions appear on hover, so the dialog is
            // the last point at which the user can tell which row the pointer was over.
            $"Are you sure you want to delete this dictation? This cannot be undone.\n\n{item.TimeLabel} · “{Snippet(item.Text)}”",
            "Delete Dictation",
            cancellationToken);
        if (choice != AppDialogChoice.Primary) return;

        try
        {
            if (_library.DeleteDictation(item.Id))
            {
                Reload();
                ShowStatus("Dictation deleted.");
            }
            else
            {
                Reload();
                ShowStatus("That dictation was already removed.", isError: true);
            }
        }
        catch (Exception exception)
        {
            ShowStatus($"Could not delete the dictation: {exception.Message}", isError: true);
        }
    }

    /// <summary>One line of the transcript, short enough to stay readable inside a dialog.</summary>
    private static string Snippet(string text)
    {
        var single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= 90 ? single : single[..90].TrimEnd() + "…";
    }

    partial void OnItemsChanged(IReadOnlyList<DictationListItem> value)
    {
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(ResultCountLabel));
    }

    partial void OnSortIndexChanged(int value)
    {
        Groups = [];
        ApplyFilterAndSort();
    }

    [RelayCommand]
    private void SelectApp(DictationApp? app) => SelectedApp = app;

    [RelayCommand]
    private void ClearFilters() => Scope = new HistoryScope();

    partial void OnAppOptionsChanged(IReadOnlyList<DictationApp> value) => OnPropertyChanged(nameof(HasAppOptions));

    partial void OnScopeChanged(HistoryScope value)
    {
        OnPropertyChanged(nameof(DateIndex));
        OnPropertyChanged(nameof(SelectedApp));
        OnPropertyChanged(nameof(HasAppOptions));
        Groups = [];
        ApplyFilterAndSort();
        OnPropertyChanged(nameof(IsFiltered));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(FilteredEmptyMessage));
    }

    private void Reload()
    {
        _loadedRevision = _library.Revision;
        _allItems = _library.ReadSnapshot().Dictations.Select(DictationListItem.From).ToList();
        AppOptions = HistoryApps.Distinct(_allItems.Select(item => item.TargetApp));
        var dates = HistoryFormat.AvailableDateFilters(_allItems.Count == 0 ? null : _allItems[^1].Timestamp.ToLocalTime(), DateTime.Now);
        if (!dates.SequenceEqual(DateOptions)) DateOptions = dates;
        if (DateIndex >= DateOptions.Count) DateIndex = 0;
        ApplyFilterAndSort();
    }

    /// <summary>
    /// Sort order only. P2-05 removed this page's own search field in favour of the shell's
    /// single search entry point, so the text predicate that used to live here went with it.
    /// Ordering is unchanged.
    /// </summary>
    private void ApplyFilterAndSort()
    {
        var query = Scope.Apply(_allItems, item => item.Timestamp, item => item.TargetApp, DateTime.Now).ToList();

        var totals = LibraryMetrics.Summarize(query.Select(item => (item.Timestamp, item.Words, item.DurationMs)), DateTime.Today);
        DictationWordsLabel = totals.Words.ToString("N0");
        CurrentStreakLabel = totals.CurrentStreakDays.ToString("N0");
        AveragePaceLabel = totals.AverageWordsPerMinute == 0 ? "—" : totals.AverageWordsPerMinute.ToString("N0");

        Items = SortIndex == 1
            ? query.OrderBy(item => item.Timestamp).ToList()
            : query.OrderByDescending(item => item.Timestamp).ToList();

        DayGroups.Sync(Groups, DayGroups.Build(Items, item => item.Timestamp, LibraryDayHeading.Relative));
    }

    private void ShowStatus(string message, bool isError = false)
    {
        StatusMessage = message;
        IsStatusError = isError;
        IsStatusOpen = true;
    }

    private void UpdateDictationState()
    {
        IsRecording = _dictation.IsRecording;
        IsDictationBusy = _dictation.IsBusy;
        DictationStatus = _dictation.Status;
        OnPropertyChanged(nameof(RecordButtonLabel));
        OnPropertyChanged(nameof(CanToggleDictation));
        OnPropertyChanged(nameof(HasActiveRuntimeStatus));
        ToggleDictationCommand.NotifyCanExecuteChanged();
        if (!IsRecording && !IsDictationBusy && _library.Revision != _loadedRevision) Reload();
    }
}

public sealed record DictationListItem(
    string Id,
    string Text,
    DateTime Timestamp,
    string TimestampLabel,
    string DurationLabel,
    string ModelLabel,
    string? AppId = null,
    string? AppName = null)
{
    public string TimeLabel => Timestamp.ToLocalTime().ToString("hh:mm tt");

    public DictationApp? TargetApp => HistoryApps.Of(AppId, AppName);
    public int DurationMs { get; init; }
    public int Words { get; init; }

    public static DictationListItem From(PersistedDictation item) => new(
        item.Id,
        item.Text,
        item.Timestamp,
        item.Timestamp.ToLocalTime().ToString("MMM d, yyyy · hh:mm tt"),
        FormatDuration(item.DurationMs),
        string.IsNullOrWhiteSpace(item.ModelProfile) ? "Local model" : item.ModelProfile,
        item.AppId,
        item.AppName)
    {
        DurationMs = item.DurationMs,
        Words = LibraryMetrics.CountWords(item.Text),
    };

    private static string FormatDuration(int durationMs) => durationMs <= 0
        ? ""
        : TimeSpan.FromMilliseconds(durationMs).TotalHours >= 1
            ? TimeSpan.FromMilliseconds(durationMs).ToString(@"h\:mm\:ss")
        : TimeSpan.FromMilliseconds(durationMs).ToString(@"m\:ss");
}

public partial class MeetingsPageViewModel : ObservableObject, IDisposable
{
    private static (bool ShowsPeople, int Sort, int TimeRange) _lastView;

    private readonly WinUiLibraryContext _library;
    private readonly WinUiMeetingContext _meetingRuntime;
    private readonly MeetingMediaImports _imports;
    private readonly IAppDialogService _dialogs;
    private readonly IUiDispatcher _dispatcher;
    private long _loadedRevision;
    private IReadOnlyList<MeetingListItem> _allItems = [];

    public MeetingsPageViewModel(
        WinUiLibraryContext library,
        WinUiMeetingContext meetingRuntime,
        MeetingMediaImports imports,
        IAppDialogService dialogs,
        IUiDispatcher dispatcher)
    {
        _library = library;
        _meetingRuntime = meetingRuntime;
        _imports = imports;
        _dialogs = dialogs;
        _dispatcher = dispatcher;
        People = new MeetingPeopleViewModel(library.Profile.RootDirectory, dialogs);
        SortIndex = _lastView.Sort;
        TimeRangeIndex = _lastView.TimeRange;
        ShowsPeople = _lastView.ShowsPeople;
        _meetingRuntime.Changed += OnRuntimeChanged;
        _imports.Changed += OnRuntimeChanged;
        _imports.MeetingSaved += OnMeetingSaved;
        Reload();
        UpdateRuntimeState();
    }

    public event EventHandler? LibraryChanged;

    public MeetingPeopleViewModel People { get; }

    private void OnRuntimeChanged(object? sender, EventArgs args) => _dispatcher.TryEnqueue(UpdateRuntimeState);

    private void OnMeetingSaved(object? sender, EventArgs args) => _dispatcher.TryEnqueue(ReloadAfterChange);

    public void Dispose()
    {
        _meetingRuntime.Changed -= OnRuntimeChanged;
        _imports.Changed -= OnRuntimeChanged;
        _imports.MeetingSaved -= OnMeetingSaved;
    }

    [ObservableProperty]
    public partial ObservableCollection<object> Rows { get; private set; } = [];

    [ObservableProperty]
    public partial bool ShowsPeople { get; set; }

    [ObservableProperty]
    public partial bool IsRecording { get; private set; }

    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial bool IsPaused { get; private set; }

    [ObservableProperty]
    public partial string Notice { get; private set; } = "";

    [ObservableProperty]
    public partial bool IsNoticeError { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<RecoverableMeetingListItem> RecoverableSessions { get; private set; } = [];

    [ObservableProperty]
    public partial int SortIndex { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<string> TimeRangeOptions { get; private set; } = [HistoryFormat.DateFilters[0]];

    [ObservableProperty]
    public partial int TimeRangeIndex { get; set; }

    [ObservableProperty]
    public partial string SelectedFolderId { get; private set; } = "";

    public IReadOnlyList<PersistedMeetingFolder> Folders { get; private set; } = [];

    public PersistedMeetingFolder? SelectedFolder => Folders.FirstOrDefault(folder => folder.Id == SelectedFolderId);

    public bool HasSelectedFolder => SelectedFolder is not null;

    public string CurrentFolderLabel => SelectedFolder?.Name ?? MeetingFolderNames.WholeLibrary;

    public bool ShowsMeetings => !ShowsPeople;
    public bool IsImporting => _imports.IsRunning;
    public bool IsActive => IsRecording || IsBusy || IsPaused;
    public bool CanStart => !IsActive && !IsImporting;
    public bool CanStop => (IsRecording || IsPaused) && !IsBusy;
    public bool CanPause => IsRecording && !IsBusy;
    public bool CanResume => IsPaused && !IsBusy;

    /// <summary>A recording exists (live or paused) that the banner can open, pause or stop.</summary>
    public bool HasLiveMeeting => IsRecording || IsPaused;

    public bool ShowsBanner => IsActive || IsImporting;
    public bool ShowsBannerProgress => ShowsBanner && !CanPause && !CanResume;
    public bool IsImportIndeterminate => _imports.IsIndeterminate;
    public double ImportPercent => _imports.Percent;
    public bool CanCancelImport => IsImporting && !_imports.IsCancelling;
    public bool CanCancelStart => _meetingRuntime.IsStarting && StartQuickNoteCommand.IsRunning;

    /// <summary>macOS activeMeetingBanner: the meeting title, or what the list is busy with.</summary>
    public string BannerTitle =>
        HasLiveMeeting ? (string.IsNullOrWhiteSpace(_meetingRuntime.ActiveTitle) ? "Meeting" : _meetingRuntime.ActiveTitle)
        : IsImporting ? _imports.Title
        : _meetingRuntime.IsStarting ? "Preparing transcription"
        : "Finalizing notes";

    public string BannerStatus =>
        IsImporting ? _imports.Status
        : _meetingRuntime.ProcessingStage.Length > 0 ? $"{_meetingRuntime.ProcessingStage}…"
        : IsBusy && HasLiveMeeting ? "Finalizing notes"
        : IsRecording ? "Recording now"
        : IsPaused ? (_meetingRuntime.FinalizationFailed ? "Saving failed. The recording is kept. Choose Stop to try again." : "Recording paused")
        : _meetingRuntime.IsStarting ? "Meeting transcription will start shortly."
        : "Saving and transcribing…";

    public bool HasRecoverable => RecoverableSessions.Count > 0;

    public bool HasItems => Rows.Count > 0;

    public bool HasNotice => Notice.Length > 0;

    public string ResultCountHint => Rows.Count == 1 ? "1 meeting" : $"{Rows.Count:N0} meetings";

    public string SortLabel => SortIndex == 1 ? "Oldest first" : "Newest first";

    public bool IsDefaultSort => SortIndex != 1;

    public string TimeRangeLabel => TimeRangeOptions.ElementAtOrDefault(TimeRangeIndex) ?? HistoryFormat.DateFilters[0];

    /// <summary>At All time the date pill is neutral (no label), matching macOS.</summary>
    public bool IsAllTimeRange => TimeRangeIndex <= 0;

    public string EmptyStateTitle =>
        !IsAllTimeRange ? "No meetings in this time range"
        : HasSelectedFolder ? "No meetings in this folder"
        : "No meetings yet";

    public string EmptyStateInstruction =>
        !IsAllTimeRange ? "Try another time range or folder."
        : HasSelectedFolder ? "Choose another folder or move a meeting here from the browser."
        : "Start a Quick Note or import audio to create your first meeting.";

    public string EmptyStateGlyph => HasSelectedFolder ? "\uE8B7" : "\uE716";

    [RelayCommand]
    private void Refresh() => Reload();

    [RelayCommand]
    private void DismissNotice()
    {
        _imports.ForgetFailure();
        ShowNotice("");
    }

    private void ShowNotice(string message, bool isError = false)
    {
        IsNoticeError = isError;
        Notice = message;
    }

    [RelayCommand(CanExecute = nameof(CanStart), IncludeCancelCommand = true)]
    private async Task StartQuickNoteAsync(CancellationToken cancellationToken)
    {
        try
        {
            ShowNotice("");
            await _meetingRuntime.StartQuickNoteAsync(cancellationToken, SelectedFolderId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ShowNotice($"Could not start recording: {exception.Message}", isError: true);
        }
        finally
        {
            UpdateRuntimeState();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task StopRecordingAsync(CancellationToken cancellationToken)
    {
        try
        {
            ShowNotice("");
            var meeting = await _meetingRuntime.StopAndSaveAsync(cancellationToken);
            ReloadAfterChange();
            if (meeting.SessionState == MeetingSessionState.Failed || string.IsNullOrWhiteSpace(meeting.Transcript))
                ShowNotice("Meeting saved without a transcript");
        }
        catch (OperationCanceledException)
        {
            ShowNotice("Finalization cancelled; captured audio is retained for recovery");
        }
        catch (Exception exception)
        {
            ShowNotice($"Could not finalize meeting: {exception.Message}", isError: true);
        }
        finally
        {
            UpdateRuntimeState();
        }
    }

    [RelayCommand(CanExecute = nameof(CanPause))]
    private async Task PauseRecordingAsync()
    {
        try
        {
            await _meetingRuntime.PauseAsync();
        }
        catch (Exception exception)
        {
            ShowNotice($"Could not pause recording: {exception.Message}", isError: true);
        }
        finally
        {
            UpdateRuntimeState();
        }
    }

    [RelayCommand(CanExecute = nameof(CanResume))]
    private async Task ResumeRecordingAsync()
    {
        try
        {
            await _meetingRuntime.ResumeAsync();
        }
        catch (Exception exception)
        {
            ShowNotice($"Could not resume recording: {exception.Message}", isError: true);
        }
        finally
        {
            UpdateRuntimeState();
        }
    }

    [RelayCommand]
    private async Task FinalizeRecoveryAsync(RecoverableMeetingListItem? item, CancellationToken cancellationToken)
    {
        if (item is null) return;
        try
        {
            ShowNotice("");
            await _meetingRuntime.FinalizeRecoverableAsync(item.Session, cancellationToken);
            ReloadAfterChange();
            ShowNotice("Recovered meeting saved");
        }
        catch (OperationCanceledException)
        {
            ShowNotice("Recovery cancelled; captured audio is still retained.");
        }
        catch (Exception exception)
        {
            ShowNotice($"Could not recover meeting: {exception.Message}", isError: true);
        }
        finally
        {
            UpdateRuntimeState();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task DiscardRecoveryAsync(RecoverableMeetingListItem? item)
    {
        if (item is null) return;
        var choice = await _dialogs.ConfirmAsync("Discard this recovered audio? Saved written notes and any original meeting will be kept.",
            "Discard recovered recording", "Discard audio", "Cancel");
        if (choice != AppDialogChoice.Primary) return;
        try
        {
            await _meetingRuntime.DiscardRecoveryAsync(item.Session);
            ReloadAfterChange();
            ShowNotice("Recovered audio discarded. Saved writing kept.");
        }
        catch (Exception exception) { ShowNotice($"Could not discard recovered audio: {exception.Message}", isError: true); }
        finally { UpdateRuntimeState(); }
    }

    public async Task<MeetingImportBatch?> ImportMediaAsync(IReadOnlyList<string> paths)
    {
        if (!CanStart) return null;
        ShowNotice("");
        var folderId = SelectedFolderId;
        return await _imports.RunAsync(paths, folderId);
    }

    [RelayCommand]
    private void CancelImport() => _imports.Cancel();

    public void AfterGranolaImport() => ReloadAfterChange();

    [RelayCommand]
    private async Task DeleteMeetingAsync(MeetingListItem? item)
    {
        if (item is not { CanDelete: true }) return;
        var choice = await _dialogs.ConfirmAsync(
            "Are you sure you want to delete this meeting? Saved notes, transcript, and any retained recording will be removed.",
            "Delete Meeting", "Delete", "Cancel");
        if (choice != AppDialogChoice.Primary) return;
        ChangeLibrary(() => _library.DeleteMeeting(item.Id), "Could not delete the meeting");
    }

    public void MoveMeeting(MeetingListItem item, string? folderId) => ChangeLibrary(() =>
    {
        if (_library.FindMeeting(item.Id) is { } meeting) _library.UpdateMeeting(meeting with { FolderId = folderId });
    }, "Could not move the meeting");

    public void CreateFolderAndMoveMeeting(MeetingListItem item, string folderName) => ChangeLibrary(() =>
    {
        var folder = _library.SaveMeetingFolder(null, folderName);
        if (_library.FindMeeting(item.Id) is { } meeting) _library.UpdateMeeting(meeting with { FolderId = folder.Id });
    }, "Could not create the folder");

    private void ChangeLibrary(Action change, string failure)
    {
        try
        {
            change();
            ShowNotice("");
        }
        catch (Exception exception)
        {
            ShowNotice($"{failure}: {exception.Message}", isError: true);
        }
        ReloadAfterChange();
    }

    public void SelectFolder(string? folderId)
    {
        SelectedFolderId = folderId ?? "";
        if (SelectedFolderId.Length > 0) ShowsPeople = false;
        ApplyFilterAndSort();
        NotifyFolder();
    }

    private void NotifyFolder()
    {
        OnPropertyChanged(nameof(SelectedFolder));
        OnPropertyChanged(nameof(HasSelectedFolder));
        OnPropertyChanged(nameof(CurrentFolderLabel));
        NotifyEmptyState();
    }

    private void NotifyEmptyState()
    {
        OnPropertyChanged(nameof(EmptyStateTitle));
        OnPropertyChanged(nameof(EmptyStateInstruction));
        OnPropertyChanged(nameof(EmptyStateGlyph));
    }

    private void ReloadAfterChange()
    {
        Reload();
        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Reload()
    {
        _loadedRevision = _library.Revision;
        var snapshot = _library.ReadSnapshot();
        var meetings = snapshot.Meetings;
        Folders = snapshot.Folders;
        if (!HasSelectedFolder) SelectedFolderId = "";
        var (followUps, parents) = _library.ThreadLinks(meetings.Select(meeting => meeting.Id));
        _allItems = meetings.Select(meeting => MeetingListItem.From(meeting, FolderPath(Folders, meeting.FolderId)) with
        {
            IsFollowUp = followUps.Contains(meeting.Id),
            HasFollowUps = parents.Contains(meeting.Id),
            CanMove = Folders.Count > 0,
            CanDelete = meeting.Id != _meetingRuntime.ActiveMeetingId
        }).ToList();
        TimeRangeOptions = HistoryFormat.AvailableDateFilters(
            _allItems.Count == 0 ? null : _allItems.Min(item => item.Timestamp), DateTime.Now);
        if (TimeRangeIndex >= TimeRangeOptions.Count) TimeRangeIndex = 0;
        ApplyFilterAndSort();
        NotifyFolder();
        if (ShowsPeople) People.Load(_allItems);
    }

    private void ApplyFilterAndSort(bool rebuild = false)
    {
        IEnumerable<MeetingListItem> query = _allItems;
        if (SelectedFolder is { } folder)
        {
            var subtree = MeetingFolderHierarchy.Subtree(Folders, folder.Id);
            query = query.Where(item => item.FolderId is not null && subtree.Contains(item.FolderId))
                .Select(item => item.BrowsedIn(folder));
        }
        if (HistoryFormat.DateFilterStart(TimeRangeIndex, DateTime.Now) is { } start)
            query = query.Where(item => item.Timestamp >= start);
        var wanted = (SortIndex == 1
            ? query.OrderBy(item => item.Timestamp)
            : query.OrderByDescending(item => item.Timestamp)).ToList<object>();
        if (rebuild || Rows.Count == 0) Rows = new ObservableCollection<object>(wanted);
        else MeetingBrowser.Sync(Rows, wanted);
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(ResultCountHint));
    }

    partial void OnShowsPeopleChanged(bool value)
    {
        _lastView.ShowsPeople = value;
        if (value) People.Load(_allItems);
        else People.ShowAll();
        OnPropertyChanged(nameof(ShowsMeetings));
    }

    partial void OnSortIndexChanged(int value)
    {
        _lastView.Sort = value;
        ApplyFilterAndSort(rebuild: true);
        OnPropertyChanged(nameof(SortLabel));
        OnPropertyChanged(nameof(IsDefaultSort));
    }

    partial void OnTimeRangeIndexChanged(int value)
    {
        _lastView.TimeRange = value;
        ApplyFilterAndSort();
        OnPropertyChanged(nameof(TimeRangeLabel));
        OnPropertyChanged(nameof(IsAllTimeRange));
        NotifyEmptyState();
    }

    private void UpdateRuntimeState()
    {
        var wasActive = IsActive;
        IsRecording = _meetingRuntime.IsRecording;
        IsBusy = _meetingRuntime.IsBusy;
        IsPaused = _meetingRuntime.IsPaused;
        RecoverableSessions = _meetingRuntime.RecoverableSessions
            .Select(session => new RecoverableMeetingListItem(
                session,
                string.IsNullOrWhiteSpace(session.Journal.Title) ? "Recoverable recording" : session.Journal.Title,
                MeetingBrowser.Timestamp(session.Journal.StartedAtUtc.ToLocalTime().DateTime, System.Globalization.CultureInfo.CurrentCulture)))
            .ToList();
        if (_imports.UnreadFailure is { } failure) ShowNotice(failure, isError: true);
        if (!IsActive && (wasActive || _library.Revision != _loadedRevision)) ReloadAfterChange();
        foreach (var name in RuntimeDependentProperties) OnPropertyChanged(name);
        StartQuickNoteCommand.NotifyCanExecuteChanged();
        DiscardRecoveryCommand.NotifyCanExecuteChanged();
        StopRecordingCommand.NotifyCanExecuteChanged();
        PauseRecordingCommand.NotifyCanExecuteChanged();
        ResumeRecordingCommand.NotifyCanExecuteChanged();
    }

    private static readonly string[] RuntimeDependentProperties =
    [
        nameof(IsImporting), nameof(IsActive), nameof(CanStart), nameof(CanStop), nameof(CanPause), nameof(CanResume),
        nameof(HasLiveMeeting), nameof(ShowsBanner), nameof(ShowsBannerProgress), nameof(IsImportIndeterminate),
        nameof(ImportPercent), nameof(CanCancelImport), nameof(CanCancelStart), nameof(BannerTitle), nameof(BannerStatus), nameof(HasRecoverable)
    ];

    partial void OnNoticeChanged(string value) => OnPropertyChanged(nameof(HasNotice));
}

public sealed record MeetingSourceBadge(string Label, string Glyph, string Help, bool IsImported);

public sealed record MeetingListItem(
    string Id,
    string? FolderId,
    string Title,
    string Preview,
    string TimeLabel,
    string DurationLabel,
    MeetingStatusBadge? Status,
    MeetingSourceBadge? Source,
    string? FolderPath)
{
    public DateTime Timestamp { get; init; }
    public bool IsFollowUp { get; init; }
    public bool HasFollowUps { get; init; }
    public bool CanMove { get; init; }
    public bool CanDelete { get; init; }

    public bool HasDuration => DurationLabel.Length > 0;
    public bool ShowsStatus => Status is not null;
    public bool ShowsSource => Source is not null;
    public bool ShowsFolder => FolderPath is not null;
    public string MoveLabel => $"Move {Title} to folder";
    public string DeleteLabel => $"Delete {Title}";

    public MeetingListItem BrowsedIn(PersistedMeetingFolder folder) => this with
    {
        FolderPath = FolderId == folder.Id ? null : FolderPath,
        Source = folder.Name == GranolaImport.FolderName && Source?.Label == GranolaImport.OriginLabel ? null : Source
    };

    public string AccessibleName => string.Join(", ", new[]
    {
        Title,
        TimeLabel,
        DurationLabel,
        Status?.Label,
        Source?.Label,
        FolderPath is null ? null : $"in {FolderPath}",
        IsFollowUp ? "Follow-up meeting" : null,
        HasFollowUps ? "Has follow-up meetings" : null
    }.Where(part => !string.IsNullOrWhiteSpace(part)));

    public override string ToString() => AccessibleName;

    public static MeetingListItem From(PersistedMeeting item, string? folderPath)
    {
        var started = item.CreatedAt.ToLocalTime();
        var time = MeetingBrowser.Timestamp(started, System.Globalization.CultureInfo.CurrentCulture);
        var granola = GranolaImport.IsImported(item.Id);
        return new(
            item.Id,
            item.FolderId,
            string.IsNullOrWhiteSpace(item.Title) ? "Untitled meeting" : item.Title,
            // macOS previewText: written notes for an unfinished meeting, else notes, else transcript.
            MeetingPreviewText.Snippet(
                !string.IsNullOrWhiteSpace(item.ManualNotes) && item.SessionState != MeetingSessionState.Completed ? item.ManualNotes
                : string.IsNullOrWhiteSpace(item.Summary) ? item.Transcript : item.Summary),
            granola ? $"Created {time}" : time,
            granola ? "" : MeetingBrowser.Duration(item.DurationMs),
            MeetingBrowser.StatusBadge(item.SessionState, item.RecoveredFromInterruption),
            SourceOf(item),
            folderPath)
        {
            Timestamp = started
        };
    }

    private static MeetingSourceBadge? SourceOf(PersistedMeeting item) =>
        GranolaImport.IsImported(item.Id) ? new(GranolaImport.OriginLabel, "\uE896", GranolaImport.OriginHelp, true)
        : item.SystemCaptureMode == "imported-media" ? new("Imported", "\uE896", "Imported audio", true)
        : string.IsNullOrWhiteSpace(item.MicrophoneAudioPath) && string.IsNullOrWhiteSpace(item.SystemAudioPath) ? null
        : new("Recording", "\uE8D6", "Saved recording available", false);
}

public sealed record RecoverableMeetingListItem(RecoverableMeetingSession Session, string Title, string Detail);

/// <summary>
/// One row of the meeting folder tree, used by both the shell rail and the in-page folder list so
/// the two surfaces cannot drift apart.
///
/// COUNT RULE (P3-04), applied identically on both surfaces:
///   * "All Meetings" counts every meeting in the library, <b>including meetings that are in no
///     folder</b>. It is therefore ≥ the sum of the folder rows, exactly as the macOS browser
///     reads 208 for All Meetings against 16 across its five folders.
///   * A folder row counts the meetings in that folder <b>and in all of its subfolders</b>,
///     resolved with <see cref="MeetingFolderHierarchy.Subtree"/> — the same helper the folder
///     filter uses, so the number and the filtered list always agree.
/// </summary>
public sealed record MeetingFolderListItem(string Id, string Name, int Count)
{
    public int Depth { get; init; }

    /// <summary>True when this folder has at least one subfolder, i.e. when its count rolls up.</summary>
    public bool HasChildren { get; init; }

    /// <summary>
    /// Name of the folder this one sits inside, or <c>null</c> at the top level. The duplicate-name
    /// rule deliberately allows two siblings of *different* parents to share a name, so a nested row
    /// is only distinguishable from its namesake by where it sits — which the visual list conveys
    /// through indentation and an announced name cannot. This carries that context.
    /// </summary>
    public string? ParentName { get; init; }

    public bool IsAllMeetings => Id.Length == 0;

    public string DisplayName => new string(' ', Math.Min(Depth, 20) * 2) + Name;
    public string CountLabel => Count.ToString("N0");

    private string CountPhrase => Count == 1 ? "1 meeting" : $"{Count:N0} meetings";

    /// <summary>
    /// P3-01 + P3-04: the announced name states the count <i>and</i> the rule behind it, so the
    /// difference between the parent total and the sum of the folder rows is explained rather
    /// than left for the reader to infer. Nested rows also name their parent, because the
    /// duplicate-name rule permits a "Notes" inside "Archive" and a "Notes" inside "Research" to
    /// coexist and indentation is the only thing that told them apart.
    /// </summary>
    public string AccessibleName => IsAllMeetings
        ? $"{Name}, {CountPhrase}, including meetings in no folder"
        : HasChildren
            ? $"{Qualified}, {CountPhrase}, including subfolders"
            : $"{Qualified}, {CountPhrase}";

    private string Qualified => ParentName is null ? Name : $"{Name}, in {ParentName}";

    public override string ToString() => AccessibleName;

    /// <summary>
    /// The single builder for the folder tree. The shell rail and the Meetings page both call it,
    /// so nesting depth, labels and counts are the same numbers produced by the same rule on both
    /// surfaces rather than two hand-rolled loops that can drift (P3-04, P3-05).
    /// </summary>
    public static IReadOnlyList<MeetingFolderListItem> BuildTree(WinUiLibrarySnapshot snapshot)
    {
        var nodes = MeetingFolderHierarchy.Flatten(snapshot.Folders);
        var parentIds = snapshot.Folders
            .Where(folder => !string.IsNullOrEmpty(folder.ParentId))
            .Select(folder => folder.ParentId!)
            .ToHashSet(StringComparer.Ordinal);
        var nameById = snapshot.Folders
            .GroupBy(folder => folder.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.Ordinal);

        var result = new List<MeetingFolderListItem>
        {
            new("", "All Meetings", snapshot.MeetingCount)
        };

        foreach (var node in nodes)
        {
            var subtree = MeetingFolderHierarchy.Subtree(snapshot.Folders, node.Folder.Id);
            var count = snapshot.Meetings.Count(meeting =>
                meeting.FolderId is not null && subtree.Contains(meeting.FolderId));
            result.Add(new MeetingFolderListItem(node.Folder.Id, node.Folder.Name, count)
            {
                Depth = node.Depth,
                HasChildren = parentIds.Contains(node.Folder.Id),
                // Only when the row is actually rendered as nested. Flatten() falls back to depth 0
                // for a folder whose ParentId points at something that no longer exists, and naming
                // a parent the tree does not show would contradict the indentation.
                ParentName = node.Depth > 0 && node.Folder.ParentId is { } parentId &&
                             nameById.TryGetValue(parentId, out var parentName)
                    ? parentName
                    : null
            });
        }

        return result;
    }
}

/// <summary>
/// macOS day headings (TimelineView.swift): "TODAY", "YESTERDAY", otherwise the abbreviated
/// weekday, day and month in the locale's order, uppercased, with no year ("WED, NOV 12").
/// </summary>
internal static class LibraryDayHeading
{
    public static string Relative(DateTime date) =>
        date == DateTime.Today ? "TODAY"
        : date == DateTime.Today.AddDays(-1) ? "YESTERDAY"
        : Format(date);

    public static string Format(DateTime date)
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        var monthDay = culture.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM", StringComparison.Ordinal);
        return $"{date.ToString("ddd", culture)}, {date.ToString(monthDay, culture)}".ToUpper(culture);
    }
}

public partial class MeetingsPageViewModel
{
    /// <summary>macOS currentFolderName breadcrumb: "Grandparent / Parent / Folder".</summary>
    public static string? FolderPath(IReadOnlyList<PersistedMeetingFolder> folders, string? folderId)
    {
        var byId = folders.GroupBy(folder => folder.Id).ToDictionary(group => group.Key, group => group.First());
        if (string.IsNullOrWhiteSpace(folderId) || !byId.TryGetValue(folderId, out var folder)) return null;
        var parts = new List<string> { folder.Name };
        var seen = new HashSet<string> { folder.Id };
        while (folder.ParentId is { } parentId && byId.TryGetValue(parentId, out var parent) && seen.Add(parentId))
        {
            parts.Insert(0, parent.Name);
            folder = parent;
        }
        return string.Join(" / ", parts);
    }
}
