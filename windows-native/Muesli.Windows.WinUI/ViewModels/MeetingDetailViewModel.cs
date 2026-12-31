using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.ViewModels;

public partial class MeetingDetailViewModel : ObservableObject, IDisposable
{
    private readonly WinUiLibraryContext _library;
    private readonly IClipboardService _clipboard;
    private readonly IFilePickerService _filePickers;
    private readonly IAppDialogService _dialogs;
    private readonly IUiDispatcher _dispatcher;
    private readonly WinUiMeetingDetailContext _runtime;
    private readonly WinUiMeetingContext _meetings;
    private PersistedMeeting? _meeting;
    private RetranscriptionCandidate? _candidate;
    private int _disposed;
    private CancellationTokenSource? _notesDebounce;
    private bool _notesPending;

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
        _meetings = meetings;
        _clipboard = clipboard;
        _filePickers = filePickers;
        _dialogs = dialogs;
        _dispatcher = dispatcher;
        _runtime = new WinUiMeetingDetailContext(library, settings);
        _runtime.PlaybackChanged += (_, args) => _dispatcher.TryEnqueue(() => UpdatePlayback(args));
        _meetings.Changed += OnMeetingRuntimeChanged;
        TemplateNames = MeetingSummaryService.BuiltInTemplateNames
            .Concat(library.LoadMeetingTemplates().Select(template => template.Name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    [ObservableProperty] public partial string Title { get; set; } = "Meeting";
    [ObservableProperty] public partial string Metadata { get; private set; } = "";
    // macOS meetingIdentity: calendar date · clock duration · word count, each with its icon.
    [ObservableProperty] public partial string MetadataDate { get; private set; } = "";
    [ObservableProperty] public partial string MetadataDuration { get; private set; } = "";
    [ObservableProperty] public partial string MetadataWords { get; private set; } = "";
    [ObservableProperty] public partial string TitleOwnershipLabel { get; private set; } = "";
    /// <summary>The generated notes. Editable, as on macOS; edits autosave with My notes.</summary>
    [ObservableProperty] public partial string Summary { get; set; } = "";
    [ObservableProperty] public partial string Transcript { get; set; } = "";
    [ObservableProperty] public partial string ManualNotes { get; set; } = "";
    [ObservableProperty] public partial string StatusMessage { get; private set; } = "";
    [ObservableProperty] public partial bool IsStatusOpen { get; set; }
    [ObservableProperty] public partial bool IsStatusError { get; private set; }
    [ObservableProperty] public partial bool IsStatusWarning { get; private set; }
    [ObservableProperty] public partial bool HasMeeting { get; private set; }
    [ObservableProperty] public partial bool HasRecording { get; private set; }
    [ObservableProperty] public partial bool HasGeneratedSummary { get; private set; }
    [ObservableProperty] public partial bool HasTranscriptText { get; private set; }
    [ObservableProperty] public partial bool HasSavedTranscript { get; private set; }
    [ObservableProperty] public partial bool HasManualTitle { get; private set; }
    [ObservableProperty] public partial bool HasHealthWarnings { get; private set; }
    [ObservableProperty] public partial bool ShowNotesTab { get; set; } = true;
    /// <summary>
    /// The meeting has a summary and the user's own notes, so each has a tab and a long summary does
    /// not push the writing out of reach. Otherwise both share the Notes tab.
    /// </summary>
    [ObservableProperty] public partial bool HasYourNotesTab { get; private set; }
    /// <summary>Which notes are showing when they have separate tabs.</summary>
    [ObservableProperty] public partial bool ShowYourNotes { get; set; }
    /// <summary>The transcript changed after the notes were generated, and they have not been refreshed.</summary>
    [ObservableProperty] public partial bool HasStaleNotes { get; private set; }
    /// <summary>What Re-summarize does with the transcript, or what has to be set up first.</summary>
    [ObservableProperty] public partial string StaleNotesDetail { get; private set; } = "";
    [ObservableProperty] public partial bool NeedsNotesProvider { get; private set; }
    /// <summary>Why the audio cannot be transcribed again; empty when it can.</summary>
    [ObservableProperty] public partial string RetranscribeUnavailableReason { get; private set; } = "";
    [ObservableProperty] public partial bool IsWorking { get; private set; }
    [ObservableProperty] public partial double WorkProgress { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<string> HealthWarnings { get; private set; } = [];
    [ObservableProperty] public partial bool HasAutomationResult { get; private set; }
    [ObservableProperty] public partial string AutomationStatusLabel { get; private set; } = PostMeetingAutomationDiagnostics.StatusLabel(null);
    [ObservableProperty] public partial string AutomationDiagnostics { get; private set; } = PostMeetingAutomationDiagnostics.NoResultMessage;
    [ObservableProperty] public partial string AutomationRawOutput { get; private set; } = "";
    [ObservableProperty] public partial bool HasAutomationRawOutput { get; private set; }
    [ObservableProperty] public partial string SelectedTemplate { get; set; } = "Standard Meeting Notes";
    [ObservableProperty] public partial IReadOnlyList<MeetingPlaybackTrack> PlaybackTracks { get; private set; } = [];
    [ObservableProperty] public partial MeetingPlaybackTrack? SelectedPlaybackTrack { get; set; }
    [ObservableProperty] public partial string PlaybackStatus { get; private set; } = "No recording";
    [ObservableProperty] public partial IReadOnlyList<SpeakerAliasItem> SpeakerAliases { get; private set; } = [];
    [ObservableProperty] public partial string AliasSource { get; set; } = "";
    [ObservableProperty] public partial string AliasReplacement { get; set; } = "";
    [ObservableProperty] public partial string CandidateTranscript { get; private set; } = "";
    [ObservableProperty] public partial bool HasCandidate { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<MeetingFolderOption> FolderOptions { get; private set; } = [];
    [ObservableProperty] public partial MeetingFolderOption? SelectedFolder { get; set; }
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
    [ObservableProperty] public partial IReadOnlyList<PersistedMeeting> RelatedMeetings { get; private set; } = [];
    public bool HasRelatedMeetings => RelatedMeetings.Count > 0;
    public bool CanContinueMeeting => CanWork && _meeting is not null && MeetingContinuation.CanContinue(_meeting)
        && !_meetings.IsRecording && !_meetings.IsPaused && !_meetings.IsBusy;
    public bool CanFollowUp => CanContinueMeeting && _library.SupportsMeetingThreads;

    [RelayCommand(CanExecute = nameof(CanContinueMeeting))]
    private async Task ResumeFinishedAsync() => await ContinueMeetingAsync(false);

    [RelayCommand(CanExecute = nameof(CanFollowUp))]
    private async Task StartFollowUpAsync() => await ContinueMeetingAsync(true);

    private async Task ContinueMeetingAsync(bool followUp)
    {
        if (_meeting is null) return;
        Save();
        _runtime.Stop();
        SetWorking(true, followUp ? "Starting follow-up…" : "Resuming meeting…");
        try
        {
            if (followUp) await _meetings.StartFollowUpAsync(_meeting.Id);
            else await _meetings.ResumeFinishedAsync(_meeting.Id);
            RecordingStarted?.Invoke(this, EventArgs.Empty);
        }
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

    private bool _notesInBackground;
    private bool _generatingNotes;

    /// <summary>The transcript editor holds changes that are not saved yet.</summary>
    private bool HasTranscriptDraft => _meeting is not null && !TranscriptEditService.SameTranscript(
        Transcript, SpeakerAliasService.Apply(_meeting.Transcript, _meeting.SpeakerAliases));

    /// <summary>Set by the page: whether the user is typing in My notes, which then stay on screen.</summary>
    public Func<bool>? IsEditingYourNotes { get; set; }

    // The generated notes as last loaded into, or saved from, the editor. An edit is a difference
    // from this, never from the stored meeting, which notes written in the background may update.
    private string _shownSummary = "";

    /// <summary>
    /// Stop frees the app as soon as the transcript is saved and writes the notes afterwards. While
    /// they are written this page is busy ("Writing notes…": the notes are read-only and Generate,
    /// Save and Resume wait), and when they land the page shows them. A transcript edited here
    /// meanwhile is kept as a draft rather than replaced by the cleaned one.
    /// </summary>
    private void SyncBackgroundNotes()
    {
        // Notes this page asked for are shown by the command that waits for them.
        if (_meeting is null || _generatingNotes) return;
        var writing = _meetings.IsWritingNotes(_meeting.Id);
        if (writing == _notesInBackground) return;
        _notesInBackground = writing;
        if (writing)
        {
            SetWorking(true, "Writing notes…");
            return;
        }

        SetWorking(false);
        if (_library.FindMeeting(_meeting.Id) is not { } stored) return;
        var transcriptEdited = HasTranscriptDraft;
        FlushNotes(stored);
        _meeting = _library.FindMeeting(stored.Id) ?? stored;
        ApplyMeeting(_meeting, keepTranscriptDraft: transcriptEdited);
        UpdateNotesTabs();
    }

    /// <summary>
    /// Auto-export, the post-meeting program and a "Don't Keep Audio" answer update a meeting after
    /// its page may already be open. Only those fields are refreshed; the editors are left alone.
    /// </summary>
    private void RefreshBackgroundFields()
    {
        if (_meeting is null || _library.FindMeeting(_meeting.Id) is not { } stored) return;
        var refreshed = WithStoredBackgroundFields(_meeting, stored);
        if (refreshed == _meeting) return;
        _meeting = refreshed;
        ApplyAutomationDiagnostics(_meeting);
        PlaybackTracks = _runtime.GetTracks(_meeting);
        HasRecording = PlaybackTracks.Count > 0;
        RetranscribeUnavailableReason = _runtime.WhyCannotRetranscribe(_meeting) ?? "";
        if (SelectedPlaybackTrack is null || !PlaybackTracks.Any(track => track.Path == SelectedPlaybackTrack.Path))
            SelectedPlaybackTrack = PlaybackTracks.FirstOrDefault();
        RefreshWaveform();
    }

    /// <summary>
    /// The fields only background work writes, taken from the stored meeting. Every save from this
    /// page goes through here so a stale copy never restores deleted audio or an older result.
    /// </summary>
    private static PersistedMeeting WithStoredBackgroundFields(PersistedMeeting shown, PersistedMeeting stored) => shown with
    {
        AutomationResult = stored.AutomationResult,
        SourcePath = stored.SourcePath,
        MicrophoneAudioPath = stored.MicrophoneAudioPath,
        SystemAudioPath = stored.SystemAudioPath
    };

    private PersistedMeeting WithStoredBackgroundFields(PersistedMeeting shown) =>
        _library.FindMeeting(shown.Id) is { } stored ? WithStoredBackgroundFields(shown, stored) : shown;

    public IReadOnlyList<string> TemplateNames { get; }
    public bool CanWork => HasMeeting && !IsWorking;

    /// <summary>
    /// Generating notes needs a *saved* transcript, not a draft in the editor: the generator reads
    /// the stored meeting. Without this gate the button stayed enabled on a transcript-less meeting
    /// and pressing it did nothing at all — no progress, no message, no error.
    /// </summary>
    public bool CanGenerateSummary => CanWork && HasSavedTranscript;

    public string GenerateSummaryHint => HasSavedTranscript
        ? "Write meeting notes from this transcript"
        : "Add and save a transcript first — notes are written from the transcript, never invented.";
    public bool IsMissing => !HasMeeting;
    public bool ShowTranscriptTab => HasMeeting && !ShowNotesTab;
    public bool ShowNotesContent => HasMeeting && ShowNotesTab;
    public bool ShowGeneratedNotes => HasMeeting && _meeting?.SessionState == MeetingSessionState.Completed;
    public bool ShowSummarySection => ShowGeneratedNotes && !(HasYourNotesTab && ShowYourNotes);
    public bool ShowYourNotesSection => !HasYourNotesTab || ShowYourNotes;
    public bool ShowStaleNotes => ShowSummarySection && HasStaleNotes;
    public bool CanResummarizeStaleNotes => !NeedsNotesProvider;
    public bool CanRetranscribe => CanWork && !IsRetranscribeUnavailable;
    public bool IsRetranscribeUnavailable => RetranscribeUnavailableReason.Length > 0;
    public bool HasWaveform => WaveformPeaks.Count > 0;
    public double PlaybackProgress => PlaybackDurationSeconds > 0 ? PlaybackSeconds / PlaybackDurationSeconds : 0;
    public string PlayPauseGlyph => IsPlaying ? "\uE769" : "\uE768";
    public string PlayPauseLabel => IsPlaying ? "Pause recording" : "Play recording";
    public string PlaybackTimeLabel =>
        $"{FormatTime(TimeSpan.FromSeconds(PlaybackSeconds))} / {FormatTime(TimeSpan.FromSeconds(PlaybackDurationSeconds))}";

    public void Load(string meetingId)
    {
        FlushNotes();
        _meeting = _library.FindMeeting(meetingId);
        HasMeeting = _meeting is not null;
        if (_meeting is null)
        {
            Title = "Meeting not found";
            Metadata = "This meeting may have been deleted.";
            TitleOwnershipLabel = "";
            HasManualTitle = false;
            HasGeneratedSummary = false;
            HasTranscriptText = false;
            HasSavedTranscript = false;
            HasHealthWarnings = false;
            HealthWarnings = [];
            ApplyAutomationDiagnostics(null);
            HasRecording = false;
            ClearCandidate();
            NotifyCommands();
            NotifyPresentation();
            return;
        }

        HasYourNotesTab = false;
        ShowYourNotes = false;
        ApplyMeeting(_meeting);
        UpdateNotesTabs();
        _notesInBackground = false;
        SyncBackgroundNotes();
        var recovery = _runtime.RecoverCandidate(_meeting.Id);
        if (recovery?.Candidate is { } recovered)
        {
            SetCandidate(recovered);
            ShowStatus(recovery.Status);
        }
        NotifyCommands();
    }

    partial void OnHasMeetingChanged(bool value) => NotifyPresentation();

    partial void OnHasYourNotesTabChanged(bool value) => NotifyPresentation();

    partial void OnShowYourNotesChanged(bool value) => NotifyPresentation();

    partial void OnHasStaleNotesChanged(bool value) => NotifyPresentation();

    partial void OnNeedsNotesProviderChanged(bool value) => OnPropertyChanged(nameof(CanResummarizeStaleNotes));

    partial void OnRetranscribeUnavailableReasonChanged(string value)
    {
        NotifyPresentation();
        RetranscribeCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Reads whether the notes are out of date and what refreshing them involves. Nothing is sent to
    /// the provider here; that takes the user's Re-summarize.
    /// </summary>
    private void RefreshStaleNotes(PersistedMeeting meeting, bool justChanged = false)
    {
        var stale = HasGeneratedSummary && meeting.SessionState == MeetingSessionState.Completed &&
            (justChanged || _runtime.AreNotesStale(meeting.Id));
        if (stale)
        {
            var (ready, disclosure) = _runtime.DescribeNotesProvider();
            NeedsNotesProvider = !ready;
            StaleNotesDetail = ready
                ? disclosure
                : "The notes provider chosen in Settings is not set up yet. Set it up, then re-summarize.";
        }
        HasStaleNotes = stale;
    }

    /// <summary>
    /// Gives the written notes their own tab once there is a summary beside them. Decided on opening
    /// the meeting and when generated notes arrive, never in response to typing, and an editor that is
    /// being typed in stays on screen.
    /// </summary>
    private void UpdateNotesTabs()
    {
        if (HasYourNotesTab || !HasGeneratedSummary || !ShowGeneratedNotes || string.IsNullOrWhiteSpace(ManualNotes)) return;
        // Chosen before the tab exists, so an editor being typed in is never hidden, even briefly.
        ShowYourNotes = IsEditingYourNotes?.Invoke() == true;
        HasYourNotesTab = true;
    }

    partial void OnShowNotesTabChanged(bool value) => NotifyPresentation();

    /// <summary>
    /// Generated notes are read-only while notes are being generated, which replaces them: typing
    /// then would be autosaved and silently overwritten when generation finishes.
    /// </summary>
    public bool IsSummaryReadOnly => IsWorking;

    /// <summary>
    /// The title is read-only for the same reason: generation writes a title, and it is saved only
    /// through Save, which waits until the work is done.
    /// </summary>
    public bool IsTitleReadOnly => IsWorking;

    partial void OnIsWorkingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsSummaryReadOnly));
        OnPropertyChanged(nameof(IsTitleReadOnly));
    }

    private MeetingNotesSection CurrentNotesSection => !HasYourNotesTab ? MeetingNotesSection.Combined
        : ShowYourNotes ? MeetingNotesSection.Personal : MeetingNotesSection.Summary;

    private string CurrentDocumentName => !ShowNotesTab ? "Transcript" : CurrentNotesSection switch
    {
        MeetingNotesSection.Personal => "Your notes",
        MeetingNotesSection.Summary => "Summary",
        _ => "Notes"
    };

    public string CopyHint => $"Copy {CurrentDocumentName.ToLowerInvariant()}";
    public string ExportCurrentLabel => $"Export {CurrentDocumentName}";

    partial void OnManualNotesChanged(string value)
    {
        if (_meeting is null || value == _meeting.ManualNotes) return;
        ScheduleNotesSave();
    }

    partial void OnSummaryChanged(string value)
    {
        if (_meeting is null || value == _shownSummary) return;
        ScheduleNotesSave();
    }

    private void ScheduleNotesSave()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        // Persist after a typing pause, not per keystroke.
        _notesPending = true;
        _notesDebounce?.Cancel();
        var debounce = _notesDebounce = new CancellationTokenSource();
        _ = Task.Delay(700, debounce.Token).ContinueWith(
            _ => _dispatcher.TryEnqueue(() => { if (!debounce.IsCancellationRequested) FlushNotes(); }),
            TaskContinuationOptions.OnlyOnRanToCompletion);
    }

    // Writes pending notes now. Pass the freshest copy of the meeting when one was just reloaded.
    private void FlushNotes(PersistedMeeting? latest = null)
    {
        _notesDebounce?.Cancel();
        if (!_notesPending || (latest ?? _meeting) is not { } target) return;
        _notesPending = false;
        try
        {
            // Writing is saved onto the stored meeting, not this page's copy: notes written in the
            // background (a cleaned transcript, a title) may have landed since the page loaded.
            var baseline = _library.FindMeeting(target.Id) ?? target;
            var updated = MeetingNotesComposer.ApplyManualNotes(baseline, ManualNotes);
            // Edited generated notes are saved as they are; an untouched editor leaves the stored
            // notes alone so a regeneration that landed meanwhile is not overwritten.
            var summaryEdited = Summary != _shownSummary;
            if (summaryEdited) updated = updated with { Summary = Summary };
            if (_library.UpdateMeeting(updated))
            {
                _meeting = updated;
                if (summaryEdited) _shownSummary = Summary;
            }
            else ShowStatus("The meeting no longer exists. Your writing has not been saved.", true);
        }
        catch (Exception exception) { ShowStatus($"Could not save notes: {exception.Message}", true); }
    }

    partial void OnTranscriptChanged(string value) =>
        HasTranscriptText = !string.IsNullOrWhiteSpace(value);

    partial void OnHasSavedTranscriptChanged(bool value)
    {
        OnPropertyChanged(nameof(CanGenerateSummary));
        OnPropertyChanged(nameof(GenerateSummaryHint));
        GenerateSummaryCommand.NotifyCanExecuteChanged();
    }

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

    [RelayCommand(CanExecute = nameof(CanWork))]
    private void Save()
    {
        if (_meeting is null) return;
        var title = string.IsNullOrWhiteSpace(Title) ? "Untitled meeting" : Title.Trim();
        var shown = WithStoredBackgroundFields(_meeting);
        var updated = MeetingNotesComposer.ApplyManualNotes(
            title == shown.Title ? shown : MeetingNotesComposer.ApplyManualTitle(shown, title), ManualNotes) with
        {
            FolderId = string.IsNullOrWhiteSpace(SelectedFolder?.Id) ? null : SelectedFolder.Id
        };
        if (_library.UpdateMeeting(updated))
        {
            _meeting = updated;
            ApplyMeeting(updated, keepTranscriptDraft: true);
            ClearStatus();
            // A folder move changes what the rail's folder rows count.
            LibraryChanged?.Invoke(this, EventArgs.Empty);
        }
        else ShowStatus("The meeting no longer exists.", true);
    }

    [RelayCommand(CanExecute = nameof(CanWork))]
    private void SaveTranscript()
    {
        if (_meeting is null) return;
        var result = _runtime.SaveTranscript(WithStoredBackgroundFields(_meeting), Transcript);
        if (result.Meeting is not null)
        {
            _meeting = result.Meeting;
            // An edit that was not saved stays in the editor, so it can be tried again.
            ApplyMeeting(_meeting, keepTranscriptDraft: !result.Succeeded);
            if (result.GeneratedNotesStale) RefreshStaleNotes(_meeting, justChanged: true);
        }
        ShowStatus(result.Status, !result.Succeeded, isWarning: result.GeneratedNotesStale);
    }

    [RelayCommand(CanExecute = nameof(CanGenerateSummary))]
    private async Task GenerateSummaryAsync(CancellationToken cancellationToken)
    {
        if (_meeting is null || string.IsNullOrWhiteSpace(_meeting.Transcript)) return;
        // Generate from what is on screen: save notes typed in the last moment first.
        FlushNotes();
        if (_meeting is null) return;
        _generatingNotes = true;
        SetWorking(true, "Generating meeting notes…");
        using var run = _meetings.BeginRequestedNotes(_meeting.Id);
        try
        {
            var result = await _runtime.GenerateSummaryAsync(WithStoredBackgroundFields(_meeting), SelectedTemplate, cancellationToken);
            // The page was closed meanwhile. The notes are saved, and a page open now loads them itself.
            if (Volatile.Read(ref _disposed) != 0) return;
            var transcriptEdited = HasTranscriptDraft;
            _meeting = _library.FindMeeting(_meeting.Id);
            if (_meeting is not null)
            {
                ApplyMeeting(_meeting, keepTranscriptDraft: transcriptEdited);
                UpdateNotesTabs();
            }
            // The notes appearing is the confirmation. Only say something when the outcome is not
            // what the user asked for: the chosen provider failed and the local fallback wrote them.
            if (result.UsedLocalFallback && result.SafeFailureReason is not null)
                ShowStatus($"Notes generated locally because the selected provider was unavailable ({result.SafeFailureReason}).", isWarning: true);
            else
                ClearStatus();
        }
        catch (OperationCanceledException) { ShowStatus("Summary generation cancelled."); }
        catch (Exception exception) { ShowStatus($"Could not generate notes: {exception.Message}", true); }
        finally
        {
            _generatingNotes = false;
            SetWorking(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRetranscribe))]
    private async Task RetranscribeAsync(CancellationToken cancellationToken)
    {
        if (_meeting is null) return;
        SetWorking(true, "Re-transcribing retained audio…");
        try
        {
            var progress = new Progress<TranscriptionProgress>(value =>
                WorkProgress = Math.Clamp((value.Fraction ?? 0) * 100, 0, 100));
            var result = await _runtime.RetranscribeAsync(_meeting.Id, progress, cancellationToken);
            if (result.Candidate is { } candidate) SetCandidate(candidate);
            ShowStatus(result.Status, !result.Succeeded);
        }
        catch (OperationCanceledException) { ShowStatus("Re-transcription cancelled."); }
        catch (Exception exception) { ShowStatus($"Re-transcription failed: {exception.Message}", true); }
        finally { SetWorking(false); }
    }

    [RelayCommand]
    private void AcceptCandidate()
    {
        if (_meeting is null || _candidate is null) return;
        var result = _runtime.AcceptCandidate(_meeting.Id, _candidate.CandidateId);
        if (result.Meeting is not null)
        {
            _meeting = result.Meeting;
            ApplyMeeting(_meeting, keepTranscriptDraft: !result.Succeeded);
            if (result.GeneratedNotesStale) RefreshStaleNotes(_meeting, justChanged: true);
        }
        ClearCandidate();
        ShowStatus(result.Status, !result.Succeeded, isWarning: result.GeneratedNotesStale);
    }

    [RelayCommand]
    private void RejectCandidate()
    {
        if (_meeting is null || _candidate is null) return;
        var result = _runtime.RejectCandidate(_meeting.Id, _candidate.CandidateId);
        ClearCandidate();
        ShowStatus(result.Status, !result.Succeeded);
    }

    private MeetingExportMode CurrentDocument => ShowNotesTab ? MeetingExportMode.Notes : MeetingExportMode.Transcript;

    [RelayCommand]
    private async Task CopyAsync(CancellationToken cancellationToken)
    {
        if (_meeting is null) return;
        var mode = CurrentDocument;
        var what = CurrentDocumentName;
        try
        {
            // macOS copies the showing document, unsaved edits included, under the export metadata
            // header (title, date, duration, words).
            await _clipboard.SetTextAsync(MeetingExportFormatter.BuildVisibleDocument(
                CurrentExportItem(), mode, _meeting.SpeakerAliases, CurrentNotesSection), cancellationToken);
            ShowStatus($"{what} copied to the clipboard.");
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { ShowStatus($"Could not copy {what.ToLowerInvariant()}: {WinUiClipboardService.DescribeFailure(exception)}", true); }
    }

    [RelayCommand]
    private Task ExportCurrentAsync(CancellationToken cancellationToken) => ExportAsync(CurrentDocument, cancellationToken);

    [RelayCommand]
    private Task ExportFullMeetingAsync(CancellationToken cancellationToken) => ExportAsync(MeetingExportMode.FullMeeting, cancellationToken);

    private async Task ExportAsync(MeetingExportMode mode, CancellationToken cancellationToken)
    {
        if (_meeting is null) return;
        try
        {
            // Capture the active tab and its data together, before the asynchronous picker.
            var model = CurrentExportItem();
            var section = CurrentNotesSection;
            var aliases = _meeting.SpeakerAliases;
            var suggestedName = Path.ChangeExtension(MeetingExportFormatter.SuggestFilename(model, mode), ".md");
            var pickerTitle = mode switch
            {
                MeetingExportMode.Notes => ExportCurrentLabel,
                MeetingExportMode.Transcript => "Export transcript",
                _ => "Export meeting"
            };
            var picked = await _filePickers.PickSaveFileAsync(
                new FilePickerRequest(pickerTitle, MeetingDocumentWriter.ExportExtensions, suggestedName), cancellationToken);
            if (picked is null) return;
            var markdown = MeetingExportFormatter.BuildMarkdown(model, mode, aliases, section);
            await Task.Run(() => MeetingDocumentWriter.Write(markdown, picked.Path), cancellationToken);
            // Like macOS, the export opens in the user's default app; that is the confirmation. The
            // status line is only the fallback for when nothing on this PC can open the file.
            if (!TryOpenExportedFile(picked.Path))
                ShowStatus($"Exported to {picked.DisplayName}.");
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { ShowStatus($"Could not export: {exception.Message}", true); }
    }

    /// <summary>
    /// The saved meeting with the title, transcript and My notes as they are in the editors now,
    /// so Copy and Export match what is on screen even before Save (macOS does the same).
    /// </summary>
    private Muesli.Windows.MeetingItem CurrentExportItem()
    {
        var item = ToMeetingItem(_meeting!);
        // The editor shows the transcript with speaker names applied; keep the saved text when it
        // is unchanged so the exporter does not apply the names a second time.
        var unchanged = string.Equals(Transcript,
            SpeakerAliasService.Apply(_meeting!.Transcript, _meeting.SpeakerAliases), StringComparison.Ordinal);
        return item with
        {
            Title = string.IsNullOrWhiteSpace(Title) ? item.Title : Title.Trim(),
            Transcript = unchanged ? item.Transcript : Transcript ?? "",
            // The header's word count describes the transcript being written out.
            WordCount = unchanged ? item.WordCount : Muesli.Windows.Core.Insights.LibraryMetrics.CountWords(Transcript),
            Summary = HasGeneratedSummary ? Summary ?? "" : item.Summary,
            ManualNotes = ManualNotes ?? ""
        };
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
        // Delete now sits behind the "…" menu, so the dialog is the last place the user can check
        // that the menu belonged to the meeting they meant. It names the record, the way the
        // dictation and meeting list confirmations do.
        var name = string.IsNullOrWhiteSpace(_meeting.Title) ? "Untitled meeting" : _meeting.Title.Trim();
        var choice = await _dialogs.ConfirmAsync(
            $"Delete this meeting, its transcript, and its saved recording?\n\n“{name}”\n{Metadata}\n\n" +
            "Imported original files are not deleted.",
            "Delete meeting", cancellationToken);
        if (choice != AppDialogChoice.Primary) return;
        if (_library.DeleteMeeting(_meeting.Id))
        {
            _meeting = null;
            HasMeeting = false;
            Title = "Meeting not found";
            Metadata = "This meeting may have been deleted.";
            TitleOwnershipLabel = "";
            HasManualTitle = false;
            HasGeneratedSummary = false;
            HasTranscriptText = false;
            HasSavedTranscript = false;
            HasHealthWarnings = false;
            HealthWarnings = [];
            ApplyAutomationDiagnostics(null);
            HasRecording = false;
            ClearCandidate();
            NotifyCommands();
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
            PlaybackStatus = $"Ready · {SelectedPlaybackTrack.Label}";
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

    [RelayCommand]
    private void AddAlias()
    {
        if (_meeting is null || string.IsNullOrWhiteSpace(AliasSource) || string.IsNullOrWhiteSpace(AliasReplacement)) return;
        try
        {
            _meeting = _runtime.SaveSpeakerAlias(WithStoredBackgroundFields(_meeting), AliasSource, AliasReplacement);
            AliasSource = "";
            AliasReplacement = "";
            ApplyMeeting(_meeting);
            ClearStatus();
        }
        catch (Exception exception) { ShowStatus($"Could not save speaker name: {exception.Message}", true); }
    }

    [RelayCommand]
    private void DeleteAlias(SpeakerAliasItem? alias)
    {
        if (_meeting is null || alias is null) return;
        _meeting = _runtime.DeleteSpeakerAlias(WithStoredBackgroundFields(_meeting), alias.Source);
        ApplyMeeting(_meeting);
        ClearStatus();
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

    private void ApplyMeeting(PersistedMeeting meeting, bool keepTranscriptDraft = false)
    {
        // A reload must not overwrite notes typed during the debounce window.
        if (_notesPending && meeting.Id == _meeting?.Id)
        {
            FlushNotes(meeting);
            meeting = _meeting ?? meeting;
        }
        RelatedMeetings = _library.RelatedMeetings(meeting.Id);
        OnPropertyChanged(nameof(HasRelatedMeetings));
        Title = meeting.Title;
        Metadata = $"{meeting.CreatedAt.ToLocalTime():MMM d, yyyy · h:mm tt} · {FormatDuration(meeting.DurationMs)} · {meeting.ModelProfile}";
        MetadataDate = meeting.CreatedAt.ToLocalTime().ToString("d MMM yyyy 'at' h:mm:ss tt");
        MetadataDuration = FormatHeaderDuration(meeting.DurationMs);
        MetadataWords = $"{meeting.WordCount} words";
        HasManualTitle = meeting.TitleIsManual;
        TitleOwnershipLabel = meeting.TitleIsManual
            ? "Your title · kept when notes are regenerated"
            : "";
        HasGeneratedSummary = !string.IsNullOrWhiteSpace(meeting.Summary);
        _shownSummary = meeting.Summary ?? "";
        Summary = _shownSummary;
        if (!keepTranscriptDraft) Transcript = SpeakerAliasService.Apply(meeting.Transcript, meeting.SpeakerAliases);
        HasTranscriptText = !string.IsNullOrWhiteSpace(Transcript);
        HasSavedTranscript = !string.IsNullOrWhiteSpace(meeting.Transcript);
        ManualNotes = meeting.ManualNotes;
        RefreshStaleNotes(meeting);
        RetranscribeUnavailableReason = _runtime.WhyCannotRetranscribe(meeting) ?? "";
        HealthWarnings = meeting.HealthWarnings is { Count: > 0 }
            ? meeting.HealthWarnings.Where(warning => !string.IsNullOrWhiteSpace(warning)).ToList()
            : [];
        HasHealthWarnings = HealthWarnings.Count > 0;
        ApplyAutomationDiagnostics(meeting);
        // The saved value can be a settings id ("standard") or a template that no longer exists; the
        // picker only shows an item that is in its list, so resolve it or it renders blank.
        var savedTemplate = MeetingSummaryService.NormalizeTemplateName(meeting.TemplateName);
        SelectedTemplate = TemplateNames.FirstOrDefault(name => string.Equals(name, savedTemplate, StringComparison.OrdinalIgnoreCase))
            ?? TemplateNames.FirstOrDefault(name => string.Equals(name, "Standard Meeting Notes", StringComparison.OrdinalIgnoreCase))
            ?? TemplateNames.FirstOrDefault() ?? "Standard Meeting Notes";
        SpeakerAliases = meeting.SpeakerAliases
            .OrderBy(pair => pair.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(pair => new SpeakerAliasItem(pair.Key, pair.Value)).ToList();
        FolderOptions = BuildFolderOptions(_library.ReadSnapshot());
        SelectedFolder = FolderOptions.FirstOrDefault(folder => folder.Id == meeting.FolderId) ?? FolderOptions[0];
        PlaybackTracks = _runtime.GetTracks(meeting);
        HasRecording = PlaybackTracks.Count > 0;
        if (SelectedPlaybackTrack is null || !PlaybackTracks.Any(track => track.Path == SelectedPlaybackTrack.Path))
            SelectedPlaybackTrack = PlaybackTracks.FirstOrDefault();
        RefreshWaveform();
    }

    /// <summary>
    /// The folder picker is built from <see cref="MeetingFolderListItem.BuildTree"/>, the same
    /// builder the shell rail and the Meetings page use, so nesting and ordering here are the
    /// numbers and the order those surfaces already show rather than a third hand-rolled loop.
    /// Its leading "All Meetings" row is a *filter*, not a destination, so it is dropped and the
    /// picker opens with "No folder" instead — the only choice that clears a meeting's folder.
    /// No counts are shown: this picker chooses where a meeting goes, and a count next to a
    /// destination would invite the reader to interpret it under some rule of its own.
    /// </summary>
    private static IReadOnlyList<MeetingFolderOption> BuildFolderOptions(WinUiLibrarySnapshot snapshot)
    {
        var options = new List<MeetingFolderOption> { new("", "No folder", "", "No folder") };
        foreach (var folder in MeetingFolderListItem.BuildTree(snapshot))
        {
            if (folder.IsAllMeetings) continue;
            // DisplayName carries nesting as leading spaces, which the drop-down shows and UIA
            // trims away. Neither survives into the *closed* box, where only the leaf name is
            // drawn — so a nested folder also carries its parent as a dimmed suffix, and the
            // announced name spells the parent out. Two folders legitimately named "Notes" under
            // different parents are otherwise identical both on screen and to a screen reader.
            options.Add(new MeetingFolderOption(
                folder.Id,
                folder.DisplayName,
                folder.ParentName is null ? "" : $"in {folder.ParentName}",
                folder.ParentPickerAccessibleName));
        }

        return options;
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
        PlaybackStatus = $"Playing · {FormatTime(TimeSpan.FromSeconds(PlaybackSeconds))} / {FormatTime(TimeSpan.FromSeconds(PlaybackDurationSeconds))}";
    }

    private void UpdatePlayback(MeetingPlaybackStateChangedEventArgs args)
    {
        PlaybackStatus = args.State == MeetingPlaybackState.Failed
            ? $"Playback failed · {args.Failure}"
            : $"{args.State} · {FormatTime(args.Position)} / {FormatTime(args.Duration)}";
        PlaybackSeconds = args.Position.TotalSeconds;
        PlaybackDurationSeconds = Math.Max(args.Duration.TotalSeconds, 0);
        _playbackAnchorSeconds = PlaybackSeconds;
        _playbackAnchorTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        IsPlaying = args.State == MeetingPlaybackState.Playing;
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
        CandidateTranscript = candidate.Transcript;
        HasCandidate = true;
    }

    private void ClearCandidate()
    {
        _candidate = null;
        CandidateTranscript = "";
        HasCandidate = false;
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
        SaveCommand.NotifyCanExecuteChanged();
        SaveTranscriptCommand.NotifyCanExecuteChanged();
        GenerateSummaryCommand.NotifyCanExecuteChanged();
        RetranscribeCommand.NotifyCanExecuteChanged();
        ResumeFinishedCommand.NotifyCanExecuteChanged();
        StartFollowUpCommand.NotifyCanExecuteChanged();
    }

    private void NotifyPresentation()
    {
        OnPropertyChanged(nameof(CopyHint));
        OnPropertyChanged(nameof(ExportCurrentLabel));
        OnPropertyChanged(nameof(ShowGeneratedNotes));
        OnPropertyChanged(nameof(ShowSummarySection));
        OnPropertyChanged(nameof(ShowYourNotesSection));
        OnPropertyChanged(nameof(ShowStaleNotes));
        OnPropertyChanged(nameof(CanRetranscribe));
        OnPropertyChanged(nameof(IsRetranscribeUnavailable));
        OnPropertyChanged(nameof(IsMissing));
        OnPropertyChanged(nameof(ShowTranscriptTab));
        OnPropertyChanged(nameof(ShowNotesContent));
        OnPropertyChanged(nameof(CanWork));
        OnPropertyChanged(nameof(CanGenerateSummary));
        OnPropertyChanged(nameof(CanContinueMeeting));
        OnPropertyChanged(nameof(CanFollowUp));
    }

    private void ShowStatus(string message, bool isError = false, bool isWarning = false)
    {
        StatusMessage = message;
        IsStatusError = isError;
        IsStatusWarning = isWarning;
        IsStatusOpen = true;
    }

    /// <summary>
    /// Folders changed outside this page (created, renamed, moved or deleted in the sidebar).
    /// Rebuilds the folder picker and drops a folder that no longer exists, without touching the
    /// title, notes or transcript the user may be editing.
    /// </summary>
    public void RefreshFolders()
    {
        if (_meeting is null) return;
        var stored = _library.FindMeeting(_meeting.Id);
        if (stored is null) return;
        // The picker is only written when the meeting is saved, so it may hold a choice the user
        // has made but not saved. Capture it before the options are replaced.
        var pending = SelectedFolder?.Id;
        var storedBefore = _meeting.FolderId;
        _meeting = _meeting with { FolderId = stored.FolderId };
        var options = BuildFolderOptions(_library.ReadSnapshot());
        var wanted = Services.MeetingFolderActions.ResolvePickerSelection(
            pending, storedBefore, stored.FolderId,
            options.Select(option => option.Id).Where(id => id.Length > 0).ToHashSet(StringComparer.Ordinal));
        FolderOptions = options;
        SelectedFolder = FolderOptions.FirstOrDefault(folder => folder.Id == wanted) ?? FolderOptions[0];
    }

    /// <summary>
    /// A routine action that worked needs no banner: the page already shows its result. Clearing
    /// also removes an earlier error that the success has made stale.
    /// </summary>
    private void ClearStatus() => IsStatusOpen = false;

    public void Dispose()
    {
        if (Volatile.Read(ref _disposed) == 0) FlushNotes();
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _meetings.Changed -= OnMeetingRuntimeChanged;
        _runtime.Dispose();
    }

    private static Muesli.Windows.MeetingItem ToMeetingItem(PersistedMeeting item) => new(
        item.Id, item.Title, item.CreatedAt, item.Transcript, item.Summary, item.SourcePath,
        item.ModelProfile, item.DurationMs, item.FolderId, item.WordCount, item.TemplateName,
        item.SpeakerAliases, item.HealthWarnings, item.SessionState, item.MicrophoneAudioPath,
        item.SystemAudioPath, item.SystemCaptureMode, item.RecoveredFromInterruption,
        item.LivePreviewModelId, item.LiveTranscriptOwnership, item.FinalTranscriptOwnerModelId,
        item.GapRecoveryModelId, item.ManualNotes, item.TitleIsManual, item.AutomationResult);

    private static string FormatDuration(int durationMs) => durationMs <= 0
        ? "0s"
        : TimeSpan.FromMilliseconds(durationMs).TotalHours >= 1
            ? TimeSpan.FromMilliseconds(durationMs).ToString(@"h\:mm\:ss")
            : TimeSpan.FromMilliseconds(durationMs).ToString(@"m\:ss");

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

public sealed record SpeakerAliasItem(string Source, string Replacement);
/// <summary>
/// One destination in the meeting-detail folder picker. <paramref name="DisplayName"/> shows
/// nesting as leading spaces the way the folder lists do, <paramref name="ParentSuffix"/> keeps a
/// nested folder distinguishable in the closed box where the indentation is gone, and
/// <paramref name="AccessibleName"/> is what UIA announces.
/// </summary>
public sealed record MeetingFolderOption(string Id, string DisplayName, string ParentSuffix, string AccessibleName)
{
    public bool HasParent => ParentSuffix.Length > 0;
}
