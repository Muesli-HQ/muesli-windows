using Muesli.Windows.Services;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Insights;

namespace Muesli.Windows.WinUI.Services;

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
    public event EventHandler? SourceWarningDismissed;

    public MeetingSessionState State => _coordinator.State;

    public bool IsRecording => _coordinator.IsRecording;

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

    public string? ActiveMeetingId { get; private set; }
    public string ActiveTitle => _title;
    public string ManualNotes { get; private set; } = "";
    public bool AreNotesSaved { get; private set; } = true;
    public bool IsSourceMissing { get; private set; }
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

    private void SaveManualNotesCore()
    {
        if (ActiveMeetingId is null) return;
        var meeting = _library.FindMeeting(ActiveMeetingId) ?? new PersistedMeeting
        {
            SchemaVersion = PersistedMeeting.CurrentSchemaVersion,
            Id = ActiveMeetingId, Title = _title, CreatedAt = _startedAt,
            ModelProfile = _settings.FinalMeetingModelId, SessionState = State
        };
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

    public Task StartQuickNoteAsync(CancellationToken cancellationToken = default) =>
        StartMeetingAsync(QuickNoteTitle, null, cancellationToken);

    public Task StartMeetingAsync(string title, int? processId, CancellationToken cancellationToken = default) =>
        RunOperationAsync(async () =>
        {
            if (IsRecording || IsPaused) throw new InvalidOperationException("A meeting is already active.");
            await RefreshSettingsAsync(cancellationToken);
            _title = title;
            await StartCoreAsync(processId, cancellationToken);
            return true;
        }, starting: true);

    public Task ResumeFinishedAsync(string meetingId, CancellationToken cancellationToken = default) => RunOperationAsync(async () =>
    {
        if (IsRecording || IsPaused) throw new InvalidOperationException("Finish the active meeting first.");
        var meeting = _library.FindMeeting(meetingId) ?? throw new InvalidOperationException("The meeting no longer exists.");
        if (!MeetingContinuation.CanContinue(meeting)) throw new InvalidOperationException("Only completed meetings can be resumed.");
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
        _suspendedForPower = false;
        LiveTranscript = "";
        LatestLiveSnapshot = null;
        ManualNotes = "";
        AreNotesSaved = true;
        ActiveMeetingId = null;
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

        var start = await _coordinator.StartAsync(
            microphoneName: _settings.MicrophoneName,
            title: _title,
            retainRecording: MeetingRecordingSavePolicies.RetainsAtStop(MeetingRecordingSavePolicies.Resolve(_settings)),
            targetProcessId: processId,
            cancellationToken: cancellationToken,
            liveConfiguration: liveConfiguration,
            resumedMeeting: resumedMeeting);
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
        RecordedMeetingResult result;
        var savePolicy = MeetingRecordingSavePolicies.Resolve(_settings);
        // macOS asks "Keep meeting audio?" as the recording stops, not after transcription. If the
        // stop fails and the session stays recoverable, this answer is dropped and Finalize asks again.
        var askedAtStop = savePolicy == MeetingRecordingSavePolicies.Prompt && AskToKeepRecordingAsync is { } askNow
            ? askNow(_title)
            : null;
        try
        {
            result = await _coordinator.StopAsync(
                _title,
                MeetingRecordingSavePolicies.RetainsAtStop(savePolicy),
                cancellationToken);
        }
        catch (MeetingSessionRecoverableException)
        {
            FinalizationFailed = true;
            RaiseChanged();
            throw;
        }
        FinalizationFailed = false;
        var prior = _coordinator.ResumedMeeting;
        var persisted = Persist(result);
        var unchangedSpeech = IsResumingFinishedMeeting && string.IsNullOrWhiteSpace(result.Transcript);
        _coordinator.AcknowledgePersisted(result.MeetingId);
        ActiveMeetingId = null;
        IsSourceMissing = false;
        var meeting = await FinalizeWithRecordingChoiceAsync(persisted, prior, savePolicy, askedAtStop, unchangedSpeech, cancellationToken);
        LiveTranscript = "";
        LatestLiveSnapshot = null;
        CaptureStatus = MeetingCaptureStatusFormatter.Describe(_coordinator.CaptureSnapshot);
        RaiseChanged();
        return meeting;
    }

    /// <summary>
    /// Shows macOS's "Keep meeting audio?" question for the named meeting and returns true to keep
    /// the audio. Set by the app; when unset (or the question cannot be shown) the audio is kept.
    /// </summary>
    public Func<string, Task<bool>>? AskToKeepRecordingAsync { get; set; }

    /// <summary>
    /// Makes the notes for a stopped or recovered recording and, under "Ask every time", applies
    /// the "Keep meeting audio?" answer: the one asked at Stop, or for a recovered recording one
    /// asked now. The answer never holds up the notes or the app: it is applied once the notes
    /// are saved or have failed, on every outcome.
    /// </summary>
    private Task<PersistedMeeting> FinalizeWithRecordingChoiceAsync(
        PersistedMeeting persisted,
        PersistedMeeting? prior,
        string savePolicy,
        Task<bool>? askedAtStop,
        bool unchangedSpeech,
        CancellationToken cancellationToken)
    {
        // The question is about this capture's audio only: a resume keeps the earlier recording
        // whatever the answer. It applies whenever audio was captured, even with no speech in it.
        var captureFiles = MeetingRecordingCapture.CaptureFiles(persisted, prior);
        var keepAudio = savePolicy != MeetingRecordingSavePolicies.Prompt || captureFiles.Count == 0
            ? null
            : askedAtStop ?? (AskToKeepRecordingAsync is { } ask ? ask(persisted.Title) : null);
        var finalizing = unchangedSpeech ? Task.FromResult(persisted) : FinalizeMeetingAsync(persisted, cancellationToken);
        if (keepAudio is not null)
        {
            _ = ApplyRecordingChoiceAsync(
                persisted.Id, MeetingRecordingPaths.Of(persisted), MeetingRecordingPaths.Of(prior), captureFiles, keepAudio, finalizing);
        }
        return finalizing;
    }

    private async Task ApplyRecordingChoiceAsync(
        string meetingId,
        MeetingRecordingPaths captured,
        MeetingRecordingPaths earlier,
        IReadOnlyCollection<string> captureFiles,
        Task<bool> keepAudio,
        Task finalizing)
    {
        bool keep;
        try { keep = await keepAudio; }
        catch { keep = true; }
        // The hook may still be handed the files; delete only after notes and automation are done.
        try { await finalizing; }
        catch { /* the notes failed; the answer still stands */ }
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
            _log.Info($"Meeting audio not kept, as answered. files={captureFiles.Count}; failedFiles={failed}; earlierKept={earlier.MicrophonePath is not null || earlier.SystemPath is not null}");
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
            ? await dialogs.ConfirmAsync("Discard only this resumed recording? The original meeting and your written notes will be kept.",
                "Discard resumed recording", "Discard new recording", "Cancel")
            : hasNotes
            ? await dialogs.ChooseAsync("Discard the audio recording? You can keep your written notes as a note-only meeting.",
                "Discard recording", "Keep notes", "Delete draft", "Cancel")
            : await dialogs.ConfirmAsync("Discard this audio recording?", "Discard recording", "Discard", "Cancel");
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
        await _coordinator.CancelAsync();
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

    public async Task SuspendForPowerAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || !IsRecording) return;
        await _coordinator.SuspendAsync();
        _suspendedForPower = true;
        CaptureStatus = MeetingCaptureStatusFormatter.Describe(_coordinator.CaptureSnapshot);
        RaiseChanged();
    }

    public async Task ResumeAfterPowerAsync()
    {
        if (!_suspendedForPower || Volatile.Read(ref _disposed) != 0) return;
        _suspendedForPower = false;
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
        var persisted = Persist(result);
        var unchangedSpeech = IsResumingFinishedMeeting && string.IsNullOrWhiteSpace(result.Transcript);
        _coordinator.AcknowledgePersisted(result.MeetingId);
        // A recovered recording gets the same "Keep meeting audio?" question as a stopped one.
        var meeting = await FinalizeWithRecordingChoiceAsync(
            persisted, recovery.Journal.ResumedMeeting, MeetingRecordingSavePolicies.Resolve(_settings), askedAtStop: null,
            unchangedSpeech, cancellationToken);
        LiveTranscript = "";
        LatestLiveSnapshot = null;
        CaptureStatus = MeetingCaptureStatusFormatter.Describe(_coordinator.CaptureSnapshot);
        RaiseChanged();
        return meeting;
    }

    public Task DiscardRecoveryAsync(RecoverableMeetingSession recovery) => RunOperationAsync(() =>
    {
        if (IsRecording || IsPaused) throw new InvalidOperationException("Finish the active meeting before discarding recovered audio.");
        var id = recovery.Journal.SessionId;
        _coordinator.DiscardRecoverable(id);
        _recoverable = null;
        if (recovery.Journal.ResumedMeeting is null && _library.FindMeeting(id) is { } draft && string.IsNullOrWhiteSpace(draft.Transcript))
        {
            if (string.IsNullOrWhiteSpace(draft.ManualNotes)) _library.DeleteMeeting(id);
            else SaveMeeting(draft with { SessionState = MeetingSessionState.NoteOnly });
        }
        RaiseChanged();
        return Task.FromResult(true);
    });

    public Task<PersistedMeeting> ImportAsync(
        string sourcePath,
        IProgress<TranscriptionProgress>? progress = null,
        CancellationToken cancellationToken = default) => RunOperationAsync(async () =>
        {
            if (IsRecording || IsPaused) throw new InvalidOperationException("Finish the active meeting before importing media.");
            await RefreshSettingsAsync(cancellationToken);
            return await ReportAsync(
                App.Telemetry?.Begin(AnalyticsFeature.Workflow, (AnalyticsField.Feature, AnalyticsValue.Imported)),
                () => ImportCoreAsync(sourcePath, progress, cancellationToken));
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
        CancellationToken cancellationToken = default)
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
            FinalTranscriptOwnerModelId = _transcription.ModelId
        };
        SaveMeeting(meeting);
        meeting = await FinalizeMeetingAsync(meeting, cancellationToken);
        RaiseChanged();
        return meeting;
    }

    public async Task PreserveForShutdownAsync()
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            await _coordinator.PreserveForShutdownAsync();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _coordinator.Dispose();
        _transcription.Dispose();
        _cleanup.Dispose();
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
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(meeting.Transcript))
        {
            SaveMeeting(meeting);
            RaiseMeetingCompleted(meeting);
            return meeting;
        }

        // Persist the raw recognition result before optional cleanup or network-backed notes.
        // Cancellation/failure of either must never discard a completed transcription.
        SaveMeeting(meeting);
        if (_settings.EnableLocalCleanup) SetStage(MeetingProcessingStage.Cleaning);
        var transcript = await _pipeline.PrepareImportedTranscriptAsync(
            meeting.Transcript,
            _settings.EnableLocalCleanup,
            _library.LoadDictionary(),
            cancellationToken,
            removeFillerWords: _settings.RemoveFillerWords);
        meeting = meeting with { Transcript = transcript, WordCount = CountWords(transcript) };
        SaveMeeting(meeting);
        var summarySettings = _settings;
        var template = _library.LoadMeetingTemplates().FirstOrDefault(item =>
            string.Equals(item.Name, summarySettings.MeetingSummaryTemplate, StringComparison.OrdinalIgnoreCase));
        if (template is not null) summarySettings = summarySettings with { MeetingSummaryPromptOverride = template.Prompt };

        SetStage(MeetingProcessingStage.Titling);
        var generatedTitle = await MeetingSummaryService.CreateTitleAsync(meeting, summarySettings, cancellationToken);
        SetStage(MeetingProcessingStage.Summarizing);
        var result = await MeetingSummaryService.CreateSummaryResultAsync(
            meeting.Transcript,
            generatedTitle,
            summarySettings,
            cancellationToken,
            manualNotes: meeting.ManualNotes,
            previousMeetingNotes: _library.Predecessor(meeting.Id) is { } predecessor ? MeetingContinuation.CarriedNotes(predecessor) : null);
        // Title/notes generation can take minutes; apply generated fields onto the latest saved copy
        // so a title, notes, or folder edited meanwhile in the detail page are not overwritten.
        var latest = _library.FindMeeting(meeting.Id) ?? meeting;
        var finalized = MeetingNotesComposer.ApplyResummarization(
            latest,
            result.Summary,
            _settings.MeetingSummaryTemplate,
            generatedTitle);
        SaveMeeting(finalized);
        RaiseMeetingCompleted(finalized);
        var automationOptions = PostMeetingAutomationOptions.FromSettings(_settings);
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
            finalized = (_library.FindMeeting(finalized.Id) ?? finalized) with { AutomationResult = automation };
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
