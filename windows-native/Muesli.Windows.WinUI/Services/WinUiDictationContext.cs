using System.Diagnostics;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Services;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Services;

public sealed class WinUiDictationContext : IDisposable
{
    private readonly WinUiLibraryContext _library;
    private readonly WinUiSettingsContext _settings;
    private readonly IUiDispatcher _dispatcher;
    private readonly AppLogService _log = new();
    private readonly DictationMediaControl _media;
    private Task<string?>? _appContext;
    private readonly NativeTranscriptionClient _transcription;
    private readonly DictationCoordinator _coordinator;
    private readonly TranscriptionPipelineService _pipeline;
    private readonly NativeTextCleanupService _cleanup;
    private readonly ActiveAppPasteService _paste;
    private readonly GlobalHotkeyService _hotkey = new();
    private readonly DictationHotkeyStateMachine _hotkeyState = new();
    private CancellationTokenSource? _timerCancellation;
    private CancellationTokenSource? _operationCancellation;
    private IntPtr _pasteTarget;
    /// <summary>MAC-15: per-app formatting rules, snapshotted at recording start for the whole session.</summary>
    private IReadOnlyList<DictationAppFormattingRule> _formattingRules = [];
    private WinUiLiveDictation? _live;
    private string? _captureTraceId;
    private volatile bool _auxiliarySession;
    private volatile bool _delivering;
    private IHostedDictationSession? _hostedSession;
    private volatile DictationTestRoute? _testRoute;
    private volatile bool _testKeyHeld;
    private int _disposed;

    // WPF dispatched every shortcut callback with DispatcherPriority.Send, so shortcut down, up,
    // Escape, other-key and the delay timers could never interleave. Appending to one chain under
    // a lock reproduces that: work starts in the order the hook delivered it and each item
    // completes before the next begins, with no async void and no unobserved task.
    private readonly object _hotkeyChainGate = new();
    private Task _hotkeyChain = Task.CompletedTask;

    /// <summary>Raised after a dictation was pasted into another app (macOS starts its correction monitor here).</summary>
    public event Action<DictationPaste>? Pasted;

    /// <summary>Raised as a dictation starts listening (macOS beginDictationOutput cancels the correction monitor).</summary>
    public event Action? Starting;

    public WinUiDictationContext(
        WinUiLibraryContext library,
        WinUiSettingsContext settings,
        IUiDispatcher dispatcher)
    {
        _library = library;
        _settings = settings;
        _dispatcher = dispatcher;
        var current = settings.Load();
        _transcription = new NativeTranscriptionClient(current.DictationModelId);
        _coordinator = new DictationCoordinator(_transcription);
        _coordinator.LevelChanged += OnRecordingLevelChanged;
        _cleanup = new NativeTextCleanupService(_log);
        _pipeline = new TranscriptionPipelineService(_cleanup, _log);
        _paste = new ActiveAppPasteService(
            new Win32ClipboardAdapter(),
            new NativeWindowActivationAdapter(),
            new NativeKeyboardInputAdapter(() => _settings.Load().PasteShortcut));
        _media = new DictationMediaControl(_log);
        Status = "Ready";
    }

    public event EventHandler? Changed;

    /// <summary>
    /// Raised with the live microphone RMS level while a dictation is recording. Marshalled to the UI
    /// thread so the indicator can drive its waveform bars from real capture data.
    /// </summary>
    public event EventHandler<float>? RecordingLevelChanged;

    public bool IsRecording => _coordinator.IsRecording && !_delivering;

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
        if (!_settings.Load().PushToTalkEnabled)
        {
            // Off means the key belongs to other apps again, so the hook is removed, not muted.
            _hotkey.Dispose();
            IsHotkeyRegistered = false;
            Status = "Push to Talk is turned off.";
            _log.Info("Dictation shortcut disabled.");
            RaiseChanged();
            return;
        }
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
                    else EnqueueHotkeyWork(() => ExecuteActionAsync(
                        _hotkeyState.KeyDown(_settings.Load().EnableDoubleTapDictation)), "down");
                },
                () =>
                {
                    if (_testKeyHeld && _testRoute is { } route)
                    {
                        _testKeyHeld = false;
                        EnqueueHotkeyWork(() => StopTestAsync(route), "test-up");
                    }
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
                    else EnqueueHotkeyWork(() => ExecuteActionAsync(_hotkeyState.OtherKeyWhileArmed()), "other-key");
                });
            IsHotkeyRegistered = true;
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
        if (IsRecording || IsBusy) return;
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
    public void RouteHotkeyToTest(DictationTestRoute? route) => _testRoute = route;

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
        await _coordinator.CancelAsync();
        await _media.RestoreAsync();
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
        StopTimers();
        _operationCancellation?.Cancel();
        // Closes the provider's socket or request first; the coordinator waits for an in-flight
        // transcription when it is disposed, and would otherwise wait out the provider's timeout.
        ReleaseHostedSession();
        Task.Run(_media.RestoreAsync).Wait(TimeSpan.FromSeconds(2));
        _hotkey.Dispose();
        _coordinator.LevelChanged -= OnRecordingLevelChanged;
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
            Status = $"Dictation failed: {exception.Message}";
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

            case DictationHotkeyAction.StopRecording:
                StopTimers();
                await StopAsync();
                break;

            case DictationHotkeyAction.Cancel:
                StopTimers();
                await CancelCoreAsync();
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
    private async Task StartAsync(bool shouldPasteToActiveApp, bool handsFree = false)
    {
        if (IsRecording || IsBusy)
        {
            _log.Info($"Dictation start ignored. recording={IsRecording}; busy={IsBusy}; transcribing={IsTranscribing}");
            return;
        }
        _captureTraceId = Guid.NewGuid().ToString("N")[..12];
        _log.Info($"Dictation start requested. trace={_captureTraceId}; source={(shouldPasteToActiveApp ? "shortcut" : "dashboard")}");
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
        // A setup test and macOS voice notes keep the text in Muesli instead of pasting it.
        _pasteTarget = shouldPasteToActiveApp && !OnboardingFlow.IsVoiceNotesOnly(current.OnboardingUseCase)
            ? _paste.CaptureForegroundWindow()
            : IntPtr.Zero;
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
            DictationAppFormattingRule.ShouldBufferStreaming(DictationTargetApps.Capture(_pasteTarget)?.AppId, _formattingRules);
        _coordinator.SoundFeedback.Enabled = current.SoundEnabled;
        Starting?.Invoke();
        Status = "Listening";
        RaiseChanged();
        // macOS beginBufferedDictationIfNeeded: only hands-free local dictation into another app opts in.
        var trace = _captureTraceId;
        var live = handsFree && provider == DictationProviders.Local && current.EnableBufferedLiveDictation && _pasteTarget != IntPtr.Zero && !formatsStartApp &&
            BufferedLiveDictationSupport.Supports(_transcription.SelectedModel.Kind)
            ? new WinUiLiveDictation(
                status => { Status = status; RaiseChanged(); },
                message => _log.Info($"Live dictation {message}. trace={trace}"))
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
                handsFree && _hostedSession is null,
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
            RaiseChanged();
            return;
        }

        _log.Info($"Dictation capture start result. trace={_captureTraceId}; recording={_coordinator.IsRecording}; model={_coordinator.ModelId}; provider={provider}");
        if (!_coordinator.IsRecording) ReleaseHostedSession();
        else _media.Apply(current.PauseMediaDuringDictation, current.MuteAudioDuringDictation);
        Status = !_coordinator.IsRecording ? "Ready" :
            _hostedSession is not null ? $"Listening · audio goes to {DictationProviders.Label(provider)}" :
            _coordinator.ModelId == current.DictationModelId ? "Listening" : "Listening with Parakeet (low memory)";
        RaiseChanged();
        if (live is not null && _coordinator.IsRecording) live.BeginCapture(_pasteTarget, _transcription, _coordinator.BeginRollingTranscription);
        else if (live is not null) Interlocked.Exchange(ref _live, null)?.Cancel();
    }

    private async Task StopAsync()
    {
        _log.Info($"Dictation stop requested. trace={_captureTraceId ?? "not-started"}; recording={IsRecording}; busy={IsBusy}");
        // Restoring is a no-op when nothing was paused or muted, so it runs before every early exit.
        await _media.RestoreAsync();
        var live = Interlocked.Exchange(ref _live, null);
        if (!_coordinator.IsRecording)
        {
            live?.Cancel();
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
        var asrPath = "unavailable";
        var asrInferenceMs = "unknown";
        var audioDurationMs = 0L;
        // What the latency log records when the status shown to the user carries provider text.
        string? loggedOutcome = null;
        DictationLatencyMetrics? latency = null;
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
            var recoveryDirectory = Path.Combine(_library.Profile.RootDirectory, BufferedDictationRecovery.DirectoryName);
            var stop = await _coordinator.StopAsync(
                _captureTraceId ?? Guid.NewGuid().ToString("N")[..12],
                stopToken,
                liveActive ? path => live!.TranscribeAsync(path, recoveryDirectory, stopToken) : null);
            latency = stop.Latency;
            var result = stop.Transcription;
            audioDurationMs = result.DurationMs;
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
                // Empty final recognition is not permission to erase visible provisional text.
                Status = result.DurationMs < HotkeyTriggerTiming.ShortDiscardMilliseconds
                    ? "Ready"
                    : live?.Target?.HasAttemptedWrite == true ? "No final transcript; provisional text remains"
                    : "No speech detected";
                return;
            }

            var settings = _settings.Load();
            var stageStarted = Stopwatch.StartNew();
            var hostedCleanup = !hostedText && settings.EnableLocalCleanup && MeetingSummaryService.IsHostedProvider(settings.CleanupSource);
            if (hostedCleanup)
            {
                Status = "Cleaning up…";
                RaiseChanged();
                var appContext = _appContext is { } pending ? await pending : null;
                recognized = await HostedTranscriptCleanup.CleanAsync(recognized, appContext,
                    (system, user, token) => MeetingSummaryService.CompleteAsync(settings.CleanupSource, system, user, settings, null, token),
                    (message, exception) => _log.Error(message, exception),
                    _operationCancellation.Token,
                    CleanupPrompts.Resolve(settings.ActiveCleanupPromptId, settings.CustomCleanupPrompts).Prompt);
            }
            var text = hostedText
                ? recognized.Trim()
                : await _pipeline.PrepareDictationTextAsync(
                    recognized,
                    settings.EnableLocalCleanup && !hostedCleanup,
                    settings.RemoveFillerWords,
                    _library.LoadDictionary());
            pipelineMs = stageStarted.ElapsedMilliseconds;
            _operationCancellation.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(text))
            {
                Status = live?.Target?.HasAttemptedWrite == true
                    ? "No final transcript; provisional text remains"
                    : "No text remained after cleanup";
                return;
            }

            // The receiving app's rule (macOS prepareTextForTarget). Live text already typed is never rewritten.
            var pasteTarget = _pasteTarget;
            var targetApp = DictationTargetApps.Capture(pasteTarget);
            if (!liveActive && pasteTarget != IntPtr.Zero)
                text = DictationAppFormattingRule.Apply(text, targetApp?.AppId, _formattingRules);

            stageStarted.Restart();
            var dictationId = $"dict_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Guid.NewGuid().ToString("N")[..6]}";
            try
            {
                _library.History.AppendDictation(new PersistedDictation(
                    dictationId,
                    DateTime.Now,
                    text,
                    result.DurationMs,
                    hostedText ? HostedDictationTranscriber.ModelLabel(result) : _coordinator.ModelId));
                persisted = true;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // macOS still delivers the dictation; the outcome then says History couldn't be saved.
                _log.Error("The dictation could not be saved to History.", exception);
            }
            persistenceMs = stageStarted.ElapsedMilliseconds;
            // macOS records the destination app on each dictation (the row's app icon and filter).
            if (targetApp is not null && persisted)
            {
                try { DictationTargetApps.Record(_library.Profile.RootDirectory, dictationId, targetApp); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _log.Error("The dictation's destination app could not be saved.", exception);
                }
            }

            if (liveActive)
            {
                // No normal paste fallback: a failed live write may have partially changed the field.
                _operationCancellation.Token.ThrowIfCancellationRequested();
                stageStarted.Restart();
                var delivered = await live!.Target!.FinishAsync(text + DictationPasteSpacing.TrailingSeparator(text));
                deliveryMs = stageStarted.ElapsedMilliseconds;
                _log.Info($"Live dictation buffered_final delivered={delivered} attempted={live.Target.HasAttemptedWrite} " +
                    $"inserted={live.Target.HasInsertedText}. trace={_captureTraceId}");
                _operationCancellation.Token.ThrowIfCancellationRequested();
                if (!delivered && !persisted) await _paste.CopyTextAsync(text, CancellationToken.None);
                Status = DictationPersistenceOutcome.Status(persisted, delivered)
                    ?? (delivered ? "Dictation inserted" : "Live insertion stopped; dictation saved in history");
                if (delivered) Pasted?.Invoke(new DictationPaste(text, targetApp, pasteTarget));
            }
            else if (_pasteTarget != IntPtr.Zero)
            {
                try
                {
                    _operationCancellation.Token.ThrowIfCancellationRequested();
                    stageStarted.Restart();
                    var paste = await _paste.PasteTextAsync(
                        text + DictationPasteSpacing.TrailingSeparator(text), _pasteTarget, _operationCancellation.Token);
                    deliveryMs = stageStarted.ElapsedMilliseconds;
                    deliveryFocusMs = paste.FocusWaitMs;
                    deliveryInputMs = paste.InputMs;
                    deliveryClipboardMs = paste.ClipboardMs;
                    Status = DictationPersistenceOutcome.Status(persisted, pasted: true) ?? (fellBack ? "Dictation inserted (transcribed on this PC)" : "Dictation inserted");
                    Pasted?.Invoke(new DictationPaste(text, targetApp, pasteTarget));
                }
                catch (OperationCanceledException) when (_operationCancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch (ClipboardOwnershipLostException ownershipLost)
                {
                    // macOS 784e1a47: never overwrite the clipboard another app just wrote.
                    deliveryMs = stageStarted.ElapsedMilliseconds;
                    Status = DictationPersistenceOutcome.Status(persisted, pasted: false) is { } unsaved
                        ? unsaved
                        : "Another app changed the clipboard; dictation saved in history";
                    _log.Error("WinUI active-app paste lost clipboard ownership before dispatch.", ownershipLost);
                }
                catch (Exception pasteException)
                {
                    await _paste.CopyTextAsync(text, CancellationToken.None);
                    deliveryMs = stageStarted.ElapsedMilliseconds;
                    Status = DictationPersistenceOutcome.Status(persisted, pasted: false) ??
                        (pasteException is PasteBlockedByElevationException
                            ? "Can't type into an administrator app; transcript copied"
                            : "Paste failed; transcript saved and copied");
                    _log.Error("WinUI active-app paste failed after dictation persistence.", pasteException);
                }
            }
            else
            {
                if (!persisted) await _paste.CopyTextAsync(text, CancellationToken.None);
                Status = DictationPersistenceOutcome.Status(persisted, pasted: false) ?? "Dictation saved";
            }
        }
        catch (OperationCanceledException)
        {
            Status = persisted ? "Dictation saved; insertion cancelled" : "Dictation cancelled";
        }
        catch (HostedDictationException exception)
        {
            // The hosted provider failed and no local model is installed to fall back to. The
            // message can quote the provider, so the user sees it and the log gets only its category.
            Status = $"Dictation failed: {exception.Message}";
            loggedOutcome = $"Dictation failed: hosted provider error ({exception.Category})";
        }
        catch (LiveDictationRecoveryException recovery)
        {
            Status = "Live transcription could not finish";
            _log.Error($"Live dictation could not finish; recording preserved at {recovery.Outcome.ShowPath}.", recovery.InnerException);
            WinUiLiveDictation.ShowRecovery(recovery.Outcome);
        }
        finally
        {
            live?.Cancel();
            // Only a dictation that was delivered normally gets the explanation; a failure or a
            // cancellation keeps its own status. A hosted provider's wait is the network's, not
            // this PC's memory, so it never gets one either.
            var slowNotice = latency is not null && !asrPath.StartsWith("hosted", StringComparison.Ordinal) &&
                Status is "Dictation inserted" or "Dictation saved"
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
            if (slowNotice is not null) Status = slowNotice;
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

    private void RaiseChanged() => _dispatcher.TryEnqueue(() => Changed?.Invoke(this, EventArgs.Empty));

    // Raised on the audio thread, once per capture buffer. Subscribers must be thread-safe and cheap;
    // marshalling every buffer to the UI thread flooded the dispatcher during dictation.
    private void OnRecordingLevelChanged(object? sender, AudioLevelEventArgs e) =>
        RecordingLevelChanged?.Invoke(this, e.Rms);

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
public sealed record DictationPaste(string Text, DictationTargetApp? App, IntPtr Window);
