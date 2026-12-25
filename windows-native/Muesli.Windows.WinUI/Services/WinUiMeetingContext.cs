using Muesli.Windows.Services;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Insights;

namespace Muesli.Windows.WinUI.Services;

public sealed class MeetingModelNotReadyException(string modelName)
    : InvalidOperationException($"Download and verify {modelName} in Models before starting transcription.")
{
}

/// <summary>
/// Owns the real meeting capture/transcription lifecycle for the shipping WinUI process. It uses
/// the active profile and reuses the shared Platform coordinator and Core persistence records.
/// </summary>
public sealed class WinUiMeetingContext : IDisposable
{
    private readonly WinUiLibraryContext _library;
    private readonly AppLogService _log = new();
    private readonly NativeTranscriptionClient _transcription;
    private readonly MeetingRecordingCoordinator _coordinator;
    private readonly WinUiSettingsContext _settingsContext;
    private readonly IUiDispatcher? _dispatcher;
    private readonly NativeTextCleanupService _cleanup;
    private readonly TranscriptionPipelineService _pipeline;
    private MuesliSettings _settings;
    private string _title = "";
    private DateTime _startedAt;
    // The recording in progress, from capture start to its save, discard or failure.
    private AnalyticsAttempt? _analytics;
    private int _operationBusy;
    private int _startingOperation;
    private int _disposed;
    // Notes (cleanup, title, summary, automation) are written after Stop has freed the app, one
    // meeting at a time, and stop when the app closes.
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _notesGate = new();
    private Task _notesQueue = Task.CompletedTask;
    private readonly List<NotesRun> _writingNotes = new();
    // A "Keep meeting audio?" answer given at a Stop that then failed; the retry or recovery of the
    // same meeting uses it instead of asking twice.
    private (string MeetingId, Task<bool> Answer)? _pendingKeepAnswer;
    // Keep-audio choices waiting for their meeting's notes; quitting finishes the answered ones.
    private readonly List<(Task<bool> Answer, Task Applied)> _recordingChoices = new();

    public WinUiMeetingContext(WinUiLibraryContext library, WinUiSettingsContext? settings = null, IUiDispatcher? dispatcher = null)
    {
        _library = library;
        _settingsContext = settings ?? new WinUiSettingsContext(library);
        _settings = _settingsContext.Load();
        _dispatcher = dispatcher;
        _cleanup = new NativeTextCleanupService(_log);
        _pipeline = new TranscriptionPipelineService(_cleanup, _log);
        _transcription = new NativeTranscriptionClient(_settings.FinalMeetingModelId);
        _coordinator = new MeetingRecordingCoordinator(_transcription, _log);
        _coordinator.StateChanged += (_, _) =>
        {
            _recoverable = null;
            CaptureStatus = MeetingCaptureStatusFormatter.Describe(_coordinator.CaptureSnapshot);
            RaiseChanged();
        };
        _coordinator.HealthChanged += (_, _) =>
        {
            var status = MeetingCaptureStatusFormatter.Describe(_coordinator.CaptureSnapshot);
            if (status == CaptureStatus) return;
            CaptureStatus = status;
            RaiseChanged();
        };
        _coordinator.LiveTranscriptChanged += (_, snapshot) =>
        {
            LatestLiveSnapshot = snapshot;
            LiveTranscript = BuildLiveText(snapshot);
            RaiseChanged();
        };
        _coordinator.ProcessingStageChanged += (_, stage) => SetStage(stage);
        _coordinator.LiveTranscriptionFailed += (_, exception) =>
        {
            _log.Error("WinUI live meeting transcription failed.", exception);
            RaiseChanged();
        };
    }

    public event EventHandler? Changed;

    /// <summary>
    /// What is happening to a stopped meeting right now ("Transcribing", "Summarizing", …), or
    /// empty when nothing is being processed. The floating pill and the pages show it.
    /// </summary>
    public string ProcessingStage { get; private set; } = "";

    private void SetStage(MeetingProcessingStage? stage)
    {
        var label = stage is { } value ? MeetingProcessingStages.Label(value) : "";
        if (label == ProcessingStage) return;
        ProcessingStage = label;
        if (label.Length > 0) _log.Info($"Meeting processing stage. stage={stage}");
        RaiseChanged();
    }

    /// <summary>
    /// The step the notes written after a Stop are on ("Titling", "Summarizing", …), or empty
    /// before the first step. Kept apart from <see cref="ProcessingStage"/> so a meeting started
    /// meanwhile reports its own stages without overwriting these.
    /// </summary>
    public string NotesStage { get; private set; } = "";

    private void SetNotesStage(MeetingProcessingStage? stage)
    {
        var label = stage is { } value ? MeetingProcessingStages.Label(value) : "";
        if (label == NotesStage) return;
        NotesStage = label;
        RaiseChanged();
    }

    public void SettleInterruptedMeetings()
    {
        try
        {
            _library.SettleInterruptedMeetings(() => RecoverableSessions.Select(session => session.Journal.SessionId));
        }
        catch (Exception exception)
        {
            _log.Error("Interrupted meetings could not be marked as ended.", exception);
        }
    }

    public MeetingAudioWarningTracker AudioWarnings { get; } = new();

    public void DismissAudioWarning()
    {
        AudioWarnings.Dismiss();
        RaiseChanged();
    }

    public event EventHandler? SourceWarningDismissed;

    public MeetingSessionState State => _coordinator.State;

    public bool IsRecording => _coordinator.IsRecording;

    /// <summary>Whether this meeting's notes are being written after its Stop or recovery.</summary>
    public bool IsWritingNotes(string meetingId)
    {
        lock (_notesGate) return _writingNotes.Exists(run => run.MeetingId == meetingId);
    }

    /// <summary>Whether any meeting's notes are still being written.</summary>
    public bool HasNotesInProgress
    {
        get { lock (_notesGate) return _writingNotes.Count > 0; }
    }

    public MeetingDocumentWork DocumentWork { get; } = new();

    private void EnsureNothingIsWorkingOn(string meetingId)
    {
        if (IsWritingNotes(meetingId)) throw new InvalidOperationException("This meeting's notes are still being written. Try again when they are ready.");
        if (DocumentWork.IsRunningFor(meetingId)) throw new InvalidOperationException("muesli is still working on this meeting. Try again when it is done.");
    }

    public bool IsBusy => _coordinator.IsBusy || Volatile.Read(ref _operationBusy) != 0;

    public bool IsPaused => _coordinator.State == MeetingSessionState.RecoverableInterruption;

    /// <summary>
    /// A recording is being started or resumed and capture is not live yet. Busy for command
    /// gating, but not transcription: the pill shows Preparing, not Transcribing.
    /// </summary>
    public bool IsStarting =>
        Volatile.Read(ref _startingOperation) != 0 || _coordinator.State == MeetingSessionState.Preparing;

    /// <summary>
    /// Linear RMS (0–1) of what is being captured right now, the louder of microphone and system
    /// audio. Read directly by the waveform animations; it does not depend on live transcription.
    /// </summary>
    public float CurrentLevel => _coordinator.Levels.Current;

    private CancellationTokenSource? _startCancellation;

    public bool CanCancelStart => _startCancellation is { IsCancellationRequested: false };

    public void CancelStart() => _startCancellation?.Cancel();

    public string? ActiveMeetingId { get; private set; }

    /// <summary>macOS screenRecordingSessionID: identifies this capture session's screen clips, so a
    /// discard (including of a resumed meeting) removes only the clips it added.</summary>
    public Guid CaptureSessionId { get; private set; } = Guid.NewGuid();


    /// <summary>Routes the meeting audio feed into the active screen clip; null detaches it.</summary>
    public Action<float[], long, bool>? ScreenAudioSink { get => _coordinator.ScreenAudioSink; set => _coordinator.ScreenAudioSink = value; }

    public long ElapsedMeetingSamples => _coordinator.ElapsedMeetingSamples;

    /// <summary>Finishes screen recording before the meeting stops (false) or is discarded (true).</summary>
    public Func<bool, Task>? ScreenRecordingFinishing { get; set; }

    /// <summary>True when screen clips (saved or journaled) belong to the meeting; a read error answers true.</summary>
    public Func<string, bool>? HasScreenMedia { get; set; }

    /// <summary>Clips reference the meeting row, so screen recording saves the in-progress draft first.</summary>
    public void EnsureDraftSaved() => SaveManualNotesCore();
    public string ActiveTitle => _title;
    public string ManualNotes { get; private set; } = "";
    public bool AreNotesSaved { get; private set; } = true;
    public bool IsSourceMissing { get; private set; }
    public MeetingEndSuggestionTracker EndSuggestions => _coordinator.EndSuggestions;
    public bool IsRollingPreview => string.IsNullOrWhiteSpace(_settings.LiveMeetingModelId);
    public bool IsResumingFinishedMeeting => _coordinator.ResumedMeeting is not null;
    public string LiveTranscriptPrefix => _coordinator.ResumedMeeting?.Transcript ?? "";
    public string PreviousMeetingNotes => _coordinator.ResumedMeeting is { } prior
        ? string.IsNullOrWhiteSpace(prior.Summary) ? prior.Transcript : prior.Summary : "";

    public void SetSourceMissing(bool missing)
    {
        if (IsSourceMissing == missing) return;
        IsSourceMissing = missing;
        RaiseChanged();
    }

    public void KeepRecording()
    {
        SourceWarningDismissed?.Invoke(this, EventArgs.Empty);
        SetSourceMissing(false);
    }

    public void SaveManualNotes(string notes)
    {
        ThrowIfDisposed();
        if (ActiveMeetingId is null || (!IsRecording && !IsPaused) || IsBusy)
            throw new InvalidOperationException("Notes can be edited while a meeting is recording or paused.");
        ManualNotes = notes;
        AreNotesSaved = false;
        SaveManualNotesCore();
    }

    /// <summary>Records typed notes in memory; Stop, discard and the debounced save persist them.</summary>
    public void UpdateManualNotesDraft(string notes)
    {
        ThrowIfDisposed();
        if (ActiveMeetingId is null) return;
        ManualNotes = notes;
        AreNotesSaved = false;
    }

    private PersistedMeeting DraftMeeting(string id) => _library.FindMeeting(id) ?? new PersistedMeeting
    {
        SchemaVersion = PersistedMeeting.CurrentSchemaVersion,
        Id = id, Title = _title, CreatedAt = _startedAt,
        ModelProfile = _settings.FinalMeetingModelId, SessionState = State
    };

    // macOS lastRecordingTemplateSelection: the last saved choice, kept in case the library can't be read at Stop.
    private string? _recordingTemplate;

    public IReadOnlyList<string> TemplateNames => MeetingSummaryService.BuiltInTemplateNames
        .Concat(_library.LoadMeetingTemplates().Select(template => template.Name))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The template the live meeting will be summarized with.</summary>
    public string RecordingTemplate => _recordingTemplate ?? MeetingSummaryService.NormalizeTemplateName(_settings.MeetingSummaryTemplate);

    /// <summary>
    /// macOS selectRecordingTemplate (14617391): saves a per-meeting choice while recording, without generating
    /// notes or changing the default. Locked once Stop begins.
    /// </summary>
    public void SelectRecordingTemplate(string name)
    {
        ThrowIfDisposed();
        if (ActiveMeetingId is not { } id || (!IsRecording && !IsPaused) || IsBusy)
            throw new InvalidOperationException("The template is locked once recording stops.");
        var normalized = MeetingSummaryService.NormalizeTemplateName(name);
        normalized = TemplateNames.FirstOrDefault(template => string.Equals(template, normalized, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("That template no longer exists. Choose another template and try again.");
        SaveMeeting(DraftMeeting(id) with { TemplateName = normalized });
        _recordingTemplate = normalized;
        RaiseChanged();
    }

    /// <summary>macOS lockMeetingTemplateForProcessing (23c3fe69): the saved choice, else the last one saved this session.</summary>
    private string LockRecordingTemplate(string id)
    {
        var template = _recordingTemplate;
        try
        {
            if (_library.FindMeeting(id)?.TemplateName is { Length: > 0 } saved) template = saved;
        }
        catch (Exception exception)
        {
            _log.Error("Meeting template could not be read at Stop; keeping the saved selection.", exception);
        }
        _recordingTemplate = null;
        return template ?? MeetingSummaryService.NormalizeTemplateName(_settings.MeetingSummaryTemplate);
    }

    private void SaveManualNotesCore()
    {
        if (ActiveMeetingId is null) return;
        var meeting = DraftMeeting(ActiveMeetingId);
        try { SaveMeeting(MeetingNotesComposer.ApplyManualNotes(meeting, ManualNotes)); }
        catch (Exception exception)
        {
            _log.Error("Meeting written notes could not be saved; the draft remains in memory.", exception);
            throw;
        }
        AreNotesSaved = true;
    }


    public string LiveTranscript { get; private set; } = "";

    public string CaptureStatus { get; private set; } = "Not recording";

    /// <summary>When the active recording started; the recording page's elapsed timer counts from here.</summary>
    public DateTime StartedAt => _startedAt;

    // Discovery reads (and repairs) journals on disk. Cache it so live snapshots, which raise
    // Changed several times a second, never rescan; lifecycle transitions invalidate it.
    private IReadOnlyList<RecoverableMeetingSession>? _recoverable;

    public IReadOnlyList<RecoverableMeetingSession> RecoverableSessions =>
        _recoverable ??= _coordinator.DiscoverRecoverableSessions();

    /// <summary>
    /// Stop was requested but saving failed; the audio is retained and Stop retries. Distinct from
    /// a user pause, which shares the coordinator's interrupted state.
    /// </summary>
    public bool FinalizationFailed { get; private set; }

    public LiveTranscriptSnapshot? LatestLiveSnapshot { get; private set; }

    public MeetingCaptureSnapshot CaptureSnapshot => _coordinator.CaptureSnapshot;

    /// <summary>macOS starts a Quick Note as "Meeting"; the real title is generated when it is saved.</summary>
    public const string QuickNoteTitle = "Meeting";

    /// <summary>macOS 7c3abb66: a Quick Note started inside a folder is filed there.</summary>
    public async Task StartQuickNoteAsync(CancellationToken cancellationToken = default, string? folderId = null)
    {
        await StartMeetingAsync(QuickNoteTitle, null, cancellationToken);
        if (ExistingFolder(folderId) is { } folder && ActiveMeetingId is { } id)
            SaveMeeting(DraftMeeting(id) with { FolderId = folder });
    }

    /// <summary>The folder, unless it was deleted meanwhile (macOS inserts with <c>SELECT id FROM meeting_folders</c>).</summary>
    private string? ExistingFolder(string? folderId) =>
        !string.IsNullOrWhiteSpace(folderId) && _library.History.LoadMeetingFolders().Any(folder => folder.Id == folderId) ? folderId : null;

    public Task StartMeetingAsync(string title, int? processId, CancellationToken cancellationToken = default) =>
        RunOperationAsync(async () =>
        {
            if (IsRecording || IsPaused) throw new InvalidOperationException("A meeting is already active.");
            await RefreshSettingsAsync(cancellationToken);
            _title = title;
            try { await StartCoreAsync(processId, cancellationToken); }
            catch (Exception exception)
            {
                DiagnosticIncidentPrompts.Record(DiagnosticIncident.MeetingStartFailed, "start_meeting_recording", _settings.FinalMeetingModelId, exception);
                throw;
            }
            return true;
        }, starting: true);

    public Task ResumeFinishedAsync(string meetingId, CancellationToken cancellationToken = default) => RunOperationAsync(async () =>
    {
        if (IsRecording || IsPaused) throw new InvalidOperationException("Finish the active meeting first.");
        var meeting = _library.FindMeeting(meetingId) ?? throw new InvalidOperationException("The meeting no longer exists.");
        if (!MeetingContinuation.CanContinue(meeting)) throw new InvalidOperationException("Only completed meetings can be resumed.");
        EnsureNothingIsWorkingOn(meetingId);
        await RefreshSettingsAsync(cancellationToken);
        _title = meeting.Title;
        await StartCoreAsync(null, cancellationToken, meeting);
        return true;
    }, starting: true);

    public Task StartFollowUpAsync(string meetingId, CancellationToken cancellationToken = default) => RunOperationAsync(async () =>
    {
        if (IsRecording || IsPaused) throw new InvalidOperationException("Finish the active meeting first.");
        var predecessor = _library.FindMeeting(meetingId) ?? throw new InvalidOperationException("The meeting no longer exists.");
        if (!MeetingContinuation.CanContinue(predecessor)) throw new InvalidOperationException("Only completed meetings can have follow-ups.");
        EnsureNothingIsWorkingOn(meetingId);
        if (!_library.SupportsMeetingThreads) throw new InvalidOperationException("Meeting threads require the SQLite library.");
        await RefreshSettingsAsync(cancellationToken);
        _title = MeetingContinuation.FollowUpTitle(predecessor.Title);
        await StartCoreAsync(null, cancellationToken);
        try
        {
            SaveManualNotesCore();
            var draft = _library.FindMeeting(ActiveMeetingId!)! with { FolderId = predecessor.FolderId };
            SaveMeeting(draft);
            _library.LinkFollowUp(predecessor, draft);
        }
        catch
        {
            await _coordinator.CancelAsync();
            _ = TakeRecordingAttempt()?.Finish(AnalyticsOutcome.Failed);
            if (ActiveMeetingId is { } id) _library.DeleteMeeting(id);
            ActiveMeetingId = null;
            throw;
        }
        return true;
    }, starting: true);

    private async Task StartCoreAsync(int? processId, CancellationToken cancellationToken, PersistedMeeting? resumedMeeting = null)
    {
        ThrowIfDisposed();
        // Fail before opening either audio channel. The final model writes the transcript, or fills
        // the gaps a live model leaves, so a recording started without it could not be finished.
        if (!_transcription.IsSelectedModelReady)
            throw new MeetingModelNotReadyException(_transcription.ModelDisplayName);
        _suspendedForPower = false;
        CaptureSessionId = Guid.NewGuid();
        _pendingKeepAnswer = null;
        LiveTranscript = "";
        LatestLiveSnapshot = null;
        ManualNotes = "";
        AreNotesSaved = true;
        ActiveMeetingId = null;
        _recordingTemplate = null;
        IsSourceMissing = false;
        _startedAt = DateTime.Now;
        LiveTranscriptionConfiguration? liveConfiguration = null;
        if (!string.IsNullOrWhiteSpace(_settings.LiveMeetingModelId))
        {
            liveConfiguration = new LiveTranscriptionConfiguration(
                _settings.LiveMeetingModelId,
                // The live model's text is the final transcript; only measured gaps are redone.
                LiveTranscriptOwnershipMode.UnifiedLiveAndFinal,
                _settings.ShowLiveWaveformOnHover);
        }

        using var startCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _startCancellation = startCancellation;
        RaiseChanged();
        MeetingStartResult start;
        try
        {
            start = await _coordinator.StartAsync(
                microphoneName: MicrophoneChoices.Normalize(_settings.MeetingMicrophoneName),
                title: _title,
                retainRecording: MeetingRecordingSavePolicies.RetainsAtStop(MeetingRecordingSavePolicies.Resolve(_settings)),
                targetProcessId: processId,
                cancellationToken: startCancellation.Token,
                liveConfiguration: liveConfiguration,
                resumedMeeting: resumedMeeting);
            if (startCancellation.IsCancellationRequested)
            {
                await _coordinator.CancelAsync();
                throw new OperationCanceledException(startCancellation.Token);
            }
        }
        finally { _startCancellation = null; }
        ActiveMeetingId = resumedMeeting?.Id ?? start.MeetingId;
        if (resumedMeeting is not null) ManualNotes = resumedMeeting.ManualNotes;
        _ = TakeRecordingAttempt()?.Finish(AnalyticsOutcome.Cancelled);
        _analytics = App.Telemetry?.Begin(AnalyticsFeature.Meeting);
        CaptureStatus = MeetingCaptureStatusFormatter.Describe(_coordinator.CaptureSnapshot);
        RaiseChanged();
    }

    public Task<PersistedMeeting> StopAndSaveAsync(CancellationToken cancellationToken = default) =>
        RunOperationAsync(async () =>
        {
            var attempt = TakeRecordingAttempt();
            try
            {
                return await ReportAsync(
                    attempt,
                    () => StopAndSaveCoreAsync(cancellationToken),
                    (AnalyticsField.Saved, AnalyticsValue.Yes));
            }
            catch (MeetingSessionRecoverableException)
            {
                // Not an outcome yet: the recording is kept and the user can stop it again.
                _analytics = attempt;
                throw;
            }
        });

    private async Task<PersistedMeeting> StopAndSaveCoreAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        // Retry a failed autosave before stopping capture. A storage error must not lose writing.
        if (!AreNotesSaved) SaveManualNotesCore();
        if (ScreenRecordingFinishing is { } finishScreen) await finishScreen(false);
        _coordinator.DiarizeMicrophoneAudio = _settings.DiarizeMicrophoneAudio;
        var template = ActiveMeetingId is { } activeId ? LockRecordingTemplate(activeId) : null;
        RecordedMeetingResult result;
        var savePolicy = MeetingRecordingSavePolicies.Resolve(_settings);
        // macOS asks "Keep meeting audio?" as the recording stops, not after transcription. If the
        // stop fails and the session stays recoverable, the answer is kept for the retry or recovery.
        var askedAtStop = savePolicy == MeetingRecordingSavePolicies.Prompt
            ? TakePendingKeepAnswer(ActiveMeetingId) ?? (AskToKeepRecordingAsync is { } askNow ? askNow(CurrentTitle()) : null)
            : null;
        try
        {
            result = await _coordinator.StopAsync(
                _title,
                MeetingRecordingSavePolicies.RetainsAtStop(savePolicy),
                cancellationToken);
        }
        catch (MeetingSessionRecoverableException exception)
        {
            if (askedAtStop is not null && ActiveMeetingId is { } failedId) _pendingKeepAnswer = (failedId, askedAtStop);
            FinalizationFailed = true;
            RaiseChanged();
            DiagnosticIncidentPrompts.Record(DiagnosticIncident.MeetingProcessingFailed, "meeting_stop_processing", _settings.FinalMeetingModelId, exception);
            throw;
        }
        FinalizationFailed = false;
        var prior = _coordinator.ResumedMeeting;
        if (askedAtStop is not null && ActiveMeetingId is { } stoppedId) _pendingKeepAnswer = (stoppedId, askedAtStop);
        var persisted = PersistOrKeepRecoverable(result, "meeting_stop_save");
        _pendingKeepAnswer = null;
        var unchangedSpeech = IsResumingFinishedMeeting && string.IsNullOrWhiteSpace(result.Transcript);
        _coordinator.AcknowledgePersisted(result.MeetingId);
        ActiveMeetingId = null;
        IsSourceMissing = false;
        if (!unchangedSpeech && template is not null && persisted.TemplateName != template)
        {
            persisted = persisted with { TemplateName = template };
            SaveMeeting(persisted);
        }
        // The transcript is saved: the app is free from here. Notes are written in the background.
        WriteNotesWithRecordingChoice(persisted, prior, savePolicy, askedAtStop, unchangedSpeech);
        LiveTranscript = "";
        LatestLiveSnapshot = null;
        CaptureStatus = MeetingCaptureStatusFormatter.Describe(_coordinator.CaptureSnapshot);
        RaiseChanged();
        return persisted;
    }

    private string CurrentTitle() =>
        ActiveMeetingId is { } id && _library.FindMeeting(id)?.Title is { Length: > 0 } saved ? saved : _title;

    private Task<bool>? TakePendingKeepAnswer(string? meetingId)
    {
        if (_pendingKeepAnswer is not { } pending || pending.MeetingId != meetingId) return null;
        _pendingKeepAnswer = null;
        return pending.Answer;
    }

    /// <summary>
    /// Shows macOS's "Keep meeting audio?" question for the named meeting and returns true to keep
    /// the audio. Set by the app; when unset (or the question cannot be shown) the audio is kept.
    /// </summary>
    public Func<string, Task<bool>>? AskToKeepRecordingAsync { get; set; }

    /// <summary>
    /// Queues the notes for a stopped or recovered recording and applies the recording policy to
    /// this capture's audio: under "Ask every time" the "Keep meeting audio?" answer (the one asked
    /// at Stop, or for a recovered recording one asked now); under "Never" the audio a recovered
    /// recording kept from an earlier policy is removed. Nothing here holds up the app: the answer
    /// is applied once the notes are saved or have failed.
    /// </summary>
    private void WriteNotesWithRecordingChoice(
        PersistedMeeting persisted,
        PersistedMeeting? prior,
        string savePolicy,
        Task<bool>? askedAtStop,
        bool unchangedSpeech)
    {
        // The choice is about this capture's audio only: a resume keeps the earlier recording
        // whatever the answer. It applies whenever audio was captured, even with no speech in it.
        var captureFiles = MeetingRecordingCapture.CaptureFiles(persisted, prior);
        var keepAudio = captureFiles.Count == 0 ? null
            : savePolicy == MeetingRecordingSavePolicies.Never ? Task.FromResult(false)
            : savePolicy == MeetingRecordingSavePolicies.Prompt
                ? askedAtStop ?? (AskToKeepRecordingAsync is { } ask ? ask(persisted.Title) : null)
                : null;
        var notes = unchangedSpeech ? Task.FromResult(persisted) : QueueNotes(persisted);
        Task finished = notes;
        if (keepAudio is not null)
        {
            var applied = ApplyRecordingChoiceAsync(
                persisted.Id, MeetingRecordingPaths.Of(persisted), MeetingRecordingPaths.Of(prior), captureFiles, keepAudio, notes,
                savePolicy == MeetingRecordingSavePolicies.Never ? "the recording setting is Never" : "as answered");
            lock (_notesGate)
            {
                _recordingChoices.RemoveAll(choice => choice.Applied.IsCompleted);
                _recordingChoices.Add((keepAudio, applied));
            }
            finished = applied;
        }
        if (captureFiles.Count > 0)
            _ = TidyRecordingAsync(persisted, prior, _settings.MeetingRecordingFormat == "m4a", finished);
    }

    /// <summary>
    /// Writes a meeting's notes after the ones already queued, with the settings of this moment.
    /// Never faults: a failure is logged and the meeting keeps its saved transcript, so a new
    /// meeting is never blocked by the notes of the last one.
    /// </summary>
    private Task<PersistedMeeting> QueueNotes(PersistedMeeting meeting, bool reportStages = false)
    {
        var settings = _settings;
        var token = _lifetime.Token;
        var run = new NotesRun(meeting.Id, reportStages);
        Task<PersistedMeeting> notes;
        lock (_notesGate)
        {
            _writingNotes.Add(run);
            notes = WriteNotesAfterAsync(_notesQueue, meeting, settings, run, token);
            _notesQueue = notes;
        }
        RaiseChanged();
        return notes;
    }

    /// <summary>
    /// One queued write of a meeting's notes. Tracked by run, not by meeting: a meeting resumed
    /// while its last run's automation is finishing queues a second run of its own.
    /// </summary>
    private sealed class NotesRun(string meetingId, bool reportStages)
    {
        public string MeetingId { get; } = meetingId;
        public bool ReportStages { get; } = reportStages;
    }

    private async Task<PersistedMeeting> WriteNotesAfterAsync(
        Task previous,
        PersistedMeeting meeting,
        MuesliSettings settings,
        NotesRun run,
        CancellationToken cancellationToken)
    {
        // Return to the caller (and out of the queue lock) before any work runs.
        await Task.Yield();
        try { await previous; }
        catch { /* the previous meeting's failure was logged there */ }
        try
        {
            return await FinalizeMeetingAsync(meeting, settings, run, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _log.Info("Meeting notes stopped because muesli is closing; the transcript is saved.");
        }
        catch (Exception exception)
        {
            _log.Error("Meeting notes could not be written; the transcript is saved.", exception);
        }
        finally
        {
            EndNotes(run);
        }
        return Volatile.Read(ref _disposed) == 0 ? _library.FindMeeting(meeting.Id) ?? meeting : meeting;
    }

    /// <summary>
    /// The run's notes are saved (or will not be): the meeting page, the pill and quitting stop
    /// waiting. Runs before post-meeting automation, which can take a minute and needs nothing from
    /// them; the run stays in the queue until the automation is done.
    /// </summary>
    private void EndNotes(NotesRun run)
    {
        bool ended;
        lock (_notesGate) ended = _writingNotes.Remove(run);
        if (!ended) return;
        if (!run.ReportStages) NotesStage = "";
        if (Volatile.Read(ref _disposed) == 0) RaiseChanged();
    }

    private async Task ApplyRecordingChoiceAsync(
        string meetingId,
        MeetingRecordingPaths captured,
        MeetingRecordingPaths earlier,
        IReadOnlyCollection<string> captureFiles,
        Task<bool> keepAudio,
        Task finalizing,
        string reason)
    {
        bool keep;
        try { keep = await keepAudio; }
        catch { keep = true; }
        // The hook may still be handed the files; delete only after notes and automation are done.
        try { await finalizing; }
        catch { /* the notes failed; the answer still stands */ }
        await DocumentWork.WhenDoneAsync(meetingId);
        if (keep || Volatile.Read(ref _disposed) != 0) return;
        try
        {
            // Only while the meeting still plays this capture: if it was deleted, or resumed again
            // while the question was open, those files may now belong to newer audio.
            if (_library.FindMeeting(meetingId) is not { } current || !captured.SameFilesAs(current) ||
                (ActiveMeetingId == meetingId && (IsRecording || IsPaused || IsBusy)))
            {
                _log.Info("Meeting audio kept: the meeting changed before the keep-audio answer was applied.");
                return;
            }
            var failed = _library.RemoveCaptureAudio(meetingId, earlier, captureFiles);
            _log.Info($"Meeting audio not kept, {reason}. files={captureFiles.Count}; failedFiles={failed}; earlierKept={earlier.MicrophonePath is not null || earlier.SystemPath is not null}");
            RaiseChanged();
        }
        catch (Exception exception)
        {
            _log.Error("Meeting audio could not be removed after the user chose not to keep it.", exception);
        }
    }

    /// <summary>
    /// Asks how to discard the active recording, then discards it. Every user-facing discard
    /// (Meetings page, floating pill) goes through here so audio and notes are never deleted
    /// without confirmation. Returns the outcome status, or null when the user keeps recording.
    /// </summary>
    public async Task<string?> ConfirmAndDiscardAsync(IAppDialogService dialogs, bool hasNotes)
    {
        var resumed = IsResumingFinishedMeeting;
        var choice = resumed
            ? await dialogs.ConfirmDestructiveAsync("Discard only this resumed recording? The original meeting and your written notes will be kept.",
                "Discard resumed recording", "Discard new recording", "Cancel")
            : hasNotes
            ? await dialogs.ChooseAsync("Discard the audio recording? You can keep your written notes as a note-only meeting.",
                "Discard recording", "Keep notes", "Delete draft", "Cancel")
            : await dialogs.ConfirmDestructiveAsync("Discard this audio recording?", "Discard recording", "Discard", "Cancel");
        if (choice is not (AppDialogChoice.Primary or AppDialogChoice.Secondary)) return null;
        var keepNotes = resumed || hasNotes && choice == AppDialogChoice.Primary;
        await CancelAsync(keepNotes);
        return resumed ? "Resumed recording discarded. Original meeting kept." : keepNotes ? "Recording discarded. Written notes saved." : "Recording discarded";
    }

    public async Task CancelAsync(bool keepNotes = false)
    {
        ThrowIfDisposed();
        if (IsBusy) throw new InvalidOperationException("Wait for the current meeting operation to finish.");
        if (keepNotes) SaveManualNotesCore();
        var resumed = IsResumingFinishedMeeting;
        if (ScreenRecordingFinishing is { } finishScreen) await finishScreen(true);
        await _coordinator.CancelAsync();
        _pendingKeepAnswer = null;
        // Saved when something of the meeting remains: its written notes, or the meeting a resumed
        // recording was added to.
        _ = TakeRecordingAttempt()?.Finish(
            AnalyticsOutcome.Discarded,
            (AnalyticsField.Saved, keepNotes || resumed ? AnalyticsValue.Yes : AnalyticsValue.No));
        FinalizationFailed = false;
        if (ActiveMeetingId is { } id)
        {
            if (resumed) { /* Discard only the appended capture; the existing meeting and writing survive. */ }
            else if (keepNotes && _library.FindMeeting(id) is { } draft)
                SaveMeeting(draft with { SessionState = MeetingSessionState.NoteOnly });
            else _library.DeleteMeeting(id);
        }
        ActiveMeetingId = null;
        ManualNotes = "";
        IsSourceMissing = false;
        LiveTranscript = "";
        LatestLiveSnapshot = null;
        CaptureStatus = MeetingCaptureStatusFormatter.Describe(_coordinator.CaptureSnapshot);
        RaiseChanged();
    }

    public async Task PauseAsync()
    {
        ThrowIfDisposed();
        await _coordinator.SuspendAsync(
            "user paused recording",
            "Recording paused. Capture will resume when you choose Resume.",
            "user-pause");
        CaptureStatus = MeetingCaptureStatusFormatter.Describe(_coordinator.CaptureSnapshot);
        RaiseChanged();
    }

    // Windows sleep: checkpoint the capture so the audio survives, and resume on wake only when
    // the sleep (not the user) paused it.
    private volatile bool _suspendedForPower;
    private volatile Task _suspendingForPower = Task.CompletedTask;

    public Task SuspendForPowerAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || !IsRecording) return Task.CompletedTask;
        _suspendedForPower = true;
        return _suspendingForPower = SuspendForPowerCoreAsync();
    }

    private async Task SuspendForPowerCoreAsync()
    {
        await _coordinator.SuspendAsync();
        CaptureStatus = MeetingCaptureStatusFormatter.Describe(_coordinator.CaptureSnapshot);
        RaiseChanged();
    }

    public async Task ResumeAfterPowerAsync()
    {
        if (!_suspendedForPower || Volatile.Read(ref _disposed) != 0) return;
        _suspendedForPower = false;
        await _suspendingForPower;
        if (IsPaused) await ResumeAsync();
    }

    public async Task ResumeAsync()
    {
        ThrowIfDisposed();
        await _coordinator.ResumeAsync();
        _suspendedForPower = false;
        FinalizationFailed = false;
        CaptureStatus = MeetingCaptureStatusFormatter.Describe(_coordinator.CaptureSnapshot);
        RaiseChanged();
    }

    public Task<PersistedMeeting> FinalizeRecoverableAsync(
        RecoverableMeetingSession recovery,
        CancellationToken cancellationToken = default) => RunOperationAsync(async () =>
        {
            if (IsRecording || IsPaused) throw new InvalidOperationException("Finish the active meeting before recovering another.");
            if (recovery.Journal.ResumedMeeting is { } original && _library.FindMeeting(original.Id) is null)
                throw new InvalidOperationException("The original meeting was deleted. Discard this recovered capture to avoid restoring deleted content.");
            await RefreshSettingsAsync(cancellationToken);
            return await FinalizeRecoverableCoreAsync(recovery, cancellationToken);
        });

    private async Task<PersistedMeeting> FinalizeRecoverableCoreAsync(
        RecoverableMeetingSession recovery,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var result = await _coordinator.FinalizeRecoverableAsync(recovery, cancellationToken);
        var persisted = PersistOrKeepRecoverable(result, "meeting_recovery_save");
        var unchangedSpeech = IsResumingFinishedMeeting && string.IsNullOrWhiteSpace(result.Transcript);
        _coordinator.AcknowledgePersisted(result.MeetingId);
        // A recovered recording gets the same recording choice as a stopped one: the answer given
        // at a Stop that failed, or the question now. Its notes are written in the background.
        WriteNotesWithRecordingChoice(
            persisted, recovery.Journal.ResumedMeeting, MeetingRecordingSavePolicies.Resolve(_settings),
            TakePendingKeepAnswer(persisted.Id), unchangedSpeech);
        LiveTranscript = "";
        LatestLiveSnapshot = null;
        CaptureStatus = MeetingCaptureStatusFormatter.Describe(_coordinator.CaptureSnapshot);
        RaiseChanged();
        return persisted;
    }

    public Task DiscardRecoveryAsync(RecoverableMeetingSession recovery) => RunOperationAsync(() =>
    {
        if (IsRecording || IsPaused) throw new InvalidOperationException("Finish the active meeting before discarding recovered audio.");
        var id = recovery.Journal.SessionId;
        _coordinator.DiscardRecoverable(id);
        _pendingKeepAnswer = null;
        _recoverable = null;
        if (recovery.Journal.ResumedMeeting is null && _library.FindMeeting(id) is { } draft && string.IsNullOrWhiteSpace(draft.Transcript))
        {
            // macOS resolveLiveMeetingAfterStopFailure: a draft that owns screen video is kept.
            if (string.IsNullOrWhiteSpace(draft.ManualNotes) && HasScreenMedia?.Invoke(id) != true) _library.DeleteMeeting(id);
            else SaveMeeting(draft with { SessionState = MeetingSessionState.NoteOnly });
        }
        RaiseChanged();
        return Task.FromResult(true);
    });

    public Task<PersistedMeeting> ImportAsync(
        string sourcePath,
        IProgress<TranscriptionProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? folderId = null) => RunOperationAsync(async () =>
        {
            if (IsRecording || IsPaused) throw new InvalidOperationException("Finish the active meeting before importing media.");
            await RefreshSettingsAsync(cancellationToken);
            return await ReportAsync(
                App.Telemetry?.Begin(AnalyticsFeature.Workflow, (AnalyticsField.Feature, AnalyticsValue.Imported)),
                () => ImportCoreAsync(sourcePath, progress, cancellationToken, folderId));
        });

    /// <summary>Reports the one terminal outcome of a recording or an import. Never the content.</summary>
    private static async Task<PersistedMeeting> ReportAsync(
        AnalyticsAttempt? attempt,
        Func<Task<PersistedMeeting>> operation,
        params (AnalyticsField Field, AnalyticsValue Value)[] successFields)
    {
        try
        {
            var meeting = await operation();
            _ = attempt?.Finish(AnalyticsOutcome.Success, successFields);
            return meeting;
        }
        catch (MeetingSessionRecoverableException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _ = attempt?.Finish(AnalyticsOutcome.Cancelled);
            throw;
        }
        catch
        {
            _ = attempt?.Finish(AnalyticsOutcome.Failed);
            throw;
        }
    }

    private AnalyticsAttempt? TakeRecordingAttempt()
    {
        var attempt = _analytics;
        _analytics = null;
        return attempt;
    }

    private async Task<PersistedMeeting> ImportCoreAsync(
        string sourcePath,
        IProgress<TranscriptionProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? folderId = null)
    {
        ThrowIfDisposed();
        if (!MediaImportFormats.IsSupported(sourcePath))
        {
            throw new NotSupportedException(MediaImportFormats.ConversionGuidanceFor(sourcePath));
        }

        var title = Path.GetFileNameWithoutExtension(sourcePath);
        var result = await _transcription.TranscribeFileAsync(title, sourcePath, progress, cancellationToken);
        if (string.IsNullOrWhiteSpace(result.Text))
        {
            throw new InvalidOperationException("No speech was detected in the selected file.");
        }

        var transcript = result.Text.Trim();
        var meeting = new PersistedMeeting
        {
            SchemaVersion = PersistedMeeting.CurrentSchemaVersion,
            Id = $"meet_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Guid.NewGuid().ToString("N")[..8]}",
            Title = title,
            CreatedAt = DateTime.Now,
            DurationMs = result.DurationMs,
            Transcript = transcript,
            Summary = "",
            SourcePath = Path.GetFullPath(sourcePath),
            ModelProfile = _transcription.ModelId,
            WordCount = CountWords(transcript),
            SessionState = MeetingSessionState.Completed,
            SystemCaptureMode = "imported-media",
            FinalTranscriptOwnerModelId = _transcription.ModelId,
            // Checked after transcription: the folder may have been deleted while the import ran.
            FolderId = ExistingFolder(folderId)
        };
        SaveMeeting(meeting);
        // An import still waits for its notes (the page opens the finished meeting), behind any
        // stopped meeting's notes so the cleanup and notes models are used one meeting at a time.
        meeting = await QueueNotes(meeting, reportStages: true);
        RaiseChanged();
        return meeting;
    }

    public async Task PreserveForShutdownAsync()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { if (!AreNotesSaved) SaveManualNotesCore(); }
        catch (Exception exception) { _log.Error("Meeting written notes could not be saved while quitting.", exception); }
        await _coordinator.PreserveForShutdownAsync();

        // Quitting stops the notes. Audio the user already declined (or the Never setting rejected)
        // waits for those notes before it is removed, so it is removed here, while the library is
        // still open; disposal would skip it. An unanswered question keeps the audio, as on macOS.
        _lifetime.Cancel();
        Task[] answered;
        lock (_notesGate)
        {
            answered = _recordingChoices
                .Where(choice => choice.Answer.IsCompleted && !choice.Applied.IsCompleted)
                .Select(choice => choice.Applied)
                .ToArray();
        }
        if (answered.Length == 0) return;
        // Cancelled notes end within moments; the bound only keeps a stuck file from holding Quit.
        await Task.WhenAny(Task.WhenAll(answered), Task.Delay(TimeSpan.FromSeconds(10)));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifetime.Cancel();
        _coordinator.Dispose();
        _transcription.Dispose();
        _cleanup.Dispose();
    }

    private PersistedMeeting PersistOrKeepRecoverable(RecordedMeetingResult result, string operation)
    {
        try { return Persist(result); }
        catch (Exception exception)
        {
            _log.Error("The finished meeting could not be saved; its audio is kept for another try.", exception);
            _coordinator.KeepUnpersisted(result.MeetingId, exception);
            _recoverable = null;
            FinalizationFailed = true;
            RaiseChanged();
            DiagnosticIncidentPrompts.Record(DiagnosticIncident.MeetingProcessingFailed, operation, _settings.FinalMeetingModelId, exception);
            throw new MeetingSessionRecoverableException(
                $"{exception.Message} The recorded audio is kept on this PC, so you can try again.",
                result.MeetingId,
                exception);
        }
    }

    private PersistedMeeting Persist(RecordedMeetingResult result)
    {
        var transcript = result.Transcript?.Trim() ?? "";
        var meeting = new PersistedMeeting
        {
            SchemaVersion = PersistedMeeting.CurrentSchemaVersion,
            Id = result.MeetingId,
            Title = result.Title,
            CreatedAt = result.StartedAt,
            DurationMs = result.DurationMs,
            Transcript = transcript,
            Summary = "",
            SourcePath = string.Join(
                "; ",
                new[] { result.MicAudioPath, result.SystemAudioPath }
                    .Where(path => !string.IsNullOrWhiteSpace(path))),
            ModelProfile = _transcription.ModelId,
            WordCount = CountWords(transcript),
            HealthWarnings = result.HealthWarnings ?? [],
            SessionState = result.SessionState,
            MicrophoneAudioPath = result.MicAudioPath,
            SystemAudioPath = result.SystemAudioPath,
            SystemCaptureMode = result.SystemCaptureMode,
            RecoveredFromInterruption = result.RecoveredFromInterruption,
            LivePreviewModelId = result.LivePreviewModelId,
            LiveTranscriptOwnership = result.LiveTranscriptOwnership,
            FinalTranscriptOwnerModelId = result.FinalTranscriptOwnerModelId,
            GapRecoveryModelId = result.GapRecoveryModelId
        };
        if (_coordinator.ResumedMeeting is { } prior) meeting = MeetingContinuation.AppendRecording(prior, meeting);
        meeting = MeetingNotesComposer.ApplyRecordedMeeting(meeting, _library.FindMeeting(meeting.Id));
        SaveMeeting(meeting);
        return meeting;
    }

    private void SaveMeeting(PersistedMeeting meeting) => _library.SaveMeeting(meeting);

    private async Task TidyRecordingAsync(PersistedMeeting saved, PersistedMeeting? prior, bool compress, Task recordingChoiceApplied)
    {
        try
        {
            await recordingChoiceApplied;
            await RemoveJoinedPartsAsync(saved, prior);
            if (compress) await CompressSavedTracksAsync(saved.Id);
        }
        catch (Exception exception) { _log.Error("Saved meeting audio could not be tidied up.", exception); }
    }

    private async Task RemoveJoinedPartsAsync(PersistedMeeting saved, PersistedMeeting? prior)
    {
        var parts = await Task.Run(() => MeetingRecordingCapture.JoinedTracks(saved, prior)
            .Where(track => MeetingRecordingCompression.HoldsAll(track.Joined, track.Parts))
            .SelectMany(track => track.Parts)
            .ToList());
        await DocumentWork.WhenDoneAsync(saved.Id);
        if (Volatile.Read(ref _disposed) != 0 || ActiveMeetingId == saved.Id ||
            _library.FindMeeting(saved.Id) is not { } current || !MeetingRecordingPaths.Of(saved).SameFilesAs(current)) return;
        _library.RemoveRecordingParts(saved.Id, parts);
    }

    private async Task CompressSavedTracksAsync(string meetingId)
    {
        if (Volatile.Read(ref _disposed) != 0 || ActiveMeetingId == meetingId ||
            _library.FindMeeting(meetingId) is not { } before) return;
        var microphone = await Task.Run(() => MeetingRecordingCompression.EncodeM4a(before.MicrophoneAudioPath, _log.Error));
        var system = await Task.Run(() => MeetingRecordingCompression.EncodeM4a(before.SystemAudioPath, _log.Error));
        if (microphone is null && system is null) return;
        await DocumentWork.WhenDoneAsync(meetingId);
        if (Volatile.Read(ref _disposed) != 0 || ActiveMeetingId == meetingId ||
            _library.FindMeeting(meetingId) is not { } current || !MeetingRecordingPaths.Of(before).SameFilesAs(current))
        {
            MeetingRecordingCompression.Delete(microphone, _log.Error);
            MeetingRecordingCompression.Delete(system, _log.Error);
            if (Volatile.Read(ref _disposed) == 0 && _library.FindMeeting(meetingId) is null)
                new CaptureStorageService(_library.Profile.CaptureDirectory).DeleteMeetingAudio(meetingId);
            return;
        }
        SaveMeeting(current with
        {
            MicrophoneAudioPath = microphone ?? current.MicrophoneAudioPath,
            SystemAudioPath = system ?? current.SystemAudioPath
        });
        if (microphone is not null) MeetingRecordingCompression.Delete(before.MicrophoneAudioPath, _log.Error);
        if (system is not null) MeetingRecordingCompression.Delete(before.SystemAudioPath, _log.Error);
        RaiseChanged();
    }

    /// <summary>
    /// Raised on the UI thread when a stopped, recovered or imported meeting has been transcribed
    /// and its notes saved (macOS "Transcription complete" notification). It does not wait for
    /// auto-export or the post-meeting program, which can take minutes.
    /// </summary>
    public event EventHandler<PersistedMeeting>? MeetingCompleted;

    private void RaiseMeetingCompleted(PersistedMeeting meeting)
    {
        // "Transcription complete" is a success notice: a meeting that produced no transcript is
        // marked Failed and gets no notice (macOS raises it only after a successful save too).
        if (meeting.SessionState != MeetingSessionState.Completed) return;
        if (_dispatcher is null) MeetingCompleted?.Invoke(this, meeting);
        else _dispatcher.TryEnqueue(() => MeetingCompleted?.Invoke(this, meeting));
    }

    private async Task<PersistedMeeting> FinalizeMeetingAsync(
        PersistedMeeting meeting,
        MuesliSettings settings,
        NotesRun run,
        CancellationToken cancellationToken)
    {
        // An import waits for its notes, so they are its own stages; notes after a Stop have theirs.
        void Stage(MeetingProcessingStage stage)
        {
            if (run.ReportStages) SetStage(stage);
            else SetNotesStage(stage);
        }

        // The caller saved the transcript already. Notes run after Stop has freed the app, so the
        // meeting page may be open: every save starts from the stored copy, keeping writing typed
        // meanwhile, and a meeting deleted meanwhile is left deleted.
        if (_library.FindMeeting(meeting.Id) is not { } stored)
        {
            _log.Info("Meeting notes skipped: the meeting was deleted before they were written.");
            return meeting;
        }
        meeting = stored;
        var templateName = MeetingSummaryService.NormalizeTemplateName(
            string.IsNullOrWhiteSpace(meeting.TemplateName) ? settings.MeetingSummaryTemplate : meeting.TemplateName);
        if (string.IsNullOrWhiteSpace(meeting.Transcript))
        {
            RaiseMeetingCompleted(meeting);
            return meeting;
        }

        if (settings.EnableLocalCleanup) Stage(MeetingProcessingStage.Cleaning);
        var transcript = await _pipeline.PrepareImportedTranscriptAsync(
            meeting.Transcript,
            settings.EnableLocalCleanup && settings.CleanupSource == "local",
            [],
            cancellationToken,
            removeFillerWords: settings.RemoveFillerWords);
        if (settings.UseVocabularyInMeetings)
        {
            var dictionary = _library.LoadDictionary();
            transcript = await Task.Run(() => MeetingVocabularyMatcher.ApplyToTranscript(transcript, dictionary), cancellationToken);
        }
        if (_library.FindMeeting(meeting.Id) is not { } beforeCleanup) return meeting;
        meeting = beforeCleanup with { Transcript = transcript, WordCount = CountWords(transcript) };
        SaveMeeting(meeting);
        var summarySettings = settings with { MeetingSummaryTemplate = templateName };
        var template = _library.LoadMeetingTemplates().FirstOrDefault(item =>
            string.Equals(item.Name, templateName, StringComparison.OrdinalIgnoreCase));
        if (template is not null) summarySettings = summarySettings with { MeetingSummaryPromptOverride = template.Prompt };

        Stage(MeetingProcessingStage.Titling);
        var generatedTitle = await MeetingSummaryService.CreateTitleAsync(meeting, summarySettings, cancellationToken);
        Stage(MeetingProcessingStage.Summarizing);
        var result = await MeetingSummaryService.CreateSummaryResultAsync(
            meeting.Transcript,
            generatedTitle,
            summarySettings,
            cancellationToken,
            manualNotes: meeting.ManualNotes,
            previousMeetingNotes: _library.Predecessor(meeting.Id) is { } predecessor ? MeetingContinuation.CarriedNotes(predecessor) : null,
            participantNames: MeetingParticipants.Load(_library.Profile.RootDirectory, meeting.Id).Select(person => person.Name));
        // Title/notes generation can take minutes; apply generated fields onto the latest saved copy
        // so a title, notes, or folder edited meanwhile in the detail page are not overwritten.
        if (_library.FindMeeting(meeting.Id) is not { } latest)
        {
            _log.Info("Meeting notes discarded: the meeting was deleted while they were written.");
            return meeting;
        }
        var finalized = MeetingNotesComposer.ApplyRecordingNotes(latest, result, templateName, generatedTitle);
        SaveMeeting(finalized);
        // Ended before the notice, so View Notes opens a page that is no longer waiting.
        EndNotes(run);
        RaiseMeetingCompleted(finalized);
        var automationOptions = PostMeetingAutomationOptions.FromSettings(settings);
        if (finalized.SessionState == MeetingSessionState.Completed &&
            (automationOptions.HookEnabled || automationOptions.AutoExportEnabled || automationOptions.AutoExportPdfEnabled))
        {
            var item = new MeetingItem(finalized.Id, finalized.Title, finalized.CreatedAt, finalized.Transcript,
                finalized.Summary, finalized.SourcePath, finalized.ModelProfile, finalized.DurationMs, finalized.FolderId,
                finalized.WordCount, finalized.TemplateName, finalized.SpeakerAliases, finalized.HealthWarnings,
                finalized.SessionState, finalized.MicrophoneAudioPath, finalized.SystemAudioPath,
                finalized.SystemCaptureMode, finalized.RecoveredFromInterruption,
                ManualNotes: finalized.ManualNotes, TitleIsManual: finalized.TitleIsManual, AutomationResult: finalized.AutomationResult);
            var automation = await new PostMeetingAutomationService().RunAsync(item,
                automationOptions,
                finalized.RecoveredFromInterruption ? PostMeetingCompletionEvent.RecoveryCompleted : PostMeetingCompletionEvent.RecordingCompleted,
                cancellationToken);
            if (_library.FindMeeting(finalized.Id) is not { } afterAutomation) return finalized;
            finalized = afterAutomation with { AutomationResult = automation };
            SaveMeeting(finalized);
        }
        return finalized;
    }

    private static string BuildLiveText(LiveTranscriptSnapshot snapshot)
    {
        var committed = snapshot.CommittedText;
        var partial = string.Join(
            Environment.NewLine,
            new[]
            {
                string.IsNullOrWhiteSpace(snapshot.PartialMicrophone) ? null : $"You: {snapshot.PartialMicrophone}",
                string.IsNullOrWhiteSpace(snapshot.PartialSystem) ? null : $"Others: {snapshot.PartialSystem}"
            }.Where(line => line is not null));
        return string.Join(Environment.NewLine, new[] { committed, partial }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    private static int CountWords(string text) => LibraryMetrics.CountWords(text);

    private async Task RefreshSettingsAsync(CancellationToken cancellationToken)
    {
        _settings = _settingsContext.Load();
        await _transcription.SwitchModelAsync(_settings.FinalMeetingModelId, cancellationToken);
    }

    private async Task<T> RunOperationAsync<T>(Func<Task<T>> operation, bool starting = false)
    {
        ThrowIfDisposed();
        if (Interlocked.CompareExchange(ref _operationBusy, 1, 0) != 0)
            throw new InvalidOperationException("A meeting operation is already in progress.");
        if (starting) Interlocked.Exchange(ref _startingOperation, 1);
        RaiseChanged();
        try { return await operation(); }
        finally
        {
            SetStage(null);
            Interlocked.Exchange(ref _startingOperation, 0);
            Interlocked.Exchange(ref _operationBusy, 0);
            RaiseChanged();
        }
    }

    private void RaiseChanged()
    {
        if (_dispatcher is null) Changed?.Invoke(this, EventArgs.Empty);
        else _dispatcher.TryEnqueue(() => Changed?.Invoke(this, EventArgs.Empty));
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
