using System.Diagnostics;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Core.Services;
using Muesli.Windows.Services;
using Windows.Security.Authorization.AppCapabilityAccess;

namespace Muesli.Windows.WinUI.Services;

public sealed class WinUiDictationContext : IDisposable
{
    private readonly WinUiLibraryContext _library;
    private readonly WinUiSettingsContext _settings;
    private readonly IUiDispatcher _dispatcher;
    private readonly AppLogService _log = new();
    private Task<string?>? _appContext;
    private readonly NativeTranscriptionClient _transcription;
    private readonly DictationCoordinator _coordinator;
    private readonly TranscriptionPipelineService _pipeline;
    private readonly NativeTextCleanupService _cleanup;
    private readonly ActiveAppPasteService _paste;
    private readonly GlobalHotkeyService _hotkey = new();
    private readonly DictationHotkeyStateMachine _hotkeyState = new();
    private readonly HoldHintThrottle _holdHint = new();
    private readonly DictationAudioQuieting _quieting;
    private readonly Func<bool> _meetingActive;
    private readonly SelectedModelPreparer _modelPreparer;
    // The local model and language the last settings asked for; null while a hosted provider dictates.
    private string? _wantedModel;
    private CancellationTokenSource? _timerCancellation;
    private CancellationTokenSource? _operationCancellation;
    private IntPtr _pasteTarget;
    /// <summary>MAC-15: per-app formatting rules, snapshotted at recording start for the whole session.</summary>
    private IReadOnlyList<DictationAppFormattingRule> _formattingRules = [];
    private WinUiLiveDictation? _live;
    private TaskCompletionSource? _firstAudio;
    private bool _privateAtStart;
    private bool _voiceNote;
    private string? _captureTraceId;
    private volatile bool _auxiliarySession;
    private volatile bool _delivering;
    private IHostedDictationSession? _hostedSession;
    private volatile DictationTestRoute? _testRoute;
    private volatile bool _testKeyHeld;
    // A press of a switched-off shortcut, heard only because setup's test step keeps the hook on.
    private volatile bool _pressIgnored;
    private CancellationTokenSource? _retranscription;
    private string _retryModelId = "";
    private int _disposed;

    // WPF dispatched every shortcut callback with DispatcherPriority.Send, so shortcut down, up,
    // Escape, other-key and the delay timers could never interleave. Appending to one chain under
    // a lock reproduces that: work starts in the order the hook delivered it and each item
    // completes before the next begins, with no async void and no unobserved task.
    private readonly object _hotkeyChainGate = new();
    // The interactive dictation in progress. Setup tests and Computer Use captures are not reported.
    private AnalyticsAttempt? _analytics;
    private Task _hotkeyChain = Task.CompletedTask;

    public WinUiDictationContext(
        WinUiLibraryContext library,
        WinUiSettingsContext settings,
        IUiDispatcher dispatcher,
        Func<bool>? meetingActive = null)
    {
        _library = library;
        _settings = settings;
        _dispatcher = dispatcher;
        _meetingActive = meetingActive ?? (() => false);
        _quieting = new DictationAudioQuieting(
            new WinUiMediaPlaybackControl(),
            new WindowsSystemOutputMute(),
            (message, exception) => _log.Error(message, exception));
        // Turning the shortcut off in Shortcuts takes effect at once, without re-registering.
        _settings.Changed += OnSettingsChanged;
        var current = settings.Load();
        _transcription = new NativeTranscriptionClient(current.DictationModelId);
        if (!current.PrivateMode)
        {
            DictationTemporaryAudioPolicy.KeepInterruptedRecordings(
                MuesliProfilePaths.Current().CaptureDirectory, library.Recordings.Failed, _transcription.ModelDisplayName, _log.Error);
        }

        _coordinator = new DictationCoordinator(_transcription, canPrepareMicrophone: static () =>
            AppCapability.Create("microphone").CheckAccess() == AppCapabilityAccessStatus.Allowed);
        // Off the stop path: transcription starts at once while media resumes beside it.
        _coordinator.CaptureEnded += () => _ = Task.Run(_quieting.RestoreAsync);
        _coordinator.LevelChanged += OnRecordingLevelChanged;
        _coordinator.CaptureLost += OnCaptureLost;
        _modelPreparer = new SelectedModelPreparer(
            _coordinator.PrepareModelAsync,
            () => _delivering || _coordinator.IsRecording || _coordinator.IsBusy || _coordinator.IsTranscribing || IsTranscribingSavedRecording,
            (modelId, exception) => _log.Error($"The selected dictation model could not be prepared. model={modelId}", exception));
        _modelPreparer.Changed += preparation => ModelPreparationChanged?.Invoke(preparation);
        // The model selected at launch is loaded by PrepareMicrophone, away from start-up.
        _wantedModel = WantedModel(current);
        _cleanup = new NativeTextCleanupService(_log);
        _pipeline = new TranscriptionPipelineService(_cleanup, _log);
        _paste = new ActiveAppPasteService(
            new Win32ClipboardAdapter(),
            new NativeWindowActivationAdapter(),
            new NativeKeyboardInputAdapter());
        _coordinator.RecoveryStore = library.Recordings.Failed;
        Recovery = new DictationRecoveryQueue(
            library.Recordings.Failed,
            RetryWithSelectedModelAsync,
            SaveRecoveredDictation,
            () => _coordinator.ModelDisplayName);
        Recovery.Changed += RaiseChanged;
        library.DictationsClearing += CancelSavedRecordingWork;
        library.HistoryChanged += OnHistoryChanged;
        _ = Task.Run(() => { RefreshRecovery(); DiscardOrphanedRecordings(); });
        Status = "Ready";
    }

    public event EventHandler? Changed;

    /// <summary>The selected dictation model started loading, is warm, or failed. Raised on a background thread.</summary>
    public event Action<ModelPreparation>? ModelPreparationChanged;

    /// <summary>A dictation is starting; anything still watching the previous one should stop.</summary>
    public event Action? DictationStarting;

    /// <summary>
    /// A dictation's text (without the trailing separator) was pasted into this window. Raised on the
    /// UI thread after the paste succeeded, for the dictionary correction monitor. The second value
    /// is the dictionary pass's input (after cleanup and filler removal; empty for hosted text), so a
    /// corrected word can be traced to the rule that produced it.
    /// </summary>
    public event Action<string, string, IntPtr>? DictationPasted;

    /// <summary>
    /// Raised with the live microphone RMS level while a dictation is recording. Marshalled to the UI
    /// thread so the indicator can drive its waveform bars from real capture data.
    /// </summary>
    public event EventHandler<float>? RecordingLevelChanged;

    public bool IsRecording => _coordinator.IsRecording && !_delivering;

    public DictationRecoveryQueue Recovery { get; }

    public DictationAudioArchive Recordings => _library.Recordings.Kept;

    public string? RetranscribingId { get; private set; }

    public bool CanRetranscribe => CanRetryRecovery && !_settings.Load().PrivateMode;

    public IReadOnlyList<TranscriptionModelDefinition> RetranscriptionModels() => TranscriptionModelCatalog.Models
        .Where(model => TranscriptionModelCatalog.IsSupportedOnThisPc(model) && TranscriptionModelReadiness.IsVerified(model))
        .ToList();

    public async Task RetranscribeAsync(string dictationId, string modelId)
    {
        if (!CanRetranscribe) throw new InvalidOperationException("Finish the current dictation or meeting, then try again.");
        var recording = Recordings.Find(dictationId) ?? throw new DictationRecoveryException(DictationRecoveryFailure.InvalidRecording);
        var before = FindDictation(dictationId);
        var cancellation = new CancellationTokenSource();
        _retranscription = cancellation;
        RetranscribingId = dictationId;
        RaiseChanged();
        try
        {
            var text = await TranscribeSavedRecordingAsync(recording, modelId, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (text.Length == 0) throw new DictationRecoveryException(DictationRecoveryFailure.EmptyTranscript);
            var current = FindDictation(dictationId);
            if (current.Text != before.Text)
                throw new InvalidOperationException("The transcript has changed, so it was not replaced.");
            _library.UpdateDictation(current with { Text = text, ModelProfile = modelId });
        }
        finally
        {
            _retranscription = null;
            RetranscribingId = null;
            RaiseChanged();
        }
    }

    public void CancelRetranscription() => _retranscription?.Cancel();

    public void DiscardFailedDictation(Guid id)
    {
        Recovery.Discard(id);
        _library.Recordings.DiscardLatestCopy();
    }

    private void CancelSavedRecordingWork()
    {
        Recovery.CancelRetry();
        CancelRetranscription();
    }

    private void OnHistoryChanged()
    {
        if (Recovery.Items.Count > 0) RefreshRecovery();
    }

    private PersistedDictation FindDictation(string id) =>
        _library.History.LoadDictations().FirstOrDefault(dictation => dictation.Id == id)
        ?? throw new InvalidOperationException("That dictation was removed.");

    private void DiscardOrphanedRecordings()
    {
        try
        {
            if (Recordings.KeptIds().Count == 0) return;
            var removed = Recordings.DiscardOrphans(_library.History.LoadDictations());
            if (removed > 0) _log.Info($"Removed {removed} dictation recordings whose dictation was deleted.");
        }
        catch (Exception exception)
        {
            _log.Error("Dictation recordings could not be checked against History.", exception);
        }
    }

    private void KeepLongRecording(MuesliSettings settings, string dictationId, CapturedAudio audio)
    {
        if (!DictationAudioArchive.ShouldKeep(settings, audio.HeldMs)) return;
        try { Recordings.Keep(dictationId, audio.TranscriptionPath); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DictationRecoveryException)
        {
            _log.Error("The long dictation's recording could not be kept.", exception);
        }
    }

    private void DiscardRecording(string dictationId)
    {
        try { Recordings.Discard(dictationId); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _log.Error("The dictation's recording could not be removed.", exception);
        }
    }

    private bool IsTranscribingSavedRecording => RetranscribingId is not null || Recovery?.RetryingId is not null;

    public bool CanRetryRecovery =>
        !_coordinator.IsRecording && !IsBusy && !IsTranscribing && !IsTranscribingSavedRecording &&
        App.Meetings is not { IsRecording: true } and not { IsStarting: true };

    public async Task<DictationRetryResult> RetryFailedDictationAsync(Guid id)
    {
        if (!CanRetryRecovery)
            return new DictationRetryResult(DictationRetryOutcome.Refused, "Finish the current dictation or meeting, then retry this recording.");
        if (_settings.Load().PrivateMode)
            return new DictationRetryResult(DictationRetryOutcome.Refused, "Turn off privacy mode, then retry this recording. A recovered dictation is saved in Dictations.");
        _log.Info("Failed dictation retry started.");
        var result = await Recovery.RetryAsync(id);
        _log.Info($"Failed dictation retry finished. outcome={result.Outcome}");
        return result;
    }

    private void RefreshRecovery()
    {
        try { Recovery.Refresh(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _log.Error("The saved recordings of failed dictations could not be listed.", exception);
        }
    }

    private Task<string> RetryWithSelectedModelAsync(string wavPath, CancellationToken cancellationToken)
    {
        _retryModelId = _settings.Load().DictationModelId;
        return TranscribeSavedRecordingAsync(wavPath, _retryModelId, cancellationToken);
    }

    private async Task<string> TranscribeSavedRecordingAsync(string wavPath, string modelId, CancellationToken cancellationToken)
    {
        var settings = _settings.Load();
        string recognized;
        try
        {
            await _coordinator.SwitchModelAsync(modelId, cancellationToken);
            if (!_coordinator.IsModelReady)
                throw new InvalidOperationException($"Download {_coordinator.ModelDisplayName} in Models, then retry this recording.");
            var result = await _transcription.TranscribeFileAsync("Dictation", wavPath, null, cancellationToken, timeWords: false);
            recognized = TranscriptionEngineArtifactsFilter.Apply(result.Text ?? "");
        }
        finally
        {
            var selected = _settings.Load().DictationModelId;
            if (modelId != selected) await _coordinator.SwitchModelAsync(selected, CancellationToken.None);
        }

        return string.IsNullOrWhiteSpace(recognized)
            ? ""
            : (await PrepareLocalTextAsync(recognized, settings, null, () => { }, cancellationToken)).Text;
    }

    private void SaveRecoveredDictation(FailedDictation record, string text)
    {
        _library.History.AppendDictation(new PersistedDictation(
            record.HistoryId,
            record.StartedAt.LocalDateTime,
            text,
            (int)Math.Round(record.DurationSeconds * 1000),
            _retryModelId));
    }

    private async Task<PreparedDictationText> PrepareLocalTextAsync(
        string recognized,
        MuesliSettings settings,
        Task<string?>? appContext,
        Action onHostedCleanup,
        CancellationToken cancellationToken)
    {
        var hostedCleanup = settings.EnableLocalCleanup && MeetingSummaryService.IsHostedProvider(settings.CleanupSource);
        if (hostedCleanup)
        {
            onHostedCleanup();
            recognized = await HostedTranscriptCleanup.CleanAsync(
                recognized,
                appContext is null ? null : await appContext,
                (system, user, token) => MeetingSummaryService.CompleteAsync(settings.CleanupSource, system, user, settings, null, token),
                (message, exception) => _log.Error(message, exception),
                cancellationToken,
                CleanupPrompts.Resolve(settings.ActiveCleanupPromptId, settings.CustomCleanupPrompts).Prompt);
        }

        return await _pipeline.PrepareDictationTextWithInputAsync(
            recognized,
            settings.EnableLocalCleanup && !hostedCleanup,
            settings.RemoveFillerWords,
            LoadDictionaryOrNone());
    }

    private IReadOnlyList<DictionaryEntryRecord> LoadDictionaryOrNone()
    {
        try
        {
            return _library.LoadDictionary();
        }
        catch (Exception exception)
        {
            _log.Error("The dictionary could not be read; the dictation keeps the recognized words.", exception);
            return [];
        }
    }

    private Func<string, bool, string> AppendedTextPreparation(bool removeFillerWords)
    {
        var dictionary = new Lazy<Func<string, string>>(() => DictionaryCorrectionService.Prepare(LoadDictionaryOrNone()));
        return (text, startsSentence) =>
            dictionary.Value(removeFillerWords ? FillerWordFilter.Apply(text, startsSentence) : text);
    }

    /// <summary>
    /// macOS DictationContextCapture.capture: Accessibility text, plus OCR of the target window when
    /// on. macOS skips OCR while a meeting records, and so does this.
    /// </summary>
    private Task<string?> ReadAppContextAsync(IntPtr window, bool includeOcr) => Task.Run(async () =>
    {
        string? context = null;
        try { context = FocusedTextSelection.ReadAppContext(window); } catch (Exception) { }
        if (!includeOcr) return context;
        try { return ScreenOcr.Append(context, await ScreenOcr.ReadWindowAsync(window)); }
        catch (Exception exception)
        {
            _log.Error("Dictation screen OCR failed; continuing without it.", exception);
            return context;
        }
    });
    public bool IsBusy => _coordinator.IsBusy || _coordinator.IsTranscribing;
    // From key release until the text is delivered. The coordinator only reports recognition
    // itself and raises no event when it starts, which left the pill idle while the user waited.
    public bool IsTranscribing => _delivering || _coordinator.IsTranscribing;
    public bool IsHotkeyRegistered { get; private set; }
    public string Status { get; private set; }

    public void RegisterHotkey()
    {
        ThrowIfDisposed();
        try
        {
            _hotkey.Register(
                _settings.Load().Hotkey,
                () =>
                {
                    // Only the setup test step takes the shortcut; everywhere else it dictates.
                    // The choice is made here, on press, so the release always goes to the same
                    // owner even if the step changes while the key is held.
                    if (_testRoute is { } route && route.CanStart())
                    {
                        _testKeyHeld = true;
                        EnqueueHotkeyWork(() => StartTestAsync(route), "test-down");
                    }
                    // Setup keeps the hook listening for its test step even with the shortcut
                    // switched off; on every other step a switched-off shortcut never dictates.
                    else if (!_settings.Load().EnablePushToTalk) _pressIgnored = true;
                    else EnqueueHotkeyWork(() =>
                    {
                        var current = _settings.Load();
                        return ExecuteActionAsync(_hotkeyState.KeyDown(
                            current.EnableDoubleTapDictation, DictationRecordingModes.IsToggleActive(current)));
                    }, "down");
                },
                () =>
                {
                    if (_testKeyHeld && _testRoute is { } route)
                    {
                        _testKeyHeld = false;
                        EnqueueHotkeyWork(() => StopTestAsync(route), "test-up");
                    }
                    else if (_pressIgnored) _pressIgnored = false;
                    else EnqueueHotkeyWork(() => ExecuteActionAsync(
                        _hotkeyState.KeyUp(_settings.Load().EnableDoubleTapDictation)), "up");
                },
                // WPF's cancellation predicate. Escape must reach a dictation that is merely armed
                // or preparing, one that is transcribing, and one whose operation token is still
                // live — not only an actively recording one.
                () => DictationCancellationPolicy.CanCancel(
                    _hotkeyState.IsLive,
                    _coordinator.IsRecording,
                    _coordinator.IsTranscribing,
                    _coordinator.IsBusy,
                    _operationCancellation is not null),
                () =>
                {
                    // StopAsync can spend seconds in inference. Signal its token before the
                    // serialized shortcut chain reaches the rest of cancellation cleanup. Cancel()
                    // runs token callbacks inline, so it must not run on the keyboard-hook thread.
                    _ = Task.Run(RequestCancellation);
                    EnqueueHotkeyWork(CancelCoreAsync, "escape");
                    if (_testKeyHeld && _testRoute is { } route)
                    {
                        _testKeyHeld = false;
                        Post(() => route.Failed("Test cancelled. Hold the shortcut to try again."));
                    }
                },
                () =>
                {
                    if (_testKeyHeld && _testRoute is { } route)
                    {
                        // A combination is typing, not a test: drop it as hold-to-talk would.
                        _testKeyHeld = false;
                        EnqueueHotkeyWork(CancelCoreAsync, "test-other-key");
                        Post(() => route.Failed("Another key was pressed. Hold only the shortcut to test."));
                    }
                    else if (_pressIgnored) _pressIgnored = false;
                    else EnqueueHotkeyWork(() => ExecuteActionAsync(_hotkeyState.OtherKeyWhileArmed()), "other-key");
                });
            IsHotkeyRegistered = true;
            ApplyGestureEnabled(_settings.Load());
            PrepareMicrophone();
            Status = $"Ready · {_settings.Load().Hotkey}";
            _log.Info($"Dictation shortcut registered. gesture={_settings.Load().Hotkey}");
            if (_settings.Load().EnableBufferedLiveDictation && WhisperCppPreviewDecoder.Supports(_transcription.SelectedModel))
                WhisperCppPreviewDecoder.WarmUp(message => _log.Info($"Live dictation {message}."));
        }
        catch (Exception exception)
        {
            IsHotkeyRegistered = false;
            Status = $"Shortcut unavailable: {exception.Message}";
            _log.Error("WinUI dictation hotkey registration failed.", exception);
        }
        RaiseChanged();
    }

    /// <summary>
    /// Pre-initializes the microphone for low-latency starts, but only after onboarding has
    /// explained capture. Before that the microphone opens strictly on demand.
    /// </summary>
    public void PrepareMicrophone()
    {
        var settings = _settings.Load();
        if (settings.OnboardingCompleted) _coordinator.PrepareMicrophone(settings.MicrophoneName);
    }

    public IReadOnlyList<string> ListMicrophones() => _coordinator.ListMicrophones();

    // Dashboard, tray and pill actions join the same serialized chain as the shortcut, so a stop
    // from one surface can never overlap a stop from another and clear its paste target.
    public Task StartFromDashboardAsync() => RunSerializedAsync(() => StartAsync(shouldPasteToActiveApp: false), "dashboard-start");

    public Task StopFromDashboardAsync() => RunSerializedAsync(StopAsync, "dashboard-stop");

    /// <summary>Stops the active dictation and transcribes it (the indicator's "stop" action).</summary>
    public Task StopRecordingAsync() => RunSerializedAsync(StopAsync, "indicator-stop");

    /// <summary>
    /// True while an auxiliary (setup test or Computer Use) capture owns the microphone. Its owner
    /// stops it without persisting; the normal stop path must never save or paste it.
    /// </summary>
    public bool IsAuxiliarySession => _auxiliarySession;

    public async Task StartAuxiliaryAsync(string? microphoneName = null)
    {
        ThrowIfDisposed();
        if (IsRecording || IsBusy || IsTranscribing) return;
        Status = "Listening";
        RaiseChanged();
        _auxiliarySession = true;
        await _coordinator.StartAsync(microphoneName ?? _coordinator.PickPreferredMicrophone(), DictationSessionKind.Auxiliary);
        if (!_coordinator.IsRecording) _auxiliarySession = false;
        Status = _coordinator.IsRecording ? "Listening" : "Ready";
        RaiseChanged();
    }

    /// <param name="reportResult">False when the caller reports the outcome itself (Computer Use):
    /// a leftover "Local test captured" would otherwise read as a dictation result on the pill
    /// and hide the run's own message.</param>
    public async Task<string> StopWithoutPersistingAsync(CancellationToken cancellationToken = default, bool reportResult = true)
    {
        ThrowIfDisposed();
        if (!_coordinator.IsRecording) return "";
        Status = "Transcribing locally…";
        RaiseChanged();
        try
        {
            var result = await _coordinator.StopForOnboardingTestAsync(cancellationToken);
            var text = result.Text?.Trim() ?? "";
            Status = !reportResult ? "Ready" : string.IsNullOrWhiteSpace(text) ? "No speech detected" : "Local test captured";
            RaiseChanged();
            return text;
        }
        finally
        {
            _auxiliarySession = false;
        }
    }

    /// <summary>
    /// macOS dictationTestCallback: while setup's test step is open, the real shortcut records a
    /// test instead of a dictation. Hold to record, release to transcribe; nothing is saved or
    /// pasted. Callbacks run on the UI thread. Pass null to give the shortcut back to dictation.
    /// </summary>
    public void RouteHotkeyToTest(DictationTestRoute? route)
    {
        _testRoute = route;
        ApplyGestureEnabled(_settings.Load());
    }

    /// <summary>
    /// The shortcut is listened for while push to talk is on, and always while setup's test step
    /// owns it. Turned off, its keys pass through to other apps; Escape still cancels.
    /// </summary>
    private void ApplyGestureEnabled(MuesliSettings settings)
    {
        var enabled = settings.EnablePushToTalk || _testRoute is not null;
        if (_hotkey.GestureEnabled == enabled) return;
        _hotkey.GestureEnabled = enabled;
        _log.Info($"Dictation shortcut {(enabled ? "enabled" : "disabled")}.");
        // One rule: switching the shortcut off finishes whatever the shortcut started, because no
        // further press or release will reach it. A recording (held, hands-free or toggled) is
        // stopped and pasted as its own stop would; a press still in its activation delay is
        // dropped. A dictation started from the dashboard or the tray is not the shortcut's.
        if (!enabled) EnqueueHotkeyWork(async () =>
        {
            if (_hotkeyState.State == DictationHotkeyState.Idle || _auxiliarySession)
            {
                if (!_coordinator.IsRecording && !_coordinator.IsBusy) ResetHotkeyDictationState();
            }
            else if (_hotkeyState.IsArmed)
            {
                if (_coordinator.IsRecording) await CancelCoreAsync();
                else if (!_coordinator.IsBusy) ResetHotkeyDictationState();
            }
            else if (_coordinator.IsRecording) await StopAsync();
            else if (!_coordinator.IsBusy) ResetHotkeyDictationState();
        }, "shortcut-disabled");
        RaiseChanged();
    }

    private void OnSettingsChanged(object? sender, MuesliSettings settings)
    {
        ApplyGestureEnabled(settings);
        // Every page that can change the model saves settings, so this covers all of them.
        var wanted = WantedModel(settings);
        if (Interlocked.Exchange(ref _wantedModel, wanted) != wanted && wanted is not null)
        {
            PrepareSelectedModel(settings);
        }
    }

    /// <summary>The selected model may have finished downloading, for the first time or again; warm it then.</summary>
    public void OnModelFilesChanged(string modelId)
    {
        var settings = _settings.Load();
        if (Volatile.Read(ref _disposed) == 0 &&
            modelId.Equals(settings.DictationModelId, StringComparison.OrdinalIgnoreCase) &&
            WantedModel(settings) is not null)
        {
            _modelPreparer.FilesChanged(
                settings.DictationModelId,
                TranscriptionModelReadiness.IsVerified(TranscriptionModelCatalog.Get(settings.DictationModelId)));
        }
    }

    private void PrepareSelectedModel(MuesliSettings settings)
    {
        // A model that is not downloaded yet is warmed by OnModelFilesChanged once it is.
        if (Volatile.Read(ref _disposed) == 0 &&
            TranscriptionModelReadiness.IsVerified(TranscriptionModelCatalog.Get(settings.DictationModelId)))
        {
            _modelPreparer.Request(settings.DictationModelId);
        }
    }

    private static string? WantedModel(MuesliSettings settings) =>
        DictationProviders.Normalize(settings.DictationProvider) == DictationProviders.Local
            ? $"{settings.DictationModelId}|{TranscriptionLanguageSelection.Resolve(TranscriptionModelCatalog.Get(settings.DictationModelId))}"
            : null;

    /// <summary>
    /// Lets every key reach the app while a window records a new shortcut, so pressing the current
    /// one records it instead of starting a dictation (Handy suspends its shortcuts the same way).
    /// </summary>
    public void PauseHotkey(bool paused)
    {
        _hotkey.Paused = paused;
        if (!paused) _testKeyHeld = false;
    }

    private async Task StartTestAsync(DictationTestRoute route)
    {
        if (!route.CanStart() || IsRecording || IsBusy) return;
        try
        {
            var current = _settings.Load();
            if (!string.Equals(_coordinator.ModelId, current.DictationModelId, StringComparison.OrdinalIgnoreCase))
            {
                await _coordinator.SwitchModelAsync(current.DictationModelId);
            }
            if (!_coordinator.IsModelReady)
            {
                Post(() => route.Failed($"{_coordinator.ModelDisplayName} is still downloading. The test starts once it is ready."));
                return;
            }

            await StartAuxiliaryAsync(route.Microphone());
            if (IsRecording) Post(route.Listening);
        }
        catch (Exception exception)
        {
            _auxiliarySession = false;
            var message = MicrophoneAccessDiagnostics.DescribeFailure(exception);
            _log.Error("Setup dictation test could not start.", exception);
            Post(() => route.Failed(message));
        }
    }

    private async Task StopTestAsync(DictationTestRoute route)
    {
        if (!_auxiliarySession || !IsRecording) return;
        // Owning the operation token is what lets Escape reach a test that is still transcribing:
        // the hook's cancel predicate sees a live operation, and RequestCancellation cancels it
        // straight away instead of waiting behind this work on the serialized chain.
        var cancellation = new CancellationTokenSource();
        _operationCancellation = cancellation;
        try
        {
            var text = await StopWithoutPersistingAsync(cancellation.Token);
            Post(() => route.Captured(text));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Post(() => route.Failed("Test cancelled. Hold the shortcut to try again."));
        }
        catch (Exception exception)
        {
            _log.Error("Setup dictation test could not transcribe.", exception);
            Post(() => route.Failed(exception.Message));
        }
        finally
        {
            // A token left behind would keep the cancel predicate true and swallow every Escape.
            if (ReferenceEquals(_operationCancellation, cancellation)) _operationCancellation = null;
            cancellation.Dispose();
        }
    }

    private void Post(Action callback) => _dispatcher.TryEnqueue(callback);

    /// <summary>
    /// A meeting that starts while a dictation is running records system audio on purpose:
    /// unpause and unmute at once and stay silent, instead of waiting for the dictation to end.
    /// </summary>
    public void OnMeetingStarted()
    {
        _coordinator.SoundFeedback.Enabled = false;
        _ = Task.Run(_quieting.RestoreAsync);
    }

    public Task CancelAsync()
    {
        RequestCancellation();
        return RunSerializedAsync(CancelCoreAsync, "cancel");
    }

    private async Task CancelCoreAsync()
    {
        _auxiliarySession = false;
        StopTimers();
        RequestCancellation();
        ReleaseHostedSession();
        EndStartWatch();
        await _coordinator.CancelAsync();
        await _quieting.RestoreAsync();
        _ = _analytics?.Finish(AnalyticsOutcome.Cancelled);
        _analytics = null;
        _hotkeyState.Reset();
        Interlocked.Exchange(ref _live, null)?.Cancel();
        _pasteTarget = IntPtr.Zero;
        Status = "Dictation cancelled";
        _log.Info($"Dictation cancelled. trace={_captureTraceId ?? "not-started"}");
        RaiseChanged();
    }

    private void RequestCancellation()
    {
        try
        {
            _operationCancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // A completed operation can replace its token while the hook callback arrives.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _settings.Changed -= OnSettingsChanged;
        _library.DictationsClearing -= CancelSavedRecordingWork;
        _library.HistoryChanged -= OnHistoryChanged;
        CancelSavedRecordingWork();
        _modelPreparer.Dispose();
        StopTimers();
        // Quitting mid-dictation must not leave the user's speakers muted or their music paused.
        try { Task.Run(_quieting.RestoreAsync).Wait(TimeSpan.FromSeconds(2)); }
        catch (Exception exception) { _log.Error("Could not restore audio while closing.", exception); }
        _operationCancellation?.Cancel();
        // Closes the provider's socket or request first; the coordinator waits for an in-flight
        // transcription when it is disposed, and would otherwise wait out the provider's timeout.
        ReleaseHostedSession();
        _hotkey.Dispose();
        _coordinator.LevelChanged -= OnRecordingLevelChanged;
        _coordinator.CaptureLost -= OnCaptureLost;
        _coordinator.Dispose();
        _cleanup.Dispose();
        _operationCancellation?.Dispose();
    }

    /// <summary>
    /// Appends hotkey work to the single serialized chain. Order of arrival is preserved and each
    /// item runs to completion before the next starts, so a key-up can never overtake the delay
    /// timer that is still deciding whether to start recording.
    /// </summary>
    private void EnqueueHotkeyWork(Func<Task> work, string signal = "timer")
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        lock (_hotkeyChainGate)
        {
            var previous = _hotkeyChain;
            var receivedAt = Stopwatch.GetTimestamp();
            // An async method runs inline until its first incomplete await. In particular,
            // settings I/O and microphone setup must never execute inside the keyboard hook.
            _hotkeyChain = Task.Run(() => RunChainedAsync(previous, work, signal, receivedAt));
        }
    }

    /// <summary>Runs work on the serialized chain and completes when that work does.</summary>
    private Task RunSerializedAsync(Func<Task> work, string signal)
    {
        if (Volatile.Read(ref _disposed) != 0) return Task.CompletedTask;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EnqueueHotkeyWork(async () =>
        {
            try
            {
                await work().ConfigureAwait(false);
                done.TrySetResult();
            }
            catch (Exception exception)
            {
                done.TrySetException(exception);
            }
        }, signal);
        return done.Task;
    }

    private async Task RunChainedAsync(Task previous, Func<Task> work, string signal, long receivedAt)
    {
        if (signal != "timer")
            _log.Info($"Dictation shortcut received. signal={signal}; recording={IsRecording}; busy={IsBusy}");
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch
        {
            // The previous link already reported itself; never break the chain.
        }

        if (Volatile.Read(ref _disposed) != 0) return;

        try
        {
            var queuedMs = Stopwatch.GetElapsedTime(receivedAt).TotalMilliseconds;
            if (queuedMs >= 1000)
                _log.Info($"Dictation shortcut delayed. signal={signal}; queuedMs={queuedMs:F0}");
            await work().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Status = $"Dictation failed. {DictationFailureText.Reason(exception, _coordinator.ModelDisplayName)}";
            _log.Error("WinUI dictation hotkey action failed.", exception);
            DiagnosticIncidentPrompts.Record(DiagnosticIncident.DictationTranscriptionFailed, "standard_dictation_transcribe", _coordinator.ModelId, exception);
            ResetHotkeyDictationState();
            RaiseChanged();
        }
    }

    /// <summary>
    /// WPF's <c>ResetHotkeyDictationState</c>: stop every delay timer and return the state machine
    /// to idle so the next shortcut press is accepted without restarting Muesli.
    /// </summary>
    private void ResetHotkeyDictationState()
    {
        StopTimers();
        _hotkeyState.Reset();
    }

    private bool CanShowHoldHint =>
        !_coordinator.IsRecording && !IsBusy && !IsTranscribing && Recovery.RetryingId is null &&
        App.Meetings is not { IsRecording: true } and not { IsStarting: true } and not { IsBusy: true } &&
        App.Quill?.IsRunning != true && App.ComputerUse is not { IsRunning: true } and not { IsListening: true };

    private async Task ExecuteActionAsync(DictationHotkeyAction action)
    {
        switch (action)
        {
            case DictationHotkeyAction.Arm:
                // WPF parity: arming only starts the delay timers. The pill must stay idle until
                // the prepare delay actually elapses, so a quick tap never flashes "preparing".
                StopTimers();
                Status = "Ready";
                RaiseChanged();
                StartTimers();
                // The key is down: initialize the device now, in parallel with the hold threshold.
                _coordinator.PrimeMicrophone(
                    _settings.Load().MicrophoneName ?? _coordinator.PickPreferredMicrophone());
                break;

            case DictationHotkeyAction.ShowPreparing:
                Status = "Preparing microphone…";
                RaiseChanged();
                break;

            case DictationHotkeyAction.StartRecording:
                StopTimers();
                await StartAsync(shouldPasteToActiveApp: true);
                if (!_coordinator.IsRecording) ReleaseAfterFailedStart();
                break;

            case DictationHotkeyAction.EnterHandsFree:
                // Hands-free is a distinct mode: it keeps recording after the shortcut is
                // released, and the next shortcut action stops it.
                StopTimers();
                Status = "Hands-free dictation active";
                RaiseChanged();
                await StartAsync(shouldPasteToActiveApp: true, handsFree: true);
                if (!_coordinator.IsRecording) ReleaseAfterFailedStart();
                break;

            case DictationHotkeyAction.StartToggleRecording:
                // macOS "Press to toggle": recording starts on the press, with no activation delay,
                // and runs until the next press. Like hands-free it can be long, so it decodes during
                // capture.
                StopTimers();
                await StartAsync(shouldPasteToActiveApp: true, decodeDuringCapture: true);
                if (!_coordinator.IsRecording) ReleaseAfterFailedStart();
                break;

            case DictationHotkeyAction.StopRecording:
                StopTimers();
                await StopAsync();
                break;

            case DictationHotkeyAction.Cancel:
                var quickTap = _hotkeyState.EndedAsQuickTap;
                StopTimers();
                await CancelCoreAsync();
                if (quickTap && CanShowHoldHint && _holdHint.TryShow())
                {
                    Status = DictationFeedback.HoldHint(_settings.Load().Hotkey);
                    RaiseChanged();
                }
                break;

            case DictationHotkeyAction.StartDoubleTapTimer:
                StopTimers();
                StartDoubleTapTimer();
                break;
        }
    }

    /// <summary>
    /// WPF's recovery when the microphone never opened: drop every timer, reset the state machine,
    /// clear the paste target and the operation token, and release the live indicator so the pill
    /// leaves its recording state instead of hanging there until the app restarts.
    /// </summary>
    private void ReleaseAfterFailedStart()
    {
        ResetHotkeyDictationState();
        Interlocked.Exchange(ref _live, null)?.Cancel();
        _pasteTarget = IntPtr.Zero;
        _operationCancellation?.Dispose();
        _operationCancellation = null;
        RaiseChanged();
    }

    // Push-to-talk is transcribed in one pass after release. Hands-free, which has no bound on its
    // length, decodes while capture is still running (or streams live into the target app); so does
    // any dictation the coordinator starts with little memory free (DictationMemoryPolicy).
    private async Task StartAsync(bool shouldPasteToActiveApp, bool handsFree = false, bool decodeDuringCapture = false)
    {
        if (IsRecording || IsBusy)
        {
            _log.Info($"Dictation start ignored. recording={IsRecording}; busy={IsBusy}; transcribing={IsTranscribing}");
            return;
        }
        CancelSavedRecordingWork();
        _captureTraceId = Guid.NewGuid().ToString("N")[..12];
        _log.Info($"Dictation start requested. trace={_captureTraceId}; source={(shouldPasteToActiveApp ? "shortcut" : "dashboard")}");
        DictationStarting?.Invoke();
        var current = _settings.Load();
        if (!string.Equals(_coordinator.ModelId, current.DictationModelId, StringComparison.OrdinalIgnoreCase))
        {
            Status = "Switching transcription model…";
            RaiseChanged();
            await _coordinator.SwitchModelAsync(current.DictationModelId);
        }

        // A hosted provider is only ever used because the user chose it in Settings. A missing key or
        // model is reported here, before the microphone opens, not after they have spoken.
        var provider = DictationProviders.Normalize(current.DictationProvider);
        if (HostedDictationSessions.BlockingMessage(current) is { } blocked)
        {
            Status = blocked;
            _log.Info($"Dictation start blocked. trace={_captureTraceId}; provider={provider}; reason=hosted-not-configured");
            RaiseChanged();
            return;
        }

        // Fail closed before opening the microphone (macOS blocks at the hotkey press): speaking into
        // a session that cannot produce text throws the user's words away.
        if (provider == DictationProviders.Local && !_coordinator.IsModelReady)
        {
            Status = $"Download {_coordinator.ModelDisplayName} in Models to dictate";
            _log.Info($"Dictation start blocked. trace={_captureTraceId}; model={_coordinator.ModelId}; reason=model-not-ready");
            RaiseChanged();
            return;
        }

        // Capture the paste target before any indicator work: the floating pill must never become
        // the foreground window that the transcript is pasted into.
        // In voice notes mode the shortcut saves to Dictations and pastes nowhere, as macOS does.
        _voiceNote = shouldPasteToActiveApp && DictationOutputModes.IsVoiceNote(current);
        _pasteTarget = shouldPasteToActiveApp && !_voiceNote ? _paste.CaptureForegroundWindow() : IntPtr.Zero;
        // Read while the target app still has focus; only hosted cleanup with app context uses it.
        _appContext = _pasteTarget != IntPtr.Zero && current.EnableLocalCleanup && current.EnableAppContext &&
            MeetingSummaryService.IsHostedProvider(current.CleanupSource)
            ? ReadAppContextAsync(_pasteTarget, current.EnableDictationOcrContext && App.Meetings?.IsRecording != true)
            : null;
        _formattingRules = DictationAppFormattingRule.ActiveRules(current.DictationAppFormattingRules);
        // MAC-25 (macOS): warm local cleanup while the user speaks, so the first result isn't delayed by model load.
        if (current.EnableLocalCleanup && !MeetingSummaryService.IsHostedProvider(current.CleanupSource)) _cleanup.WarmInBackground();
        // macOS shouldBufferStreaming: live insertion can't be reformatted later, so an app with a rule waits for the stop.
        var formatsStartApp = _pasteTarget != IntPtr.Zero && _formattingRules.Count > 0 &&
            DictationAppFormattingRule.ShouldBufferStreaming(WindowAppResolver.Resolve(_pasteTarget)?.Id, _formattingRules);
        // As on macOS, a meeting's recording never picks up Muesli's own dictation sounds.
        var meetingActive = _meetingActive();
        _coordinator.SoundFeedback.Enabled = current.SoundEnabled && !meetingActive;
        // macOS captures the privacy state when a dictation begins; turning privacy mode off
        // mid-dictation does not make this one saveable.
        _privateAtStart = current.PrivateMode;
        Status = "Preparing microphone…";
        RaiseChanged();
        var firstAudio = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EndStartWatch();
        _firstAudio = firstAudio;
        _ = DictationCaptureHealth.WatchStartAsync(
            firstAudio.Task,
            () => ReportSlowMicrophone(firstAudio),
            () => ReplaceStatus(DictationCaptureHealth.StillConnecting, ListeningStatus(provider, current)));
        // macOS beginBufferedDictationIfNeeded: only hands-free local dictation into another app opts in.
        var trace = _captureTraceId;
        var live = handsFree && provider == DictationProviders.Local && current.EnableBufferedLiveDictation && _pasteTarget != IntPtr.Zero && !formatsStartApp &&
            BufferedLiveDictationSupport.Supports(_transcription.SelectedModel.Kind)
            ? new WinUiLiveDictation(
                status => { Status = status; RaiseChanged(); },
                message => _log.Info($"Live dictation {message}. trace={trace}"),
                _transcription,
                AppendedTextPreparation(current.RemoveFillerWords))
            : null;
        _live = live;
        try
        {
            ReleaseHostedSession();
            if (live is null && HostedDictationSessions.Create(current) is { } hosted)
            {
                _hostedSession = hosted;
                _coordinator.AttachHostedSession(hosted);
            }

            await _coordinator.StartAsync(
                current.MicrophoneName ?? _coordinator.PickPreferredMicrophone(),
                DictationSessionKind.Interactive,
                // A hosted provider transcribes this dictation, so nothing is decoded locally meanwhile.
                (handsFree || decodeDuringCapture) && _hostedSession is null,
                live is null ? null : live.Audio.Append);
        }
        catch (Exception exception)
        {
            // A denied microphone is not a broken shortcut; say which it is and how to fix it.
            Status = MicrophoneAccessDiagnostics.DescribeFailure(exception);
            if (MicrophoneAccessDiagnostics.IsAccessDenied(exception))
            {
                _log.Error(
                    "Dictation microphone access was denied by Windows. Grant it at " +
                    $"{MicrophoneAccessDiagnostics.PrivacySettingsUri}, and ensure the package " +
                    "declares the microphone device capability.",
                    exception);
            }
            else
            {
                _log.Error("Could not start dictation microphone.", exception);
                DiagnosticIncidentPrompts.Record(DiagnosticIncident.DictationAudioFailed, "dictation_audio_session", _coordinator.ModelId, exception);
            }
            ReleaseHostedSession();
            Interlocked.Exchange(ref _live, null)?.Cancel();
            _pasteTarget = IntPtr.Zero;
            EndStartWatch();
            RaiseChanged();
            return;
        }

        if (!_coordinator.IsRecording) EndStartWatch();
        _log.Info($"Dictation capture start result. trace={_captureTraceId}; recording={_coordinator.IsRecording}; model={_coordinator.ModelId}; provider={provider}");
        if (!_coordinator.IsRecording) ReleaseHostedSession();
        else
        {
            _ = _analytics?.Finish(AnalyticsOutcome.Cancelled);
            _analytics = App.Telemetry?.Begin(AnalyticsFeature.Dictation);
        }
        if (!_coordinator.IsRecording) Status = "Ready";
        else if (Status != DictationCaptureHealth.StillConnecting || firstAudio.Task.IsCompleted) Status = ListeningStatus(provider, current);
        RaiseChanged();
        if (live is not null && _coordinator.IsRecording) live.BeginCapture(_pasteTarget, _coordinator.BeginRollingTranscription);
        else if (live is not null) Interlocked.Exchange(ref _live, null)?.Cancel();
        // After the start sound, so the user still hears that recording began.
        if (_coordinator.IsRecording)
        {
            await _quieting.BeginAsync(current.PauseMediaDuringDictation, current.MuteSystemAudioDuringDictation, meetingActive);
            // A meeting that went live while the media sessions were being paused already asked
            // for a restore, which ran before this pause landed.
            if (_meetingActive()) await _quieting.RestoreAsync();
        }
    }

    private string ListeningStatus(string provider, MuesliSettings settings) =>
        _hostedSession is not null ? $"Listening · audio goes to {DictationProviders.Label(provider)}" :
        _coordinator.ModelId == settings.DictationModelId ? "Listening" : "Listening with Parakeet (low memory)";

    private void EndStartWatch() => Interlocked.Exchange(ref _firstAudio, null)?.TrySetCanceled();

    private void ReportSlowMicrophone(TaskCompletionSource attempt)
    {
        if (!ReferenceEquals(_firstAudio, attempt) || _delivering) return;
        _log.Info($"Dictation microphone is slow to start. trace={_captureTraceId}; opened={_coordinator.IsRecording}");
        Status = DictationCaptureHealth.StillConnecting;
        RaiseChanged();
    }

    private void ReplaceStatus(string expected, string replacement)
    {
        if (Status != expected) return;
        Status = replacement;
        RaiseChanged();
    }

    private void OnCaptureLost(object? sender, EventArgs args)
    {
        if (_auxiliarySession) return;
        _log.Info($"Dictation ends because the microphone was lost. trace={_captureTraceId}");
        EnqueueHotkeyWork(StopAsync, "capture-lost");
    }

    private async Task StopAsync()
    {
        _log.Info($"Dictation stop requested. trace={_captureTraceId ?? "not-started"}; recording={IsRecording}; busy={IsBusy}");
        var live = Interlocked.Exchange(ref _live, null);
        // The user's audio comes back once the microphone has closed (CaptureEnded), so the end of
        // the recording never picks up resumed music, and before transcription. A capture that
        // already ended on its own (a microphone unplugged) has nothing left to record: restore now.
        // Nothing is restored for an auxiliary capture, which never quieted anything.
        if (!_coordinator.IsRecording)
        {
            live?.Cancel();
            if (!_auxiliarySession) await _quieting.RestoreAsync();
            return;
        }
        if (_auxiliarySession)
        {
            // A setup test or Computer Use command is stopped by its owner, never saved or pasted.
            _log.Info("Dictation stop ignored for an auxiliary capture.");
            return;
        }
        var totalStarted = Stopwatch.StartNew();
        var pipelineMs = 0L;
        var persistenceMs = 0L;
        var deliveryMs = 0L;
        var deliveryFocusMs = 0L;
        var deliveryInputMs = 0L;
        var deliveryClipboardMs = 0L;
        var persisted = false;
        // The bounded latest-dictation audio copy was kept when this capture stopped. If privacy
        // mode is on by the time this method leaves, by any path, the copy is deleted in finally.
        var audioKept = false;
        // Anything that leaves this method without setting an outcome was an unexpected failure.
        var analyticsOutcome = AnalyticsOutcome.Failed;
        var analyticsDelivery = AnalyticsValue.None;
        var asrPath = "unavailable";
        var asrInferenceMs = "unknown";
        var audioDurationMs = 0L;
        // What the latency log records when the status shown to the user carries provider text.
        string? loggedOutcome = null;
        string? partialCapture = null;
        DictationLatencyMetrics? latency = null;
        EndStartWatch();
        var dictationId = $"dict_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Guid.NewGuid().ToString("N")[..6]}";
        _hotkeyState.Reset();
        var liveActive = live?.Stop() == true;
        // Paste where the user is now (macOS behavior): a text box clicked after the hotkey wins.
        // A live dictation stays bound to the field it captured.
        if (!liveActive && _pasteTarget != IntPtr.Zero && _paste.ResolvePasteTarget(_pasteTarget) is var target && target != _pasteTarget)
        {
            _pasteTarget = target;
            _appContext = null; // read from the old window; wrong names are worse than none
        }
        _operationCancellation?.Dispose();
        _operationCancellation = new CancellationTokenSource();
        _delivering = true;
        Status = _hostedSession is { } sending
            ? $"Transcribing with {DictationProviders.Label(sending.Provider)}…"
            : "Transcribing locally…";
        RaiseChanged();
        try
        {
            var stopToken = _operationCancellation.Token;
            var settings = _settings.Load();
            // Private if privacy mode was on at the start or is on now (macOS revokes saving the
            // moment the mode is enabled). A private dictation keeps no audio.
            var isPrivate = DictationPrivacy.IsPrivate(_privateAtStart, settings.PrivateMode);
            // Set before the await: the copy is written before transcription, so an Escape or a
            // failure during transcription must still let finally remove it.
            audioKept = !isPrivate;
            bool MayKeepRecording() => !DictationPrivacy.IsPrivate(_privateAtStart, _settings.Load().PrivateMode);
            var stop = await _coordinator.StopAsync(
                _captureTraceId ?? Guid.NewGuid().ToString("N")[..12],
                stopToken,
                keepLatestDictationAlias: !isPrivate,
                liveActive && !isPrivate ? path => live!.TranscribeAsync(path, stopToken) : null,
                audio => { if (MayKeepRecording()) KeepLongRecording(settings, dictationId, audio); },
                MayKeepRecording);
            latency = stop.Latency;
            partialCapture = DictationCaptureHealth.CapturedPartway(stop.CaptureFault);
            var result = stop.Transcription;
            audioDurationMs = result.DurationMs;
            if (_hostedSession is null && !string.IsNullOrWhiteSpace(result.Text)) _modelPreparer.ReportWorking(_coordinator.ModelId);
            asrPath = result.Diagnostic?.Split('\n')[0].TrimEnd('\r') ?? "";
            const string inferencePrefix = "Inference duration ms: ";
            asrInferenceMs = result.Diagnostic?.Split('\n').Select(line => line.Trim())
                .FirstOrDefault(line => line.StartsWith(inferencePrefix, StringComparison.Ordinal))?[inferencePrefix.Length..] ?? "unknown";
            if (!asrPath.StartsWith("ASR during capture:", StringComparison.Ordinal) &&
                !asrPath.StartsWith("Rolling fallback:", StringComparison.Ordinal))
                asrPath = "whole-file";
            // As on macOS, text a hosted provider returned is delivered as it came: those models already
            // write clean prose, so cleanup, filler removal and the dictionary pass are skipped. A
            // recording that fell back to the local model goes through the usual pipeline.
            var hostedText = HostedDictationTranscriber.IsHostedResult(result);
            var fellBack = HostedDictationTranscriber.IsFallbackResult(result);
            if (hostedText) asrPath = "hosted";
            else if (fellBack) asrPath = "hosted-fallback-local";
            // Strip engine tokens like [BLANK_AUDIO] instead of discarding the speech around them.
            var recognized = TranscriptionEngineArtifactsFilter.Apply(result.Text ?? "");
            if (string.IsNullOrWhiteSpace(recognized))
            {
                if (live?.Target?.HasAttemptedWrite != true && MayKeepRecording() && Recordings.Find(dictationId) is { } longRecording)
                {
                    throw DictationFailurePolicy.Preserve(
                        new DictationRecoveryException(DictationRecoveryFailure.EmptyTranscript),
                        Recovery.Store,
                        longRecording,
                        DateTimeOffset.Now.AddMilliseconds(-result.DurationMs),
                        result.DurationMs / 1000d,
                        _coordinator.ModelDisplayName,
                        _log.Error);
                }

                // Empty final recognition is not permission to erase visible provisional text.
                Status = result.DurationMs < HotkeyTriggerTiming.ShortDiscardMilliseconds
                    ? "Ready"
                    : live?.Target?.HasAttemptedWrite == true ? "No final transcript; provisional text remains"
                    : stop.CaptureFault is { } fault ? DictationCaptureHealth.NothingCaptured(fault)
                    : DictationFeedback.NothingHeard;
                analyticsOutcome = AnalyticsOutcome.Discarded;
                return;
            }

            var stageStarted = Stopwatch.StartNew();
            // The dictionary pass's own input (after cleanup and filler removal) is kept so a
            // corrected word can be traced to the rule that produced it. Hosted text skips the pass.
            var prepared = hostedText
                ? new PreparedDictationText(recognized.Trim(), "")
                : await PrepareLocalTextAsync(
                    recognized,
                    settings,
                    _appContext,
                    () => { Status = "Cleaning up…"; RaiseChanged(); },
                    _operationCancellation.Token);
            var text = prepared.Text;
            pipelineMs = stageStarted.ElapsedMilliseconds;
            _operationCancellation.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(text))
            {
                Status = live?.Target?.HasAttemptedWrite == true
                    ? "No final transcript; provisional text remains"
                    : "No text remained after cleanup";
                analyticsOutcome = AnalyticsOutcome.Discarded;
                return;
            }

            // The receiving app's rule (macOS prepareTextForTarget). Live text already typed is never rewritten.
            var pasteTarget = _pasteTarget;
            if (!liveActive && pasteTarget != IntPtr.Zero && _formattingRules.Count > 0)
                text = DictationAppFormattingRule.Apply(text, WindowAppResolver.Resolve(pasteTarget)?.Id, _formattingRules);

            stageStarted.Restart();
            // Checked again here, from the live setting rather than the snapshot taken before
            // transcription and cleanup: privacy mode switched on at any point until now keeps this
            // dictation out of history. Its kept audio copy is removed in finally.
            isPrivate = isPrivate || DictationPrivacy.IsPrivate(_privateAtStart, _settings.Load().PrivateMode);
            try
            {
                if (!isPrivate)
                {
                    _library.History.AppendDictation(new PersistedDictation(
                        dictationId,
                        DateTime.Now,
                        text,
                        result.DurationMs,
                        hostedText ? HostedDictationTranscriber.ModelLabel(result) : _coordinator.ModelId));
                    persisted = true;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // macOS still delivers the dictation; the outcome then says History couldn't be saved.
                _log.Error("The dictation could not be saved to History.", exception);
            }
            persistenceMs = stageStarted.ElapsedMilliseconds;
            analyticsOutcome = AnalyticsOutcome.Success;

            void RecordDelivery()
            {
                analyticsDelivery = AnalyticsValue.Success;
                if (isPrivate) return;
                if (persisted) RecordReceivingApp(dictationId, pasteTarget);
                DictationPasted?.Invoke(text, prepared.DictionaryInput, pasteTarget);
            }

            if (liveActive)
            {
                // No normal paste fallback: a failed live write may have partially changed the field.
                _operationCancellation.Token.ThrowIfCancellationRequested();
                stageStarted.Restart();
                var delivered = await live!.FinishAsync(text, recognized);
                deliveryMs = stageStarted.ElapsedMilliseconds;
                _log.Info($"Live dictation buffered_final delivered={delivered} attempted={live.Target!.HasAttemptedWrite} " +
                    $"inserted={live.Target.HasInsertedText}. trace={_captureTraceId}");
                _operationCancellation.Token.ThrowIfCancellationRequested();
                if (!delivered && !persisted) await _paste.CopyTextAsync(text, CancellationToken.None);
                Status = isPrivate ? (delivered ? DictationPrivacy.InsertedStatus : DictationPrivacy.CopiedStatus)
                    : DictationPersistenceOutcome.Status(persisted, delivered)
                    ?? (delivered ? "Dictation inserted" : "Live insertion stopped; dictation saved in history");
                if (delivered) RecordDelivery();
                else
                {
                    analyticsOutcome = AnalyticsOutcome.Partial;
                    analyticsDelivery = AnalyticsValue.Failed;
                }
            }
            else if (_pasteTarget != IntPtr.Zero)
            {
                try
                {
                    _operationCancellation.Token.ThrowIfCancellationRequested();
                    stageStarted.Restart();
                    var paste = await _paste.PasteTextAsync(
                        text + DictationPasteSpacing.TrailingSeparator(text), _pasteTarget, _operationCancellation.Token,
                        settings.PasteShortcut);
                    deliveryMs = stageStarted.ElapsedMilliseconds;
                    deliveryFocusMs = paste.FocusWaitMs;
                    deliveryInputMs = paste.InputMs;
                    deliveryClipboardMs = paste.ClipboardMs;
                    Status = isPrivate ? DictationPrivacy.InsertedStatus
                        : DictationPersistenceOutcome.Status(persisted, pasted: true)
                        ?? (fellBack ? "Dictation inserted (transcribed on this PC)" : "Dictation inserted");
                    RecordDelivery();
                }
                catch (OperationCanceledException) when (_operationCancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch (ClipboardOwnershipLostException ownershipLost)
                {
                    // macOS 784e1a47: never overwrite the clipboard another app just wrote.
                    deliveryMs = stageStarted.ElapsedMilliseconds;
                    Status = persisted
                        ? "Another app changed the clipboard; dictation saved in history"
                        : "Another app changed the clipboard; dictation was not pasted or saved";
                    analyticsOutcome = AnalyticsOutcome.Partial;
                    analyticsDelivery = AnalyticsValue.Failed;
                    _log.Error("WinUI active-app paste lost clipboard ownership before dispatch.", ownershipLost);
                }
                catch (Exception pasteException)
                {
                    await _paste.CopyTextAsync(text, CancellationToken.None);
                    deliveryMs = stageStarted.ElapsedMilliseconds;
                    Status = (isPrivate ? null : DictationPersistenceOutcome.Status(persisted, pasted: false)) ?? pasteException switch
                    {
                        PasteBlockedByElevationException => "Can't type into an administrator app; transcript copied",
                        NoPasteTargetException => "Copied. Press Ctrl+V where you want it.",
                        _ => isPrivate ? "Paste failed; transcript copied" : "Paste failed; transcript saved and copied"
                    };
                    analyticsOutcome = AnalyticsOutcome.Partial;
                    analyticsDelivery = AnalyticsValue.Failed;
                    if (pasteException is NoPasteTargetException) _log.Info($"Dictation copied because nothing that accepts text had focus. trace={_captureTraceId}");
                    else _log.Error("WinUI active-app paste failed after dictation persistence.", pasteException);
                }
            }
            else if (isPrivate)
            {
                // Nothing to paste into and nothing saved: the clipboard is the only place the text
                // can go, so it is not lost.
                await _paste.CopyTextAsync(text, CancellationToken.None);
                Status = DictationPrivacy.CopiedStatus;
            }
            else
            {
                if (!persisted) await _paste.CopyTextAsync(text, CancellationToken.None);
                Status = DictationPersistenceOutcome.Status(persisted, pasted: false) ?? (_voiceNote ? "Voice note saved" : "Dictation saved");
            }
        }
        catch (OperationCanceledException)
        {
            Status = persisted ? "Dictation saved; insertion cancelled" : "Dictation cancelled";
            analyticsOutcome = persisted ? AnalyticsOutcome.Partial : AnalyticsOutcome.Cancelled;
        }
        catch (DictationCaptureException failure)
        {
            Status = failure.Message;
            _log.Error("Dictation captured no audio.", failure);
            if (!failure.DiskIsFull)
                DiagnosticIncidentPrompts.Record(DiagnosticIncident.DictationAudioFailed, "dictation_audio_session", _coordinator.ModelId, failure);
        }
        catch (DictationFailedException failure)
        {
            Status = DictationFailureText.PillStatus(failure);
            loggedOutcome = LogFailedDictation(failure);
            RefreshRecovery();
            DictationRecoveryPrompts.ShowFailure(failure, live?.Target?.HasAttemptedWrite == true);
        }
        finally
        {
            live?.Cancel();
            if (!persisted) DiscardRecording(dictationId);
            // A stop that never reached the microphone (cancelled or failed first) still gives the
            // audio back; after CaptureEnded this finds nothing left to restore.
            await _quieting.RestoreAsync();
            // Every exit (saved, no speech, nothing left after cleanup, cancelled, failed): if privacy
            // mode is on now and this dictation's audio copy was kept, it goes.
            if (audioKept && DictationPrivacy.IsPrivate(_privateAtStart, _settings.Load().PrivateMode))
            {
                try { _coordinator.DeleteLatestDictationAudio(); }
                catch (Exception exception) { _log.Error("Could not remove the kept dictation audio.", exception); }
            }

            // Only a dictation that was delivered normally gets the explanation; a failure or a
            // cancellation keeps its own status. A hosted provider's wait is the network's, not
            // this PC's memory, so it never gets one either.
            var slowNotice = latency is not null && !asrPath.StartsWith("hosted", StringComparison.Ordinal) &&
                Status is "Dictation inserted" or "Dictation saved" or "Voice note saved"
                ? DictationSlowNotice.For(
                    audioDurationMs,
                    latency.TranscriptionWallMs,
                    latency.StartAvailableMemoryBytes,
                    latency.ModelWarmupPending)
                : null;
            _log.Info(
                $"Dictation delivery latency. trace={latency?.TraceId ?? "unavailable"}; model={_coordinator.ModelId}; " +
                $"captureStopMs={latency?.CaptureTotalMs ?? 0}; " +
                $"captureDisposeMs={latency?.CaptureStopDisposeMs ?? 0}; " +
                $"captureFlushMs={latency?.CaptureFlushWaitMs ?? 0}; " +
                $"capturePreparationMs={latency?.CapturePreparationMs ?? 0}; " +
                $"asrWallMs={latency?.TranscriptionWallMs ?? 0}; " +
                $"asrInferenceMs={asrInferenceMs}; " +
                $"asrPath={asrPath}; " +
                $"textPipelineMs={pipelineMs}; persistenceMs={persistenceMs}; " +
                $"deliveryMs={deliveryMs}; deliveryFocusMs={deliveryFocusMs}; " +
                $"deliveryInputMs={deliveryInputMs}; deliveryClipboardMs={deliveryClipboardMs}; " +
                $"totalMs={totalStarted.ElapsedMilliseconds}; " +
                $"availableMiBAtStart={DictationMemoryPolicy.Describe(latency?.StartAvailableMemoryBytes)}; " +
                $"warmupPending={latency?.ModelWarmupPending ?? false}; " +
                $"slowNotice={slowNotice is not null}; " +
                $"outcome={loggedOutcome ?? Status}");
            // After the log, so the recorded outcome stays the real one. The text has already
            // been delivered; this only replaces the status the pill and dashboard show.
            var delivered = Status is "Dictation inserted" or "Dictation saved" or "Voice note saved" or DictationPrivacy.InsertedStatus;
            if (partialCapture is not null && delivered) Status = partialCapture;
            else if (delivered && GpuDeviceHealth.Shared.TakeSlowdownNotice()) Status = DictationFeedback.GraphicsCardReset;
            else if (slowNotice is not null) Status = slowNotice;
            _ = _analytics?.Finish(
                analyticsOutcome,
                (AnalyticsField.Saved, persisted ? AnalyticsValue.Yes : AnalyticsValue.No),
                (AnalyticsField.Delivery, analyticsDelivery));
            _analytics = null;
            ReleaseHostedSession();
            _pasteTarget = IntPtr.Zero;
            _delivering = false;
            // A live token makes the Escape hook swallow the key in every app, so it must not
            // outlive the dictation it belongs to.
            var finished = _operationCancellation;
            _operationCancellation = null;
            finished?.Dispose();
            RaiseChanged();
        }
    }

    private string LogFailedDictation(DictationFailedException failure)
    {
        var saved = $"recordingSaved={failure.RecordingIsSaved}";
        if (failure.InnerException is HostedDictationException hosted)
        {
            _log.Info($"Dictation failed at the hosted provider. category={hosted.Category}; {saved}");
            return $"Dictation failed: hosted provider error ({hosted.Category}); {saved}";
        }

        _log.Error($"Dictation could not be transcribed. model={_coordinator.ModelId}; {saved}", failure.InnerException);
        if (!failure.RecordingIsSaved && !failure.NeedsRestart)
            DiagnosticIncidentPrompts.Record(DiagnosticIncident.DictationTranscriptionFailed, "standard_dictation_transcribe", _coordinator.ModelId, failure.InnerException);
        return $"Dictation failed; {saved}";
    }

    /// <summary>Ends the hosted session of the dictation that just finished, failed to start or was cancelled.</summary>
    private void ReleaseHostedSession()
    {
        _coordinator.DetachHostedSession();
        Interlocked.Exchange(ref _hostedSession, null)?.Dispose();
    }

    private void StartTimers()
    {
        StopTimers();
        _timerCancellation = new CancellationTokenSource();
        var token = _timerCancellation.Token;
        var settings = _settings.Load();
        _ = RunTimerAsync(
            HotkeyTriggerTiming.PrepareDelay(settings.HotkeyTriggerThresholdMs, settings.EnableDoubleTapDictation),
            () => _hotkeyState.PrepareDelayElapsed(),
            token);
        _ = RunTimerAsync(
            HotkeyTriggerTiming.StartDelay(settings.HotkeyTriggerThresholdMs, settings.EnableDoubleTapDictation),
            () => _hotkeyState.StartDelayElapsed(),
            token);
    }

    private void StartDoubleTapTimer()
    {
        StopTimers();
        _timerCancellation = new CancellationTokenSource();
        _ = RunTimerAsync(
            HotkeyTriggerTiming.DoubleTapWindow,
            () => _hotkeyState.DoubleTapWindowElapsed(),
            _timerCancellation.Token);
    }

    /// <summary>
    /// Names the app a saved dictation was pasted into, once the paste has succeeded: a failed or
    /// cancelled paste leaves the dictation without an app, since that app never received it. The
    /// window still exists here. Never fails the dictation, whose text is already saved and pasted.
    /// </summary>
    private void RecordReceivingApp(string dictationId, IntPtr window)
    {
        try
        {
            if (WindowAppResolver.Resolve(window) is { } app && _library.RecordDictationApp(dictationId, app))
                AppIcons.Remember(app);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.Error("The app a dictation was pasted into could not be recorded.", exception);
        }
    }

    private async Task RunTimerAsync(
        TimeSpan delay,
        Func<DictationHotkeyAction> next,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken);
            if (cancellationToken.IsCancellationRequested) return;
            // Through the same chain as the shortcut callbacks: a tick and a key-up that arrive
            // together must not both drive the state machine at once.
            EnqueueHotkeyWork(() => ExecuteActionAsync(next()));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void StopTimers()
    {
        _timerCancellation?.Cancel();
        _timerCancellation?.Dispose();
        _timerCancellation = null;
    }

    private void RaiseChanged()
    {
        // A model selected during a dictation is prepared once that dictation is over.
        _modelPreparer.Resume();
        _dispatcher.TryEnqueue(() => Changed?.Invoke(this, EventArgs.Empty));
    }

    // Raised on the audio thread, once per capture buffer. Subscribers must be thread-safe and cheap;
    // marshalling every buffer to the UI thread flooded the dispatcher during dictation.
    private void OnRecordingLevelChanged(object? sender, AudioLevelEventArgs e)
    {
        _firstAudio?.TrySetResult();
        RecordingLevelChanged?.Invoke(this, e.Rms);
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}

/// <summary>Where setup's dictation test receives the shortcut's results.</summary>
public sealed record DictationTestRoute(
    Func<string?> Microphone,
    Func<bool> CanStart,
    Action Listening,
    Action<string> Captured,
    Action<string> Failed);
