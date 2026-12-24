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
    private static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(150);

    private readonly WinUiLibraryContext _library;
    private readonly bool _autoTypeInstalled;
    /// <summary>The library's revision when <see cref="Snapshot"/> was read.</summary>
    private long _snapshotRevision;
    private IReadOnlyList<WinUiTimelineEntry> _autoType = [];
    private IReadOnlySet<string>? _searchMatches;
    private int _searchRequest;

    public TimelinePageViewModel(WinUiLibraryContext library, bool autoTypeInstalled)
    {
        _library = library;
        _autoTypeInstalled = autoTypeInstalled;
        _snapshotRevision = library.Revision;
        Snapshot = library.ReadSnapshot();
        _autoType = library.ReadAutoTypeEntries();
        UpdateOptions();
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
    public partial string SearchText { get; set; } = "";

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

    public bool IsFiltered => Scope.IsActive || ActivityIndex > 0 || _searchMatches is not null;
    public string EmptyTitle => Scope.EmptyTitle("activity");
    public string EmptyMessage => IsFiltered
        ? "Try another search, activity, app, or time range"
        : "Saved dictations and completed meetings will appear here.";

    public bool HasEntries => Entries.Count > 0;

    public string AveragePaceLabel => Snapshot.AverageWordsPerMinute == 0
        ? "—"
        : $"{Snapshot.AverageWordsPerMinute:N0}";

    [RelayCommand]
    private void Refresh()
    {
        _snapshotRevision = _library.Revision;
        Show(_library.ReadSnapshot(), _library.ReadAutoTypeEntries());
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
        var latestAutoType = _library.ReadAutoTypeEntries();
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

        Show(latest, latestAutoType);
    }

    private void Show(WinUiLibrarySnapshot snapshot, IReadOnlyList<WinUiTimelineEntry> autoType)
    {
        Snapshot = snapshot;
        _autoType = autoType;
        UpdateOptions();
        ApplyFilterAndSort();
        NotifyDerived();
        if (_searchMatches is not null) _ = SearchAsync();
    }

    private void UpdateOptions()
    {
        if (ActivityOptions.Count == 3 && (_autoTypeInstalled || _autoType.Count > 0))
            ActivityOptions = [AllActivity, MeetingActivity, DictationActivity, AutoTypeActivity];
        var apps = HistoryApps.Distinct(Snapshot.Timeline.Concat(_autoType).Select(entry => entry.TargetApp));
        if (!apps.SequenceEqual(AppOptions)) AppOptions = apps;
    }

    partial void OnSearchTextChanged(string value) => _ = SearchAsync();

    private async Task SearchAsync()
    {
        var request = ++_searchRequest;
        var query = SearchText.Trim();
        IReadOnlySet<string>? matches = null;
        if (query.Length > 0)
        {
            await Task.Delay(SearchDelay);
            if (request != _searchRequest) return;
            var (snapshot, autoType) = (Snapshot, _autoType);
            matches = await Task.Run(() => TimelineSearch.MatchingIds(snapshot, autoType, query));
            if (request != _searchRequest) return;
        }

        if (matches is null && _searchMatches is null) return;
        _searchMatches = matches;
        ShowFiltered();
    }

    partial void OnActivityIndexChanged(int value) => ShowFiltered();

    partial void OnScopeChanged(HistoryScope value)
    {
        OnPropertyChanged(nameof(DateIndex));
        OnPropertyChanged(nameof(SelectedApp));
        ShowFiltered();
    }

    private void ShowFiltered()
    {
        ApplyFilterAndSort(rebuild: true);
        OnPropertyChanged(nameof(IsFiltered));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyMessage));
    }

    partial void OnSnapshotChanged(WinUiLibrarySnapshot value) => NotifyDerived();

    partial void OnSortIndexChanged(int value) => ApplyFilterAndSort(rebuild: true);

    partial void OnEntriesChanged(IReadOnlyList<WinUiTimelineEntry> value) => NotifyDerived();

    public bool IsReplacingRows { get; private set; }

    private void ApplyFilterAndSort(bool rebuild = false)
    {
        var query = Scope.Apply(Snapshot.Timeline.Concat(_autoType).Where(IsWanted), item => item.Timestamp, item => item.TargetApp, DateTime.Now);
        Entries = SortIndex == 1
            ? query.OrderBy(item => item.Timestamp).ToList()
            : query.OrderByDescending(item => item.Timestamp).ToList();

        IsReplacingRows = true;
        if (rebuild) Groups = [];
        DayGroups.Sync(Groups, DayGroups.Build(Entries, item => item.Timestamp, day => HistoryFormat.DayHeading(day, DateTime.Today)));
        IsReplacingRows = false;
    }

    private bool IsWanted(WinUiTimelineEntry entry) =>
        IsSelectedActivity(entry) && (_searchMatches is null || _searchMatches.Contains(entry.Id));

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
        OnPropertyChanged(nameof(AveragePaceLabel));
    }
}

public partial class DictationsPageViewModel : ObservableObject, IDisposable
{
    private const string Ready = "Ready";

    private readonly WinUiLibraryContext _library;
    private readonly IAppDialogService _dialogs;
    private readonly WinUiDictationContext _dictation;
    private readonly IUiDispatcher _dispatcher;
    private long _loadedRevision;
    private bool _startRefused;
    private IReadOnlyList<PersistedDictation> _allItems = [];

    public DictationsPageViewModel(
        WinUiLibraryContext library,
        IAppDialogService dialogs,
        WinUiDictationContext dictation,
        IUiDispatcher dispatcher)
    {
        _library = library;
        _dialogs = dialogs;
        _dictation = dictation;
        _dispatcher = dispatcher;
        _dictation.Changed += OnDictationChanged;
        _library.HistoryChanged += OnHistoryChanged;
        Reload();
        UpdateDictationState();
    }

    private void OnDictationChanged(object? sender, EventArgs args) => _dispatcher.TryEnqueue(UpdateDictationState);

    private void OnHistoryChanged() => _dispatcher.TryEnqueue(ReloadIfChanged);

    public void Dispose()
    {
        _dictation.Changed -= OnDictationChanged;
        _library.HistoryChanged -= OnHistoryChanged;
    }

    [ObservableProperty]
    public partial IReadOnlyList<PersistedDictation> Items { get; private set; }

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

    public bool IsFiltered => Scope.IsActive;
    public string EmptyTitle => Scope.EmptyTitle("dictations");

    [ObservableProperty]
    public partial int DictationWords { get; private set; }

    [ObservableProperty]
    public partial string CurrentStreakLabel { get; private set; } = "0";

    [ObservableProperty]
    public partial string AveragePaceLabel { get; private set; } = "—";

    [ObservableProperty]
    public partial bool IsRecording { get; private set; }

    [ObservableProperty]
    public partial bool IsDictationBusy { get; private set; }

    public string RecordButtonLabel => IsRecording ? "Stop Voice Note" : "Record Voice Note";
    public bool CanToggleDictation => IsRecording || !IsDictationBusy;
    public string RuntimeStatus => IsRecording || IsDictationBusy || _startRefused ? _dictation.Status : "";

    public bool HasItems => Items.Count > 0;

    /// <summary>
    /// True when <paramref name="id"/> names a dictation currently in this profile's history.
    /// The page uses it to tell a real record id (handed over by a Timeline row activation) from
    /// the shell's navigation tag, so a stale or unknown id never selects the wrong row.
    /// </summary>
    public bool Contains(string? id) =>
        !string.IsNullOrWhiteSpace(id) &&
        _allItems.Any(item => string.Equals(item.Id, id, StringComparison.Ordinal));

    [RelayCommand]
    private void Refresh() => Reload();

    [RelayCommand(CanExecute = nameof(CanToggleDictation))]
    private async Task ToggleDictationAsync()
    {
        _startRefused = false;
        try
        {
            if (_dictation.IsRecording) await _dictation.StopFromDashboardAsync();
            else
            {
                await _dictation.StartFromDashboardAsync();
                _startRefused = !_dictation.IsRecording && _dictation.Status != Ready;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await _dialogs.ShowWarningAsync(exception.Message, "Dictation failed");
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

    partial void OnItemsChanged(IReadOnlyList<PersistedDictation> value) => OnPropertyChanged(nameof(HasItems));

    partial void OnSortIndexChanged(int value) => ApplyFilterAndSort(rebuild: true);

    partial void OnScopeChanged(HistoryScope value)
    {
        OnPropertyChanged(nameof(DateIndex));
        OnPropertyChanged(nameof(SelectedApp));
        ApplyFilterAndSort(rebuild: true);
        OnPropertyChanged(nameof(IsFiltered));
        OnPropertyChanged(nameof(EmptyTitle));
    }

    private void ReloadIfChanged()
    {
        if (_library.Revision != _loadedRevision) Reload();
    }

    private void Reload()
    {
        _loadedRevision = _library.Revision;
        _allItems = _library.ReadSnapshot().Dictations;
        var apps = HistoryApps.Distinct(_allItems.Select(TargetApp));
        if (!apps.SequenceEqual(AppOptions)) AppOptions = apps;
        var dates = HistoryFormat.AvailableDateFilters(_allItems.Count == 0 ? null : _allItems[^1].Timestamp.ToLocalTime(), DateTime.Now);
        if (!dates.SequenceEqual(DateOptions)) DateOptions = dates;
        if (DateIndex >= DateOptions.Count) DateIndex = 0;
        ApplyFilterAndSort();
    }

    private static DictationApp? TargetApp(PersistedDictation item) => HistoryApps.Of(item.AppId, item.AppName);

    public bool IsReplacingRows { get; private set; }

    private void ApplyFilterAndSort(bool rebuild = false)
    {
        var query = Scope.Apply(_allItems, item => item.Timestamp, TargetApp, DateTime.Now).ToList();

        var totals = LibraryMetrics.Summarize(
            query.Select(item => (item.Timestamp, LibraryMetrics.CountWords(item.Text), item.DurationMs)), DateTime.Today);
        DictationWords = totals.Words;
        CurrentStreakLabel = totals.CurrentStreakDays.ToString("N0");
        AveragePaceLabel = totals.AverageWordsPerMinute == 0 ? "—" : totals.AverageWordsPerMinute.ToString("N0");

        Items = SortIndex == 1
            ? query.OrderBy(item => item.Timestamp).ToList()
            : query.OrderByDescending(item => item.Timestamp).ToList();

        IsReplacingRows = true;
        if (rebuild) Groups = [];
        DayGroups.Sync(Groups, DayGroups.Build(Items, item => item.Timestamp, day => HistoryFormat.DayHeading(day, DateTime.Today)));
        IsReplacingRows = false;
    }

    private void UpdateDictationState()
    {
        IsRecording = _dictation.IsRecording;
        IsDictationBusy = _dictation.IsBusy;
        if (_dictation.Status == Ready) _startRefused = false;
        OnPropertyChanged(nameof(RecordButtonLabel));
        OnPropertyChanged(nameof(CanToggleDictation));
        OnPropertyChanged(nameof(RuntimeStatus));
        ToggleDictationCommand.NotifyCanExecuteChanged();
        if (!IsRecording && !IsDictationBusy) ReloadIfChanged();
    }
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
        var choice = await _dialogs.ConfirmDestructiveAsync("Discard this recovered audio? Saved written notes and any original meeting will be kept.",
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
        var choice = await _dialogs.ConfirmDestructiveAsync(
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
