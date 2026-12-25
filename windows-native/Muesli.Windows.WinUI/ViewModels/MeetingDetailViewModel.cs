using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.ViewModels;

public enum MeetingDetailTab
{
    Summary,
    UserNotes,
    Transcript
}

public partial class MeetingDetailViewModel : ObservableObject, IDisposable
{
    private const string DefaultTemplate = "Standard Meeting Notes";
    private static readonly TimeSpan AutosaveDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan AutosaveRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CopiedLabelDuration = TimeSpan.FromSeconds(2);

    [Flags]
    private enum PendingEdits
    {
        None = 0,
        Title = 1,
        Summary = 2,
        UserNotes = 4,
        Transcript = 8
    }

    private sealed record MeetingNotesSnapshot(string Summary, string Title, string TemplateName);

    private readonly WinUiLibraryContext _library;
    private readonly IClipboardService _clipboard;
    private readonly IFilePickerService _filePickers;
    private readonly IAppDialogService _dialogs;
    private readonly IUiDispatcher _dispatcher;
    private readonly WinUiSettingsContext _settings;
    private readonly WinUiMeetingDetailContext _runtime;
    private readonly WinUiMeetingContext _meetings;
    private PersistedMeeting? _meeting;
    private RetranscriptionCandidate? _candidate;
    private int _disposed;
    private CancellationTokenSource? _autosave;
    private PendingEdits _pending;
    private string _transcriptBeforeEditing = "";
    private MeetingNotesSnapshot? _notesBeforeGeneration;

    public MeetingDetailViewModel(
        WinUiLibraryContext library,
        WinUiSettingsContext settings,
        WinUiMeetingContext meetings,
        IClipboardService clipboard,
        IFilePickerService filePickers,
        IAppDialogService dialogs,
        IUiDispatcher dispatcher)
    {
        _library = library;
        _settings = settings;
        _meetings = meetings;
        _clipboard = clipboard;
        _filePickers = filePickers;
        _dialogs = dialogs;
        _dispatcher = dispatcher;
        _runtime = new WinUiMeetingDetailContext(library, settings);
        _runtime.PlaybackChanged += (_, args) => _dispatcher.TryEnqueue(() => UpdatePlayback(args));
        _meetings.Changed += OnMeetingRuntimeChanged;
        _meetings.DocumentWork.Changed += OnDocumentWorkChanged;
        BuiltInTemplates = MeetingSummaryService.BuiltInTemplateNames;
        CustomTemplates = library.LoadMeetingTemplates().Select(template => template.Name)
            .Except(BuiltInTemplates, StringComparer.OrdinalIgnoreCase)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    [ObservableProperty] public partial string Title { get; set; } = "Meeting";
    // macOS meetingIdentity: calendar date · clock duration · word count, each with its icon.
    [ObservableProperty] public partial string MetadataDate { get; private set; } = "";
    [ObservableProperty] public partial string MetadataDuration { get; private set; } = "";
    [ObservableProperty] public partial string MetadataWords { get; private set; } = "";
    [ObservableProperty] public partial string Summary { get; private set; } = "";
    [ObservableProperty] public partial string SummaryDraft { get; set; } = "";
    [ObservableProperty] public partial string Transcript { get; private set; } = "";
    [ObservableProperty] public partial string TranscriptDraft { get; set; } = "";
    [ObservableProperty] public partial string ManualNotes { get; set; } = "";
    [ObservableProperty] public partial string StatusMessage { get; private set; } = "";
    [ObservableProperty] public partial bool IsStatusOpen { get; set; }
    [ObservableProperty] public partial bool IsStatusError { get; private set; }
    [ObservableProperty] public partial bool IsStatusWarning { get; private set; }
    [ObservableProperty] public partial bool HasMeeting { get; private set; }
    [ObservableProperty] public partial bool HasRecording { get; private set; }
    [ObservableProperty] public partial bool HasGeneratedSummary { get; private set; }
    [ObservableProperty] public partial bool HasSavedTranscript { get; private set; }
    [ObservableProperty] public partial bool HasHealthWarnings { get; private set; }
    [ObservableProperty] public partial MeetingDetailTab SelectedTab { get; set; } = MeetingDetailTab.Summary;
    [ObservableProperty] public partial bool IsWorking { get; private set; }
    [ObservableProperty] public partial double WorkProgress { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<string> HealthWarnings { get; private set; } = [];
    [ObservableProperty] public partial bool HasAutomationResult { get; private set; }
    [ObservableProperty] public partial string AutomationStatusLabel { get; private set; } = PostMeetingAutomationDiagnostics.StatusLabel(null);
    [ObservableProperty] public partial string AutomationDiagnostics { get; private set; } = PostMeetingAutomationDiagnostics.NoResultMessage;
    [ObservableProperty] public partial string AutomationRawOutput { get; private set; } = "";
    [ObservableProperty] public partial bool HasAutomationRawOutput { get; private set; }
    [ObservableProperty] public partial string SelectedTemplate { get; set; } = DefaultTemplate;
    [ObservableProperty] public partial IReadOnlyList<MeetingPlaybackTrack> PlaybackTracks { get; private set; } = [];
    [ObservableProperty] public partial MeetingPlaybackTrack? SelectedPlaybackTrack { get; set; }
    [ObservableProperty] public partial IReadOnlyDictionary<string, string> SpeakerAliases { get; private set; } = new Dictionary<string, string>();
    [ObservableProperty] public partial IReadOnlyList<TranscriptChatMessage> TranscriptTurns { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<TranscriptChatMessage> CandidateTurns { get; private set; } = [];
    [ObservableProperty] public partial bool ShowsCandidate { get; set; }
    [ObservableProperty] public partial bool HasCandidate { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<double> WaveformPeaks { get; private set; } = [];
    [ObservableProperty] public partial bool IsPlaying { get; private set; }
    [ObservableProperty] public partial double PlaybackSeconds { get; set; }
    [ObservableProperty] public partial double PlaybackDurationSeconds { get; private set; }

    /// <summary>
    /// Raised after this page changes something the shell rail counts — a folder move or a
    /// delete. The page turns it into the existing <c>RefreshMeetingFolders</c> call so the rail
    /// recomputes through <c>MeetingFolderListItem.BuildTree</c> rather than keeping the numbers
    /// it had before. No count is calculated here.
    /// </summary>
    public event EventHandler? LibraryChanged;

    /// <summary>Raised when the meeting this page was showing no longer exists.</summary>
    public event EventHandler? MeetingRemoved;
    public event EventHandler? RecordingStarted;
    public string MeetingId => _meeting?.Id ?? "";
    public string StoredTranscript => _meeting?.Transcript ?? "";

    // macOS threadBreadcrumb: the predecessor link, "Thread · N meetings", then the follow-ups.
    [ObservableProperty] public partial MeetingThreadLink? ThreadPredecessor { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<MeetingThreadLink> ThreadSuccessors { get; private set; } = [];
    [ObservableProperty] public partial string ThreadCountLabel { get; private set; } = "";
    public bool HasThread => ThreadCountLabel.Length > 0;
    public bool HasThreadPredecessor => ThreadPredecessor is not null;
    public bool HasManySuccessors => ThreadSuccessors.Count > 1;
    public string FollowUpsHeading => $"Follow-ups ({ThreadSuccessors.Count})";

    public bool ShowSummaryTab => HasMeeting && SelectedTab == MeetingDetailTab.Summary;
    public bool ShowUserNotesTab => HasMeeting && SelectedTab == MeetingDetailTab.UserNotes;
    public bool ShowTranscriptTab => HasMeeting && SelectedTab == MeetingDetailTab.Transcript;

    /// <summary>macOS editing mode: Edit Notes / Edit Transcript in the "…" menu, Done to save.</summary>
    [ObservableProperty] public partial bool IsEditing { get; private set; }
    [ObservableProperty] public partial string SaveLabel { get; private set; } = "";
    public string EditLabel => SelectedTab == MeetingDetailTab.Transcript ? "Edit Transcript" : "Edit Notes";
    public bool IsEditingSummary => IsEditing && ShowSummaryTab;
    public bool IsEditingTranscript => IsEditing && ShowTranscriptTab;
    public bool ShowsEditor => IsEditing || ShowUserNotesTab;
    public bool ShowsReader => HasMeeting && !ShowsEditor;
    public bool ShowsActions => HasMeeting && !IsEditing;
    public bool CanEditCurrent => CanWork && !HasCandidate && SelectedTab switch
    {
        MeetingDetailTab.Summary => HasGeneratedSummary,
        MeetingDetailTab.Transcript => true,
        _ => false
    };
    public bool OffersEditing => HasMeeting && SelectedTab != MeetingDetailTab.UserNotes
        && (SelectedTab == MeetingDetailTab.Transcript || HasGeneratedSummary);

    public bool ShowSummaryDocument => ShowSummaryTab && HasGeneratedSummary && !IsEditing;
    public bool ShowSummaryInvitation => ShowSummaryTab && !HasGeneratedSummary && HasSavedTranscript && !IsWorking;
    public bool ShowNothingToSummarize => ShowSummaryTab && !HasGeneratedSummary && !HasSavedTranscript;
    public bool ShowSavedTranscript => ShowTranscriptTab && !IsEditing && HasSavedTranscript && !(HasCandidate && ShowsCandidate);
    public bool ShowCandidateTranscript => ShowTranscriptTab && !IsEditing && HasCandidate && ShowsCandidate;
    public bool ShowNoTranscript => ShowTranscriptTab && !IsEditing && !HasSavedTranscript && !HasCandidate;
    public bool ShowCandidateBanner => ShowTranscriptTab && HasCandidate;
    public bool ShowCopy => ShowsActions && (SelectedTab switch
    {
        MeetingDetailTab.Summary => HasGeneratedSummary,
        MeetingDetailTab.UserNotes => !string.IsNullOrWhiteSpace(ManualNotes),
        _ => HasSavedTranscript
    });
    public string CopyHint => SelectedTab switch
    {
        MeetingDetailTab.Summary => "Copy the summary",
        MeetingDetailTab.UserNotes => "Copy your notes",
        _ => "Copy the transcript"
    };
    public bool HasMetadataDuration => MetadataDuration.Length > 0;
    public string FolderAccessibleName => HasFolder ? $"Folder: {FolderLabel}" : FolderLabel;
    public bool IsProgressUnknown => IsWorking && WorkProgress <= 0;
    public bool CanCancelWork => _meeting is not null && _meetings.DocumentWork.IsRunningFor(_meeting.Id);
    public string SummaryDisclosure
    {
        get
        {
            var settings = _settings.Load();
            return SummaryProviderDisclosure.DisclosureFor(
                settings.MeetingSummaryProvider, settings.OllamaEndpoint, settings.LmStudioEndpoint, settings.CustomLlmEndpoint);
        }
    }
    public string NoTranscriptHint => HasRecording
        ? "Choose Re-transcribe in the … menu to write one from the saved recording."
        : "This meeting was saved without a recording, so there is nothing to transcribe.";
    public bool HasTrackChoice => PlaybackTracks.Count > 1;

    [ObservableProperty] public partial string AppliedTemplate { get; private set; } = "";
    public bool HasPendingTemplate => HasMeeting && !IsWorking && !IsEditing && HasGeneratedSummary && SelectedTemplate != AppliedTemplate;
    public string PendingTemplateLabel => $"{SelectedTemplate} is selected. Applying it writes these notes again.";
    public string TemplateMenuLabel => $"Template: {SelectedTemplate}";
    public string SummaryActionLabel => !HasGeneratedSummary ? "Generate Notes" : HasPendingTemplate ? "Apply Template" : "Re-summarize";
    public string ExportCurrentLabel => SelectedTab == MeetingDetailTab.Transcript ? "Export Transcript" : "Export Notes";
    [ObservableProperty] public partial string CopyLabel { get; private set; } = "Copy";
    [ObservableProperty] public partial string StatusActionLabel { get; private set; } = "";
    public bool HasStatusAction => StatusActionLabel.Length > 0;
    private Func<Task>? _statusAction;

    /// <summary>The folder pill: the folder's path, or "Add to folder".</summary>
    [ObservableProperty] public partial string FolderLabel { get; private set; } = "Add to folder";
    public bool HasFolder => _meeting?.FolderId is not null;
    public string? FolderId => _meeting?.FolderId;
    public string? RecordingPath => _meeting is null ? null
        : new[] { _meeting.MicrophoneAudioPath, _meeting.SystemAudioPath, _meeting.SourcePath }.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path));
    public bool HasRecordingFile => RecordingPath is not null;
    public bool CanContinueMeeting => CanWork && !IsEditing && _meeting is not null && MeetingContinuation.CanContinue(_meeting)
        && !_meetings.IsRecording && !_meetings.IsPaused && !_meetings.IsBusy;
    public bool CanFollowUp => CanContinueMeeting && _library.SupportsMeetingThreads;

    [RelayCommand(CanExecute = nameof(CanContinueMeeting))]
    private async Task ResumeFinishedAsync() => await ContinueMeetingAsync(false);

    [RelayCommand(CanExecute = nameof(CanFollowUp))]
    private async Task StartFollowUpAsync() => await ContinueMeetingAsync(true);

    private async Task ContinueMeetingAsync(bool followUp)
    {
        if (_meeting is null || !SavePendingEdits()) return;
        _runtime.Stop();
        SetWorking(true, followUp ? "Starting follow-up…" : "Resuming meeting…");
        try
        {
            if (followUp) await _meetings.StartFollowUpAsync(_meeting.Id);
            else await _meetings.ResumeFinishedAsync(_meeting.Id);
            RecordingStarted?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { ShowStatus($"Could not start recording: {exception.Message}", true); }
        finally { SetWorking(false); }
    }

    private void OnMeetingRuntimeChanged(object? sender, EventArgs args) => _dispatcher.TryEnqueue(() =>
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        SyncBackgroundNotes();
        RefreshBackgroundFields();
        NotifyCommands();
        NotifyPresentation();
    });

    private void OnDocumentWorkChanged(object? sender, EventArgs args)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        SyncBackgroundNotes();
        OnPropertyChanged(nameof(CanCancelWork));
    }

    private const string WritingNotes = "Writing notes…";
    private const string Retranscribing = "Re-transcribing the saved recording…";
    private const string IdentifyingSpeakers = "Identifying speakers…";

    private bool _notesInBackground;
    private bool _ownsWork;

    /// <summary>
    /// Stop frees the app as soon as the transcript is saved and writes the notes afterwards. While
    /// they are written this page is busy ("Writing notes…": Edit, Generate and Resume wait), and
    /// when they land the page shows them.
    /// </summary>
    private void SyncBackgroundNotes()
    {
        if (_meeting is null) return;
        if (_ownsWork)
        {
            ShowDocumentWork(_meeting.Id);
            return;
        }
        var writing = _meetings.IsWritingNotes(_meeting.Id) || _meetings.DocumentWork.IsRunningFor(_meeting.Id);
        if (writing != _notesInBackground)
        {
            _notesInBackground = writing;
            if (writing)
            {
                if (IsEditing && SavePendingEdits()) IsEditing = false;
                SetWorking(true, WritingNotes);
            }
            else
            {
                SetWorking(false);
                if (_library.FindMeeting(_meeting.Id) is not { } stored) return;
                _meeting = stored;
                ApplyMeeting(stored);
                RecoverCandidate(stored.Id);
            }
        }
        if (writing) ShowDocumentWork(_meeting.Id);
    }

    private void ShowDocumentWork(string meetingId)
    {
        if (!_meetings.DocumentWork.IsRunningFor(meetingId)) return;
        StatusMessage = _meetings.DocumentWork.Label(meetingId);
        WorkProgress = _meetings.DocumentWork.Percent(meetingId);
    }

    private void RecoverCandidate(string meetingId)
    {
        if (_meetings.DocumentWork.IsRunningFor(meetingId) || _runtime.RecoverCandidate(meetingId) is not { Candidate: { } recovered } recovery) return;
        SetCandidate(recovered);
        ShowStatus(recovery.Status);
    }

    /// <summary>
    /// Auto-export, the post-meeting program and a "Don't Keep Audio" answer update a meeting after
    /// its page may already be open. Only those fields are refreshed; the editors are left alone.
    /// </summary>
    private void RefreshBackgroundFields()
    {
        if (_meeting is null || _library.FindMeeting(_meeting.Id) is not { } stored) return;
        var refreshed = _meeting with
        {
            AutomationResult = stored.AutomationResult,
            SourcePath = stored.SourcePath,
            MicrophoneAudioPath = stored.MicrophoneAudioPath,
            SystemAudioPath = stored.SystemAudioPath
        };
        if (refreshed == _meeting) return;
        _meeting = refreshed;
        ApplyAutomationDiagnostics(refreshed);
        ApplyRecording(refreshed);
    }

    public IReadOnlyList<string> BuiltInTemplates { get; }
    public IReadOnlyList<string> CustomTemplates { get; }
    public bool CanWork => HasMeeting && !IsWorking;
    public bool CanRetranscribe => CanWork && _hasWholeRecording && !IsEditing && !HasCandidate;

    /// <summary>
    /// Generating notes needs a *saved* transcript, not a draft in the editor: the generator reads
    /// the stored meeting. Without this gate the button stayed enabled on a transcript-less meeting
    /// and pressing it did nothing at all — no progress, no message, no error.
    /// </summary>
    public bool CanGenerateSummary => CanWork && HasSavedTranscript && !IsEditing;

    public bool IsMissing => !HasMeeting;
    public bool HasWaveform => WaveformPeaks.Count > 0;
    public double PlaybackProgress => PlaybackDurationSeconds > 0 ? PlaybackSeconds / PlaybackDurationSeconds : 0;
    public string PlayPauseGlyph => IsPlaying ? "\uE769" : "\uE768";
    public string PlayPauseLabel => IsPlaying ? "Pause recording" : "Play recording";
    public string PlaybackTimeLabel =>
        $"{FormatTime(TimeSpan.FromSeconds(PlaybackSeconds))} / {FormatTime(TimeSpan.FromSeconds(PlaybackDurationSeconds))}";

    public void Load(string meetingId)
    {
        SavePendingEdits();
        _pending = PendingEdits.None;
        _notesBeforeGeneration = null;
        _meeting = _library.FindMeeting(meetingId);
        HasMeeting = _meeting is not null;
        if (_meeting is null)
        {
            ShowMissing();
            return;
        }

        IsEditing = false;
        SaveLabel = "";
        ApplyMeeting(_meeting);
        // macOS opens the notes when there are generated notes and the transcript otherwise.
        SelectedTab = HasGeneratedSummary ? MeetingDetailTab.Summary
            : HasSavedTranscript ? MeetingDetailTab.Transcript : MeetingDetailTab.UserNotes;
        ClearCandidate();
        _notesInBackground = false;
        SyncBackgroundNotes();
        RecoverCandidate(_meeting.Id);
        NotifyCommands();
        NotifyPresentation();
    }

    private void ShowMissing()
    {
        Title = "Meeting not found";
        HasMeeting = false;
        HasGeneratedSummary = false;
        HasSavedTranscript = false;
        HasHealthWarnings = false;
        HealthWarnings = [];
        ApplyAutomationDiagnostics(null);
        HasRecording = false;
        ClearCandidate();
        NotifyCommands();
        NotifyPresentation();
    }

    partial void OnHasMeetingChanged(bool value) => NotifyPresentation();

    partial void OnSelectedTabChanged(MeetingDetailTab value)
    {
        if (SavePendingEdits()) SaveLabel = "";
        if (IsEditing)
        {
            IsEditing = false;
            if (_meeting is not null && _pending == PendingEdits.None) ApplyMeeting(_meeting);
        }
        CopyLabel = "Copy";
        NotifyPresentation();
        NotifyCommands();
    }

    partial void OnIsEditingChanged(bool value)
    {
        NotifyPresentation();
        NotifyCommands();
    }

    partial void OnMetadataDurationChanged(string value) => OnPropertyChanged(nameof(HasMetadataDuration));
    partial void OnFolderLabelChanged(string value) => OnPropertyChanged(nameof(FolderAccessibleName));
    partial void OnWorkProgressChanged(double value) => OnPropertyChanged(nameof(IsProgressUnknown));
    partial void OnShowsCandidateChanged(bool value) => NotifyPresentation();
    partial void OnStatusActionLabelChanged(string value) => OnPropertyChanged(nameof(HasStatusAction));

    partial void OnSelectedTemplateChanged(string value) => NotifyPresentation();
    partial void OnAppliedTemplateChanged(string value) => NotifyPresentation();

    private bool _applying;

    partial void OnTitleChanged(string value) => Edited(PendingEdits.Title);

    partial void OnSummaryDraftChanged(string value)
    {
        if (!IsEditing || _applying) return;
        Summary = value;
        Edited(PendingEdits.Summary);
    }

    partial void OnManualNotesChanged(string value)
    {
        Edited(PendingEdits.UserNotes);
        OnPropertyChanged(nameof(ShowCopy));
    }

    partial void OnTranscriptDraftChanged(string value)
    {
        if (!IsEditing || _applying) return;
        if (!_pending.HasFlag(PendingEdits.Transcript) && TextLines.Merge(Transcript, value) == Transcript) return;
        Edited(PendingEdits.Transcript);
    }

    private void Edited(PendingEdits edit)
    {
        if (_meeting is null || _applying || Volatile.Read(ref _disposed) != 0) return;
        _pending |= edit;
        SaveLabel = "Saving…";
        ScheduleAutosave(AutosaveDelay);
    }

    private void ScheduleAutosave(TimeSpan delay)
    {
        _autosave?.Cancel();
        var autosave = _autosave = new CancellationTokenSource();
        _ = Task.Delay(delay, autosave.Token).ContinueWith(
            _ => _dispatcher.TryEnqueue(() => { if (!autosave.IsCancellationRequested) SavePendingEdits(); }),
            TaskContinuationOptions.OnlyOnRanToCompletion);
    }

    public bool SavePendingEdits()
    {
        _autosave?.Cancel();
        if (_pending == PendingEdits.None || _meeting is null) return true;
        var writing = _pending;
        try
        {
            if (_library.FindMeeting(_meeting.Id) is not { } saved)
            {
                _pending = PendingEdits.None;
                SaveLabel = "";
                ShowStatus("This meeting was deleted, so your latest changes were not saved.", true);
                return true;
            }
            if (writing.HasFlag(PendingEdits.Summary) && saved.Summary != _meeting.Summary && Summary != saved.Summary)
                throw new InvalidOperationException("New notes were written for this meeting meanwhile. Copy your text, then open the meeting again.");
            var updated = WithEdits(saved, writing);
            if (updated != saved && !_library.UpdateMeeting(updated)) throw new InvalidOperationException("The meeting no longer exists.");
            _meeting = updated;
            _pending &= PendingEdits.Transcript;
            if (writing.HasFlag(PendingEdits.Transcript)) SaveTranscriptEdit();
            _pending = PendingEdits.None;
            SaveLabel = "Saved";
            if (updated.Title != saved.Title) LibraryChanged?.Invoke(this, EventArgs.Empty);
            HasSavedTranscript = !string.IsNullOrWhiteSpace(_meeting.Transcript);
            MetadataWords = FormatWords(_meeting.WordCount);
            return true;
        }
        catch (Exception exception)
        {
            SaveLabel = "Not saved";
            ShowStatus($"Your latest changes are not saved yet: {exception.Message} They stay on this page, and muesli keeps trying.", true);
            if (Volatile.Read(ref _disposed) == 0) ScheduleAutosave(AutosaveRetryDelay);
            return false;
        }
    }

    private PersistedMeeting WithEdits(PersistedMeeting saved, PendingEdits edits)
    {
        var updated = saved;
        if (edits.HasFlag(PendingEdits.Title) && Title.Trim() != saved.Title) updated = MeetingNotesComposer.ApplyManualTitle(updated, Title);
        if (edits.HasFlag(PendingEdits.UserNotes) && ManualNotes != saved.ManualNotes) updated = MeetingNotesComposer.ApplyManualNotes(updated, ManualNotes);
        if (edits.HasFlag(PendingEdits.Summary) && Summary != saved.Summary) updated = updated with { Summary = Summary };
        return updated;
    }

    private void SaveTranscriptEdit()
    {
        if (_meeting is null) return;
        var original = _meeting.Transcript ?? "";
        var stored = TextLines.Merge(original, SpeakerAliasService.Restore(TranscriptDraft, original, _meeting.SpeakerAliases));
        if (stored == original) return;
        var result = _runtime.SaveTranscript(_meeting, stored);
        if (!result.Succeeded || result.Meeting is null) throw new InvalidOperationException(result.Status);
        _meeting = result.Meeting;
    }

    public void CommitTitle()
    {
        SavePendingEdits();
        if (_meeting is null || Title == _meeting.Title) return;
        _applying = true;
        try { Title = _meeting.Title; }
        finally { _applying = false; }
    }

    public bool SaveChecklist(string markdown)
    {
        if (_meeting is null || !SavePendingEdits()) return false;
        try
        {
            if (_library.FindMeeting(_meeting.Id) is not { } saved || saved.Summary != Summary)
                throw new InvalidOperationException("These notes changed somewhere else. Open the meeting again.");
            var updated = saved with { Summary = markdown };
            if (!_library.UpdateMeeting(updated)) throw new InvalidOperationException("The meeting no longer exists.");
            _meeting = updated;
            Summary = markdown;
            return true;
        }
        catch (Exception exception)
        {
            ShowStatus($"Could not save the checklist: {exception.Message}", true);
            return false;
        }
    }

    /// <summary>The folder popover: null clears the folder (macOS toggles a checked folder off).</summary>
    public void MoveToFolder(string? folderId)
    {
        if (_meeting is null || !SavePendingEdits() || _meeting.FolderId == folderId) return;
        var updated = (_library.FindMeeting(_meeting.Id) ?? _meeting) with { FolderId = folderId };
        if (!_library.UpdateMeeting(updated)) { ShowStatus("The meeting no longer exists.", true); return; }
        _meeting = updated;
        ApplyFolder(updated);
        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    public void CreateFolderAndMove(string name)
    {
        try { MoveToFolder(_library.SaveMeetingFolder(null, name).Id); }
        catch (Exception exception) { ShowStatus($"Could not create the folder: {exception.Message}", true); }
    }

    /// <summary>
    /// Folders changed outside this page (created, renamed, moved or deleted in the sidebar). Only
    /// the folder shown is refreshed, never the title, notes or transcript being edited.
    /// </summary>
    public void RefreshFolders()
    {
        if (_meeting is null || _library.FindMeeting(_meeting.Id) is not { } stored) return;
        _meeting = _meeting with { FolderId = stored.FolderId };
        ApplyFolder(_meeting);
    }

    private void ApplyFolder(PersistedMeeting meeting)
    {
        FolderLabel = meeting.FolderId is { } id
            ? MeetingsPageViewModel.FolderPath(_library.History.LoadMeetingFolders(), id) ?? "Add to folder"
            : "Add to folder";
        OnPropertyChanged(nameof(HasFolder));
        OnPropertyChanged(nameof(FolderId));
    }

    /// <summary>Edit Notes / Edit Transcript, then Done saves what was edited.</summary>
    [RelayCommand]
    private async Task ToggleEditingAsync()
    {
        if (_meeting is null) return;
        if (!IsEditing)
        {
            if (!CanEditCurrent || !SavePendingEdits()) return;
            _transcriptBeforeEditing = _meeting.Transcript ?? "";
            SummaryDraft = Summary;
            TranscriptDraft = Transcript;
            SaveLabel = "";
            IsEditing = true;
            return;
        }
        if (!SavePendingEdits()) return;
        IsEditing = false;
        SaveLabel = "";
        ApplyMeeting(_meeting);
        if (!ShowTranscriptTab || _meeting.Transcript == _transcriptBeforeEditing) return;
        if (!HasGeneratedSummary || !CanGenerateSummary) return;
        var choice = await _dialogs.ConfirmAsync(
            "Your transcript edits may change the generated notes. Re-summarize now to update them from the edited transcript.",
            "Re-summarize Notes?", "Re-summarize", "Not Now");
        if (choice == AppDialogChoice.Primary) await GenerateSummaryCommand.ExecuteAsync(null);
    }

    public void ChooseTemplate(string template) => SelectedTemplate = template;

    [RelayCommand]
    private void KeepAppliedTemplate() => SelectedTemplate = AppliedTemplate;

    private MeetingExportMode CurrentDocument =>
        SelectedTab == MeetingDetailTab.Transcript ? MeetingExportMode.Transcript : MeetingExportMode.Notes;

    /// <summary>macOS Copy: the current tab with the export metadata header.</summary>
    [RelayCommand]
    private async Task CopyAsync(CancellationToken cancellationToken)
    {
        if (_meeting is null) return;
        SavePendingEdits();
        var item = CurrentExportItem(_meeting);
        if (SelectedTab == MeetingDetailTab.UserNotes) item = item with { Summary = "" };
        try
        {
            await _clipboard.SetTextAsync(
                MeetingExportFormatter.BuildVisibleDocument(item, CurrentDocument, _meeting.SpeakerAliases), cancellationToken);
            CopyLabel = "Copied";
            await Task.Delay(CopiedLabelDuration, cancellationToken);
            CopyLabel = "Copy";
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { ShowStatus($"Could not copy: {WinUiClipboardService.DescribeFailure(exception)}", true); }
    }

    /// <summary>
    /// The saved meeting with the title and notes as they are on the page now, so Copy and Export
    /// match what is on screen even when saving them failed.
    /// </summary>
    private Muesli.Windows.MeetingItem CurrentExportItem(PersistedMeeting meeting) => ToMeetingItem(meeting) with
    {
        Title = string.IsNullOrWhiteSpace(Title) ? meeting.Title : Title.Trim(),
        Summary = Summary,
        ManualNotes = ManualNotes
    };

    [RelayCommand] private Task ExportCurrentAsync(CancellationToken cancellationToken) => ExportAsync(CurrentDocument, cancellationToken);

    [RelayCommand] private Task ExportFullMeetingAsync(CancellationToken cancellationToken) =>
        ExportAsync(MeetingExportMode.FullMeeting, cancellationToken);

    /// <summary>macOS Show Recording: reveals the retained audio in Explorer.</summary>
    [RelayCommand]
    private void ShowRecording()
    {
        if (RecordingPath is not { } path) return;
        try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\""); }
        catch (Exception exception) { ShowStatus($"Could not show the recording: {exception.Message}", true); }
    }

    partial void OnHasSavedTranscriptChanged(bool value) => NotifyCommands();

    partial void OnPlaybackSecondsChanged(double value)
    {
        OnPropertyChanged(nameof(PlaybackTimeLabel));
        OnPropertyChanged(nameof(PlaybackProgress));
    }

    partial void OnPlaybackDurationSecondsChanged(double value)
    {
        OnPropertyChanged(nameof(PlaybackTimeLabel));
        OnPropertyChanged(nameof(PlaybackProgress));
    }

    partial void OnIsPlayingChanged(bool value)
    {
        OnPropertyChanged(nameof(PlayPauseGlyph));
        OnPropertyChanged(nameof(PlayPauseLabel));
    }

    [RelayCommand(CanExecute = nameof(CanGenerateSummary))]
    private async Task GenerateSummaryAsync()
    {
        if (_meeting is null || string.IsNullOrWhiteSpace(_meeting.Transcript) || !SavePendingEdits()) return;
        var before = new MeetingNotesSnapshot(_meeting.Summary, _meeting.Title, _meeting.TemplateName ?? "");
        var meeting = _meeting;
        var label = HasGeneratedSummary ? "Writing the notes again…" : "Writing notes from the transcript…";
        SetWorking(true, label);
        _ownsWork = true;
        try
        {
            var result = await _meetings.DocumentWork.RunAsync(
                meeting.Id, label, cancellationToken => _runtime.GenerateSummaryAsync(meeting, SelectedTemplate, cancellationToken));
            if (Volatile.Read(ref _disposed) != 0) return;
            if (_library.FindMeeting(meeting.Id) is not { } stored) { _meeting = null; ShowMissing(); return; }
            _meeting = stored;
            ApplyMeeting(stored);
            var staysOnUserNotes = SelectedTab == MeetingDetailTab.UserNotes;
            if (!staysOnUserNotes) SelectedTab = MeetingDetailTab.Summary;
            _notesBeforeGeneration = before.Summary.Length > 0 ? before : null;
            var fellBack = result.UsedLocalFallback && result.SafeFailureReason is not null;
            if (fellBack)
                ShowNotice($"Notes were written on this PC instead. {ProviderFailureText.Describe(result.SafeFailureReason!, result.Provider)}",
                    "Try Again", RetrySummaryAsync, isWarning: true);
            else if (_notesBeforeGeneration is not null)
                ShowNotice("The notes were written again.", "Undo", UndoSummaryAsync);
            else if (staysOnUserNotes)
                ShowNotice("The notes are ready.", "Show", () => OpenTabAsync(MeetingDetailTab.Summary));
        }
        catch (OperationCanceledException) { ShowStatus("Summary generation cancelled."); }
        catch (Exception exception)
        {
            ShowStatus($"Could not generate notes: {exception.Message} The transcript and your notes are safe.", true, "Try Again", RetrySummaryAsync);
        }
        finally { EndOwnWork(); }
    }

    private void EndOwnWork()
    {
        _ownsWork = false;
        SetWorking(false);
    }

    private Task OpenTabAsync(MeetingDetailTab tab)
    {
        SelectedTab = tab;
        return Task.CompletedTask;
    }

    private Task RetrySummaryAsync() => CanGenerateSummary ? GenerateSummaryCommand.ExecuteAsync(null) : Task.CompletedTask;

    private Task UndoSummaryAsync()
    {
        if (_notesBeforeGeneration is not { } before || _meeting is null || IsEditing || !SavePendingEdits()) return Task.CompletedTask;
        try
        {
            if (_library.FindMeeting(_meeting.Id) is not { } saved) { ShowMissing(); return Task.CompletedTask; }
            var restored = saved with
            {
                Summary = before.Summary, TemplateName = before.TemplateName, Title = saved.TitleIsManual ? saved.Title : before.Title
            };
            if (!_library.UpdateMeeting(restored)) throw new InvalidOperationException("The meeting no longer exists.");
            _notesBeforeGeneration = null;
            _meeting = restored;
            ApplyMeeting(restored);
            LibraryChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception exception) { ShowStatus($"Could not bring the previous notes back: {exception.Message}", true); }
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task RunStatusActionAsync()
    {
        var action = _statusAction;
        IsStatusOpen = false;
        if (action is not null) await action();
    }

    [RelayCommand(CanExecute = nameof(CanRetranscribe))]
    private async Task RetranscribeAsync()
    {
        if (_meeting is null || !SavePendingEdits()) return;
        var meetingId = _meeting.Id;
        SetWorking(true, Retranscribing);
        _ownsWork = true;
        try
        {
            var progress = new Progress<TranscriptionProgress>(value => _meetings.DocumentWork.Report(
                meetingId,
                value.Stage == TranscriptionStage.IdentifyingSpeakers ? IdentifyingSpeakers : Retranscribing,
                Math.Clamp((value.Fraction ?? 0) * 100, 0, 100)));
            var result = await _meetings.DocumentWork.RunAsync(
                meetingId, Retranscribing, cancellationToken => _runtime.RetranscribeAsync(meetingId, progress, cancellationToken));
            if (Volatile.Read(ref _disposed) != 0) return;
            if (result.Candidate is { } candidate) SetCandidate(candidate);
            if (result.Warning is { } warning) ShowNotice(warning, isWarning: true);
            else if (result.Candidate is not null && SelectedTab == MeetingDetailTab.UserNotes)
                ShowNotice("The new transcript is ready.", "Show", () => OpenTabAsync(MeetingDetailTab.Transcript));
            else ShowStatus(result.Status, !result.Succeeded);
        }
        catch (OperationCanceledException) { ShowStatus("Re-transcription cancelled."); }
        catch (Exception exception) { ShowStatus($"Re-transcription failed: {exception.Message}", true); }
        finally { EndOwnWork(); }
    }

    [RelayCommand]
    private void CancelWork()
    {
        if (_meeting is not null) _meetings.DocumentWork.Cancel(_meeting.Id);
    }

    [RelayCommand]
    private async Task AcceptCandidateAsync()
    {
        if (_meeting is null || _candidate is null || !SavePendingEdits()) return;
        var result = _runtime.AcceptCandidate(_meeting.Id, _candidate.CandidateId);
        if (result.Meeting is not null)
        {
            _meeting = result.Meeting;
            ApplyMeeting(_meeting);
        }
        if (result.Succeeded) ClearCandidate();
        ShowStatus(result.Status, !result.Succeeded);
        if (!result.Succeeded || !HasGeneratedSummary || !CanGenerateSummary) return;
        var choice = await _dialogs.ConfirmAsync(
            "The transcript changed. Re-summarize now to update the generated notes from the new transcript.",
            "Re-summarize Notes?", "Re-summarize", "Not Now");
        if (choice == AppDialogChoice.Primary) await GenerateSummaryCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void RejectCandidate()
    {
        if (_meeting is null || _candidate is null) return;
        var result = _runtime.RejectCandidate(_meeting.Id, _candidate.CandidateId);
        ClearCandidate();
        ShowStatus(result.Status, !result.Succeeded);
    }

    private async Task ExportAsync(MeetingExportMode mode, CancellationToken cancellationToken)
    {
        if (_meeting is null) return;
        SavePendingEdits();
        try
        {
            var model = CurrentExportItem(_meeting);
            var markdown = MeetingExportFormatter.BuildMarkdown(model, mode, _meeting.SpeakerAliases);
            var suggestedName = Path.ChangeExtension(MeetingExportFormatter.SuggestFilename(model, mode), ".md");
            var pickerTitle = mode switch
            {
                MeetingExportMode.Notes => "Export notes",
                MeetingExportMode.Transcript => "Export transcript",
                _ => "Export meeting"
            };
            var picked = await _filePickers.PickSaveFileAsync(
                new FilePickerRequest(pickerTitle, MeetingDocumentWriter.ExportExtensions, suggestedName), cancellationToken);
            if (picked is null) return;
            await Task.Run(() => MeetingDocumentWriter.Write(markdown, picked.Path), cancellationToken);
            // Like macOS, the export opens in the user's default app; that is the confirmation. The
            // status line is only the fallback for when nothing on this PC can open the file.
            if (!TryOpenExportedFile(picked.Path)) ShowNotice($"Exported to {picked.DisplayName}.");
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { ShowStatus($"Could not export: {exception.Message}", true); }
    }

    private static bool TryOpenExportedFile(string path)
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo { FileName = path, UseShellExecute = true });
            return true;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            // No app is associated with the file type, or the shell refused: the file is still saved.
            return false;
        }
    }

    [RelayCommand]
    private async Task DeleteMeetingAsync(CancellationToken cancellationToken)
    {
        if (_meeting is null) return;
        var meetingId = _meeting.Id;
        // Delete now sits behind the "…" menu, so the dialog is the last place the user can check
        // that the menu belonged to the meeting they meant. It names the record, the way the
        // dictation and meeting list confirmations do.
        var name = string.IsNullOrWhiteSpace(_meeting.Title) ? "Untitled meeting" : _meeting.Title.Trim();
        var choice = await _dialogs.ConfirmDestructiveAsync(
            $"Delete this meeting, its transcript, and its saved recording?\n\n“{name}”\n{MetadataDate}\n\n" +
            "Imported original files are not deleted.",
            "Delete Meeting", "Delete", "Cancel", cancellationToken);
        if (choice != AppDialogChoice.Primary) return;
        _runtime.Stop();
        await _meetings.DocumentWork.EndAsync(meetingId);
        if (_library.DeleteMeeting(meetingId))
        {
            _pending = PendingEdits.None;
            _autosave?.Cancel();
            _meeting = null;
            IsEditing = false;
            ShowMissing();
            ShowStatus("Meeting deleted.");
            LibraryChanged?.Invoke(this, EventArgs.Empty);
            MeetingRemoved?.Invoke(this, EventArgs.Empty);
        }
        else ShowStatus("The meeting was already removed.", true);
    }

    [RelayCommand]
    private async Task LoadPlaybackTrackAsync(CancellationToken cancellationToken)
    {
        if (SelectedPlaybackTrack is null) return;
        try
        {
            await _runtime.LoadTrackAsync(SelectedPlaybackTrack, cancellationToken);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { ShowStatus($"Could not load recording: {exception.Message}", true); }
    }

    [RelayCommand] private void Play() { try { _runtime.Play(); } catch (Exception exception) { ShowStatus(exception.Message, true); } }
    [RelayCommand] private void Pause() => _runtime.Pause();
    [RelayCommand] private void StopPlayback() => _runtime.Stop();

    /// <summary>macOS player: one play/pause toggle.</summary>
    [RelayCommand] private void TogglePlayback() { if (IsPlaying) Pause(); else Play(); }

    public void SeekTo(double seconds)
    {
        if (PlaybackDurationSeconds <= 0) return;
        _runtime.Seek(TimeSpan.FromSeconds(Math.Clamp(seconds, 0, PlaybackDurationSeconds)));
    }

    public IReadOnlyList<MeetingParticipant> Participants => _meeting is null ? []
        : MeetingParticipants.Load(_library.Profile.RootDirectory, _meeting.Id);

    public async Task<SpeakerRename?> DescribeSpeakerAsync(string source)
    {
        if (_meeting is not { } meeting) return null;
        var known = await Task.Run(() => _runtime.LoadPeople().People);
        return SpeakerRename.For(meeting.Transcript, meeting.SpeakerAliases, source, Participants, known);
    }

    public bool RenameSpeaker(string source, string name) => ChangeSpeaker(
        meeting => name == source
            ? _runtime.DeleteSpeakerAlias(meeting, source)
            : _runtime.SaveSpeakerAlias(meeting, source, name));

    public bool RevertSpeaker(string source) => ChangeSpeaker(meeting => _runtime.DeleteSpeakerAlias(meeting, source));

    private bool ChangeSpeaker(Func<PersistedMeeting, PersistedMeeting> change)
    {
        if (_meeting is null || IsEditing || !SavePendingEdits()) return false;
        try
        {
            _meeting = change(_library.FindMeeting(_meeting.Id) ?? _meeting);
            ApplyTranscript(_meeting);
            return true;
        }
        catch (Exception exception)
        {
            ShowStatus($"Could not save the speaker name: {exception.Message}", true);
            return false;
        }
    }

    private void ApplyTranscript(PersistedMeeting meeting)
    {
        SpeakerAliases = new Dictionary<string, string>(meeting.SpeakerAliases, StringComparer.Ordinal);
        TranscriptTurns = TranscriptChatMessage.Parse(meeting.Transcript ?? "", SpeakerAliases);
        _applying = true;
        try { Transcript = SpeakerAliasService.Apply(meeting.Transcript ?? "", SpeakerAliases); }
        finally { _applying = false; }
        HasSavedTranscript = !string.IsNullOrWhiteSpace(meeting.Transcript);
        if (_candidate is not null) CandidateTurns = TranscriptChatMessage.Parse(_candidate.Transcript, SpeakerAliases);
    }

    public async Task LoadSharedMeetingsAsync()
    {
        if (_meeting is not { } meeting) { SharedMeetings = []; return; }
        var shared = await Task.Run(() => _runtime.MeetingsWithSharedPeople(meeting.Id));
        if (_meeting?.Id == meeting.Id) SharedMeetings = shared;
    }

    private const int SharedMeetingsShown = 5;
    private const int SharedMeetingsStep = 10;
    private int _sharedMeetingsLimit = SharedMeetingsShown;
    [ObservableProperty] public partial IReadOnlyList<SharedPeopleMeeting> SharedMeetings { get; private set; } = [];
    public IReadOnlyList<SharedPeopleMeeting> VisibleSharedMeetings => SharedMeetings.Take(_sharedMeetingsLimit).ToList();
    public bool HasSharedMeetings => SharedMeetings.Count > 0;
    public bool HasMoreSharedMeetings => SharedMeetings.Count > _sharedMeetingsLimit;

    partial void OnSharedMeetingsChanged(IReadOnlyList<SharedPeopleMeeting> value) => ShowSharedMeetings(SharedMeetingsShown);

    [RelayCommand]
    private void ShowMoreSharedMeetings() => ShowSharedMeetings(_sharedMeetingsLimit + SharedMeetingsStep);

    private void ShowSharedMeetings(int limit)
    {
        _sharedMeetingsLimit = limit;
        OnPropertyChanged(nameof(VisibleSharedMeetings));
        OnPropertyChanged(nameof(HasSharedMeetings));
        OnPropertyChanged(nameof(HasMoreSharedMeetings));
    }

    partial void OnSelectedPlaybackTrackChanged(MeetingPlaybackTrack? value)
    {
        if (value is not null) LoadPlaybackTrackCommand.Execute(null);
    }

    private void ApplyAutomationDiagnostics(PersistedMeeting? meeting)
    {
        var result = meeting?.AutomationResult;
        HasAutomationResult = PostMeetingAutomationDiagnostics.HasResult(result);
        AutomationStatusLabel = PostMeetingAutomationDiagnostics.StatusLabel(result);
        AutomationDiagnostics = PostMeetingAutomationDiagnostics.Format(result);
        AutomationRawOutput = PostMeetingAutomationDiagnostics.RawOutput(result);
        HasAutomationRawOutput = !string.IsNullOrWhiteSpace(AutomationRawOutput);
    }

    private void ApplyMeeting(PersistedMeeting meeting)
    {
        // A reload must not overwrite notes typed during the debounce window.
        if (_pending != PendingEdits.None && meeting.Id == _meeting?.Id && SavePendingEdits()) meeting = _meeting ?? meeting;
        ApplyThread(meeting);
        _applying = true;
        try
        {
            if (!_pending.HasFlag(PendingEdits.Title)) Title = meeting.Title;
            if (!_pending.HasFlag(PendingEdits.UserNotes)) ManualNotes = meeting.ManualNotes ?? "";
            if (!_pending.HasFlag(PendingEdits.Summary)) Summary = meeting.Summary ?? "";
        }
        finally { _applying = false; }
        var created = meeting.CreatedAt.ToLocalTime();
        MetadataDate = MeetingBrowser.Timestamp(created, System.Globalization.CultureInfo.CurrentCulture);
        MetadataDuration = meeting.DurationMs > 0 ? FormatHeaderDuration(meeting.DurationMs) : "";
        if (GranolaImport.IsImported(meeting.Id))
        {
            // macOS: the export has no duration, so the slot carries the origin; the date is document creation.
            MetadataDate = "Created " + MetadataDate;
            var workspace = Services.MeetingImports.Find(_library.Profile.RootDirectory, meeting.Id)?.WorkspaceName;
            MetadataDuration = string.IsNullOrWhiteSpace(workspace) ? GranolaImport.OriginLabel : $"{GranolaImport.OriginLabel} · {workspace}";
        }
        MetadataWords = FormatWords(meeting.WordCount);
        HasGeneratedSummary = !string.IsNullOrWhiteSpace(meeting.Summary);
        ApplyTranscript(meeting);
        HealthWarnings = meeting.HealthWarnings is { Count: > 0 }
            ? meeting.HealthWarnings.Where(warning => !string.IsNullOrWhiteSpace(warning)).ToList()
            : [];
        HasHealthWarnings = HealthWarnings.Count > 0;
        ApplyAutomationDiagnostics(meeting);
        AppliedTemplate = KnownTemplate(meeting.TemplateName);
        SelectedTemplate = AppliedTemplate;
        ApplyFolder(meeting);
        ApplyRecording(meeting);
        NotifyCommands();
        NotifyPresentation();
    }

    private bool _hasWholeRecording;

    private void ApplyRecording(PersistedMeeting meeting)
    {
        _hasWholeRecording = _runtime.CanRetranscribe(meeting);
        PlaybackTracks = _runtime.GetTracks(meeting);
        HasRecording = PlaybackTracks.Count > 0;
        if (SelectedPlaybackTrack is null || !PlaybackTracks.Any(track => track.Path == SelectedPlaybackTrack.Path))
            SelectedPlaybackTrack = PlaybackTracks.FirstOrDefault();
        RefreshWaveform();
    }

    // The saved value can be a settings id ("standard") or a template that no longer exists; the
    // picker only shows an item that is in its list, so resolve it or it renders blank.
    private string KnownTemplate(string? saved)
    {
        var templates = BuiltInTemplates.Concat(CustomTemplates).ToList();
        var name = MeetingSummaryService.NormalizeTemplateName(saved);
        return templates.FirstOrDefault(template => string.Equals(template, name, StringComparison.OrdinalIgnoreCase)) ?? DefaultTemplate;
    }

    private void ApplyThread(PersistedMeeting meeting)
    {
        if (!_library.SupportsMeetingThreads) return;
        var predecessor = _library.Predecessor(meeting.Id);
        var successors = _library.FollowUps(meeting.Id);
        ThreadPredecessor = predecessor is null ? null : MeetingThreadLink.From(predecessor, "Follow-up to: ");
        ThreadSuccessors = successors.Select(item => MeetingThreadLink.From(item, successors.Count == 1 ? "Followed by: " : "")).ToList();
        ThreadCountLabel = predecessor is null && successors.Count == 0 ? "" : $"Thread · {_library.ThreadSize(meeting.Id)} meetings";
        OnPropertyChanged(nameof(HasThread));
        OnPropertyChanged(nameof(HasThreadPredecessor));
        OnPropertyChanged(nameof(HasManySuccessors));
        OnPropertyChanged(nameof(FollowUpsHeading));
    }

    private double _playbackAnchorSeconds;
    private long _playbackAnchorTimestamp;

    /// <summary>
    /// Called every rendered frame while playing. The reader's position advances in read-ahead chunks, so
    /// the playhead is extrapolated from the exact position of the last play/pause/seek on a high-resolution
    /// clock, the way video editors drive a playhead.
    /// </summary>
    // ponytail: wall clock vs. audio clock drift is ~0.01%; re-anchoring on every seek/pause keeps it invisible.
    public void RefreshPlaybackPosition()
    {
        if (!IsPlaying) return;
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_playbackAnchorTimestamp).TotalSeconds;
        PlaybackSeconds = Math.Min(_playbackAnchorSeconds + elapsed, PlaybackDurationSeconds);
    }

    private void UpdatePlayback(MeetingPlaybackStateChangedEventArgs args)
    {
        PlaybackSeconds = args.Position.TotalSeconds;
        PlaybackDurationSeconds = Math.Max(args.Duration.TotalSeconds, 0);
        _playbackAnchorSeconds = PlaybackSeconds;
        _playbackAnchorTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        IsPlaying = args.State == MeetingPlaybackState.Playing;
        if (args.State == MeetingPlaybackState.Failed) ShowStatus($"The recording could not be played: {args.Failure}", true);
        RefreshWaveform();
    }

    private void RefreshWaveform()
    {
        // The peak cache stores bar heights (4 + 20 x amplitude, amplitude floored at 0.04); recover amplitudes
        // with that floor as silence, then normalise to the loudest bucket with a 10/255 floor, as macOS
        // RecordingWaveformData does. Without removing the floor a silent recording drew full-height bars.
        var amplitudes = _runtime.WaveformPeaks.Select(height => Math.Clamp(((height - 4) / 20 - 0.04) / 0.96, 0, 1)).ToList();
        var loudest = Math.Max(amplitudes.DefaultIfEmpty(0).Max(), 0.01);
        WaveformPeaks = amplitudes.Select(amplitude => Math.Max(10 / 255d, amplitude / loudest)).ToList();
        OnPropertyChanged(nameof(HasWaveform));
    }

    private void SetCandidate(RetranscriptionCandidate candidate)
    {
        _candidate = candidate;
        CandidateTurns = TranscriptChatMessage.Parse(candidate.Transcript, SpeakerAliases);
        HasCandidate = true;
        ShowsCandidate = true;
        if (SelectedTab != MeetingDetailTab.UserNotes) SelectedTab = MeetingDetailTab.Transcript;
        NotifyCommands();
        NotifyPresentation();
    }

    private void ClearCandidate()
    {
        _candidate = null;
        CandidateTurns = [];
        HasCandidate = false;
        ShowsCandidate = false;
        NotifyCommands();
        NotifyPresentation();
    }

    /// <summary>
    /// While an operation runs, its message belongs to the progress banner only. Opening the
    /// status InfoBar as well printed the same sentence twice, one above the other, and the
    /// duplicate outlived the operation because nothing closed it.
    /// </summary>
    private void SetWorking(bool value, string? status = null)
    {
        IsWorking = value;
        if (value)
        {
            WorkProgress = 0;
            IsStatusOpen = false;
        }

        if (status is not null)
        {
            StatusMessage = status;
            IsStatusError = false;
            IsStatusWarning = false;
        }

        NotifyCommands();
        NotifyPresentation();
    }

    private void NotifyCommands()
    {
        GenerateSummaryCommand.NotifyCanExecuteChanged();
        RetranscribeCommand.NotifyCanExecuteChanged();
        ResumeFinishedCommand.NotifyCanExecuteChanged();
        StartFollowUpCommand.NotifyCanExecuteChanged();
    }

    private static readonly string[] PresentationProperties =
    [
        nameof(IsMissing), nameof(ShowSummaryTab), nameof(ShowUserNotesTab), nameof(ShowTranscriptTab),
        nameof(IsEditingSummary), nameof(IsEditingTranscript), nameof(ShowsEditor), nameof(ShowsReader), nameof(ShowsActions),
        nameof(EditLabel), nameof(CanEditCurrent), nameof(OffersEditing),
        nameof(ShowSummaryDocument), nameof(ShowSummaryInvitation), nameof(ShowNothingToSummarize),
        nameof(ShowSavedTranscript), nameof(ShowCandidateTranscript), nameof(ShowNoTranscript), nameof(ShowCandidateBanner),
        nameof(ShowCopy), nameof(CopyHint), nameof(IsProgressUnknown), nameof(CanCancelWork), nameof(NoTranscriptHint), nameof(HasTrackChoice),
        nameof(HasPendingTemplate), nameof(PendingTemplateLabel), nameof(TemplateMenuLabel), nameof(SummaryActionLabel),
        nameof(ExportCurrentLabel), nameof(HasRecordingFile), nameof(CanWork), nameof(CanRetranscribe), nameof(CanGenerateSummary),
        nameof(CanContinueMeeting), nameof(CanFollowUp)
    ];

    private void NotifyPresentation()
    {
        foreach (var property in PresentationProperties) OnPropertyChanged(property);
    }

    /// <summary>macOS says nothing when an action works; only a failure opens the status bar.</summary>
    private void ShowStatus(string message, bool isError = false, string actionLabel = "", Func<Task>? action = null)
    {
        StatusMessage = message;
        IsStatusError = isError;
        IsStatusWarning = false;
        StatusActionLabel = actionLabel;
        _statusAction = action;
        IsStatusOpen = isError;
    }

    private void ShowNotice(string message, string actionLabel = "", Func<Task>? action = null, bool isWarning = false)
    {
        ShowStatus(message, false, actionLabel, action);
        IsStatusWarning = isWarning;
        IsStatusOpen = true;
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _disposed) == 0) SavePendingEdits();
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _autosave?.Cancel();
        _meetings.Changed -= OnMeetingRuntimeChanged;
        _meetings.DocumentWork.Changed -= OnDocumentWorkChanged;
        _runtime.Dispose();
    }

    private static Muesli.Windows.MeetingItem ToMeetingItem(PersistedMeeting item) => new(
        item.Id, item.Title, item.CreatedAt, item.Transcript, item.Summary, item.SourcePath,
        item.ModelProfile, item.DurationMs, item.FolderId, item.WordCount, item.TemplateName,
        item.SpeakerAliases, item.HealthWarnings, item.SessionState, item.MicrophoneAudioPath,
        item.SystemAudioPath, item.SystemCaptureMode, item.RecoveredFromInterruption,
        item.LivePreviewModelId, item.LiveTranscriptOwnership, item.FinalTranscriptOwnerModelId,
        item.GapRecoveryModelId, item.ManualNotes, item.TitleIsManual, item.AutomationResult);

    private static string FormatWords(int count) => count == 1 ? "1 word" : $"{count:N0} words";

    /// <summary>macOS MeetingDetailView.formatDuration: "1h 5m", "1m 2s", "45s".</summary>
    private static string FormatHeaderDuration(int durationMs)
    {
        var seconds = (int)Math.Round(Math.Max(durationMs, 0) / 1000d);
        if (seconds >= 3600) return $"{seconds / 3600}h {seconds % 3600 / 60}m";
        if (seconds >= 60) return seconds % 60 == 0 ? $"{seconds / 60}m" : $"{seconds / 60}m {seconds % 60}s";
        return $"{seconds}s";
    }

    private static string FormatTime(TimeSpan value) => value.TotalHours >= 1
        ? value.ToString(@"h\:mm\:ss")
        : value.ToString(@"m\:ss");
}

/// <summary>One link in the macOS thread breadcrumb: "title · start time", with an optional lead-in.</summary>
public sealed record MeetingThreadLink(string Id, string Text)
{
    public static MeetingThreadLink From(PersistedMeeting meeting, string prefix) =>
        new(meeting.Id, $"{prefix}{meeting.Title} · {HistoryFormat.DateAndTime(meeting.CreatedAt)}");
}
