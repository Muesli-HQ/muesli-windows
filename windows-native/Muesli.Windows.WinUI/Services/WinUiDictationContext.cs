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
    private readonly DictationCoordinator _coordinator;
    private readonly TranscriptionPipelineService _pipeline;
    private readonly NativeTextCleanupService _cleanup;
    private readonly ActiveAppPasteService _paste;
    private readonly GlobalHotkeyService _hotkey = new();
    private readonly DictationHotkeyStateMachine _hotkeyState;
    private readonly DictationAudioQuieting _quieting;
    private readonly Func<bool> _meetingActive;
    private readonly SelectedModelPreparer _modelPreparer;
    // The local model and language the last settings asked for; null while a hosted provider dictates.
    private string? _wantedModel;
    // How long after launch the model starts loading. The one value to change when comparing delays.
    internal static readonly TimeSpan DefaultLaunchWarmUpDelay = TimeSpan.Zero;
    // Held while the current selection is read and requested, so an older one never replaces a newer one.
    private readonly object _selectionGate = new();
    private int _launchWarmUpScheduled;
    // The next preparation is the one from launch, which runs without the priority boost.
    private int _launchWarmUpRequested;
    private CancellationTokenSource? _timerCancellation;
    private CancellationTokenSource? _operationCancellation;
    // The Computer Use session whose recording is being transcribed. Its owner creates and disposes
    // it; this class only signals it. Kept apart from _operationCancellation, which ordinary
    // dictation replaces and disposes.
    private CancellationTokenSource? _plannerSession;
    private IntPtr _pasteTarget;
    // Taken when a dictation starts. Privacy mode on at any moment since then keeps it unsaved.
    private int _privacyMark;
    private bool _voiceNote;
    private string? _captureTraceId;
    private readonly AuxiliaryCaptureOwnership _auxiliary = new();
    private volatile bool _delivering;
    private IHostedDictationSession? _hostedSession;
    private volatile DictationTestRoute? _testRoute;
    private volatile bool _testKeyHeld;
    // A press of a switched-off shortcut, heard only because setup's test step keeps the hook on.
    private volatile bool _pressIgnored;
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
        : this(
            library,
            settings,
            dispatcher,
            new DictationCoordinator(new NativeTranscriptionClient(settings.Load().DictationModelId)),
            new WinUiMediaPlaybackControl(),
            meetingActive)
    {
    }

    /// <summary>Takes the recorder, recognizer, gesture state and paste service, so tests can run without a microphone, a model, a real key or the clipboard.</summary>
    internal WinUiDictationContext(
        WinUiLibraryContext library,
        WinUiSettingsContext settings,
        IUiDispatcher dispatcher,
        DictationCoordinator coordinator,
        IMediaPlaybackControl media,
        Func<bool>? meetingActive = null,
        DictationHotkeyStateMachine? hotkeyState = null,
        ActiveAppPasteService? paste = null)
    {
        _hotkeyState = hotkeyState ?? new();
        _library = library;
        _settings = settings;
        _dispatcher = dispatcher;
        _meetingActive = meetingActive ?? (() => false);
        _quieting = new DictationAudioQuieting(
            media,
            new WindowsSystemOutputMute(),
            (message, exception) => _log.Error(message, exception));
        // Turning the shortcut off in Shortcuts takes effect at once, without re-registering.
        _settings.Changed += OnSettingsChanged;
        var current = settings.Load();
        _coordinator = coordinator;
        // Off the stop path: transcription starts at once while media resumes beside it.
        _coordinator.CaptureEnded += () => _ = Task.Run(_quieting.RestoreAsync);
        _coordinator.LevelChanged += OnRecordingLevelChanged;
        _coordinator.MicrophoneStartupFailed += OnMicrophoneStartupFailed;
        _modelPreparer = new SelectedModelPreparer(
            modelId => _coordinator.PrepareModelAsync(modelId, boost: Interlocked.Exchange(ref _launchWarmUpRequested, 0) == 0),
            () => _delivering || _coordinator.IsRecording || _coordinator.IsBusy || _coordinator.IsTranscribing,
            (modelId, exception) => _log.Error($"The selected dictation model could not be prepared. model={modelId}", exception));
        _modelPreparer.Changed += preparation => ModelPreparationChanged?.Invoke(preparation);
        // The model selected at launch is loaded by WarmUpSelectedModel.
        _wantedModel = WantedModel(current);
        _cleanup = new NativeTextCleanupService(_log);
        _pipeline = new TranscriptionPipelineService(_cleanup, _log);
        _paste = paste ?? new ActiveAppPasteService(
            new Win32ClipboardAdapter(),
            new NativeWindowActivationAdapter(),
            new NativeKeyboardInputAdapter());
        Status = "Ready";
    }

    /// <summary>Replaced in tests.</summary>
    internal TimeSpan LaunchWarmUpDelay { get; init; } = DefaultLaunchWarmUpDelay;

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
                OnShortcutDown,
                OnShortcutUp,
                // WPF's cancellation predicate. Escape must reach a dictation that is merely armed
                // or preparing, one that is transcribing, and one whose operation token is still
                // live — not only an actively recording one.
                () => CanCancelWithEscape,
                () => _ = OnEscape(),
                OnOtherKey);
            IsHotkeyRegistered = true;
            ApplyGestureEnabled(_settings.Load());
            PrepareMicrophone();
            Status = $"Ready · {_settings.Load().Hotkey}";
            _log.Info($"Dictation shortcut registered. gesture={_settings.Load().Hotkey}");
        }
        catch (Exception exception)
        {
            IsHotkeyRegistered = false;
            Status = $"Shortcut unavailable: {exception.Message}";
            _log.Error("WinUI dictation hotkey registration failed.", exception);
        }
        RaiseChanged();
    }

    /// <summary>The keyboard hook's callback for the shortcut going down.</summary>
    internal void OnShortcutDown()
    {
        // Only the setup test step takes the shortcut; everywhere else it dictates.
        // The choice is made here, on press, so the release always goes to the same
        // owner even if the step changes while the key is held.
        if (_testRoute is { } route && (route.CanStart() || _auxiliary.IsOwnedBy(route)))
        {
            if (DictationRecordingModes.IsToggleActive(_settings.Load()))
            {
                // Press to toggle: this press starts or stops the test and its release means nothing.
                _pressIgnored = true;
                EnqueueHotkeyWork(() => ToggleTestAsync(route), "test-toggle");
                return;
            }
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
    }

    /// <summary>The keyboard hook's callback for the shortcut coming up.</summary>
    internal void OnShortcutUp()
    {
        if (_testKeyHeld && _testRoute is { } route)
        {
            _testKeyHeld = false;
            EnqueueHotkeyWork(() => StopTestAsync(route), "test-up");
        }
        else if (_pressIgnored) _pressIgnored = false;
        else EnqueueHotkeyWork(() => ExecuteActionAsync(
            _hotkeyState.KeyUp(_settings.Load().EnableDoubleTapDictation)), "up");
    }

    /// <summary>The keyboard hook's callback for another key pressed while the shortcut is down.</summary>
    internal void OnOtherKey()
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
    }

    /// <summary>Whether the keyboard hook takes Escape instead of passing it to the focused app.</summary>
    internal bool CanCancelWithEscape => DictationCancellationPolicy.CanCancel(
        _hotkeyState.IsLive,
        _coordinator.IsRecording,
        _coordinator.IsTranscribing,
        _coordinator.IsBusy,
        _operationCancellation is not null || _plannerSession is not null);

    /// <summary>
    /// The keyboard hook's Escape callback. The active operation is cancelled by the time this
    /// returns, so recognition finishing right after cannot get past it. The returned task completes
    /// once its callbacks have run; the rest of the cleanup follows on the serialized chain.
    /// </summary>
    internal Task OnEscape()
    {
        // StopAsync can spend seconds in inference. Cancel its token before the serialized
        // shortcut chain reaches the rest of cancellation cleanup, and only the operations live at
        // this key press, never one that starts later.
        var signalled = Task.WhenAll(SignalAsync(_operationCancellation), SignalAsync(_plannerSession));
        // A toggled test records with no key held, so who owns the recording decides, not the key.
        if (_testRoute is { } route && (_testKeyHeld || _auxiliary.IsOwnedBy(route)))
        {
            _testKeyHeld = false;
            Post(() => route.Failed(TestCancelled));
        }
        EnqueueHotkeyWork(CancelCoreAsync, "escape");
        return signalled;
    }

    /// <summary>
    /// Loads the selected local model in the background after launch, so the first dictation is not a
    /// cold start. It needs no finished setup and no microphone, and never downloads: a model that is
    /// not installed yet is warmed by <see cref="OnModelFilesChanged"/>. Only the first call counts.
    /// The task ends once the load is requested; <see cref="ModelPreparationChanged"/> reports the load.
    /// </summary>
    public Task WarmUpSelectedModel()
    {
        if (Interlocked.Exchange(ref _launchWarmUpScheduled, 1) != 0) return Task.CompletedTask;
        return Task.Run(async () =>
        {
            try
            {
                await Task.Delay(LaunchWarmUpDelay).ConfigureAwait(false);
                PrepareSelectedModel(atLaunch: true);
            }
            catch (Exception exception)
            {
                // The first dictation loads the model on demand and owns user-visible errors.
                _log.Error("The dictation model could not be warmed at launch.", exception);
            }
        });
    }

    /// <summary>
    /// Pre-initializes the microphone for low-latency starts, but only once setup has explained
    /// capture and heard the user. Before that the microphone opens strictly on demand.
    /// </summary>
    public void PrepareMicrophone()
    {
        var settings = _settings.Load();
        if (settings.OnboardingCompleted || MicrophoneVerifiedInSetup())
            _coordinator.PrepareMicrophone(settings.MicrophoneName);
    }

    /// <summary>
    /// Whether setup explained capture and then heard the user, even if they skipped the later steps.
    /// Having put setup off says nothing about the microphone, so that alone never counts.
    /// </summary>
    private bool MicrophoneVerifiedInSetup()
    {
        try
        {
            return new OnboardingProgressStore(_library.Profile.OnboardingProgressPath).Load()
                is { MicrophoneVerified: true } or { PipelineVerified: true };
        }
        catch (Exception exception)
        {
            _log.Error("Setup progress could not be read; the microphone opens on demand.", exception);
            return false;
        }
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
    public bool IsAuxiliarySession => _auxiliary.IsActive;

    // Planner calls originate on the UI thread. Serialize the ownership check with microphone
    // failure and ordinary shortcut handling so a delayed stop cannot take a newer recording.
    internal Task StartPlannerCaptureAsync(CancellationTokenSource session, string? microphoneName, Action<string?> interrupted) =>
        RunSerializedAsync(() => session.IsCancellationRequested
            ? Task.CompletedTask
            : StartAuxiliaryAsync(session, microphoneName, interrupted), "planner-start");

    internal bool IsPlannerRecording(CancellationTokenSource session) =>
        _auxiliary.IsOwnedBy(session) && IsRecording;

    internal async Task<string> StopPlannerCaptureAsync(CancellationTokenSource session)
    {
        var token = session.Token;
        var text = "";
        // Published before queueing, so Escape also reaches a stop still waiting for its turn.
        _plannerSession = session;
        try
        {
            await RunSerializedAsync(async () =>
            {
                text = await StopWithoutPersistingAsync(session, token);
            }, "planner-stop");
        }
        finally
        {
            // Left behind, it would make the hook swallow every Escape. A newer session's is kept.
            Interlocked.CompareExchange(ref _plannerSession, null, session);
        }
        return text;
    }

    internal Task CancelPlannerCaptureAsync(CancellationTokenSource session) =>
        RunSerializedAsync(() => _auxiliary.TryEnd(session) ? CancelCoreAsync() : Task.CompletedTask, "planner-cancel");

    private async Task StartAuxiliaryAsync(object owner, string? microphoneName, Action<string?> interrupted)
    {
#if MUESLI_STORE
        using var activity = StoreUpdates.Policy.TryEnterWork();
        if (activity is null) { Status = "Microsoft Store update in progress"; RaiseChanged(); return; }
#endif
        ThrowIfDisposed();
        if (IsRecording || IsBusy) return;
        _auxiliary.Begin(owner, interrupted);
        Status = "Listening";
        RaiseChanged();
        try
        {
            await _coordinator.StartAsync(microphoneName ?? _coordinator.PickPreferredMicrophone(), DictationSessionKind.Auxiliary);
        }
        finally
        {
            if (!_coordinator.IsRecording) _auxiliary.TryEnd(owner);
        }
        Status = _coordinator.IsRecording ? "Listening" : "Ready";
        RaiseChanged();
    }

    private async Task<string> StopWithoutPersistingAsync(object owner, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
#if MUESLI_STORE
        using var activity = StoreUpdates.Policy.TryEnterWork();
        if (activity is null) return "";
#endif
        if (!_auxiliary.TryEnd(owner) || !_coordinator.IsRecording) return "";
        Status = "Transcribing locally…";
        RaiseChanged();
        try
        {
            var result = await _coordinator.StopForOnboardingTestAsync(cancellationToken);
            var text = result.Text?.Trim() ?? "";
            Status = string.IsNullOrWhiteSpace(text) ? "No speech detected" : "Local test captured";
            RaiseChanged();
            return text;
        }
        catch (MicrophoneNoAudioException exception)
        {
            Status = exception.Message;
            RaiseChanged();
            throw;
        }
    }

    /// <summary>
    /// macOS dictationTestCallback: while setup's test step is open, the real shortcut records a
    /// test instead of a dictation, held or toggled as the user chose; nothing is saved or
    /// pasted. Callbacks run on the UI thread. Pass null to give the shortcut back to dictation.
    /// </summary>
    public void RouteHotkeyToTest(DictationTestRoute? route)
    {
        // No release will end a toggled test whose window has gone.
        if (_testRoute is { } previous && previous != route && _auxiliary.IsOwnedBy(previous)) _ = CancelAsync();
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
            if (_hotkeyState.State == DictationHotkeyState.Idle || IsAuxiliarySession)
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
            PrepareSelectedModel();
        }
    }

    /// <summary>The selected model may have finished downloading, for the first time or again; warm it then.</summary>
    public void OnModelFilesChanged(string modelId)
    {
        lock (_selectionGate)
        {
            var settings = _settings.Load();
            if (Volatile.Read(ref _disposed) == 0 &&
                modelId.Equals(settings.DictationModelId, StringComparison.OrdinalIgnoreCase) &&
                WantedModel(settings) is not null)
            {
                _modelPreparer.FilesChanged(settings.DictationModelId, _coordinator.IsModelInstalled(settings.DictationModelId));
            }
        }
    }

    private void PrepareSelectedModel(bool atLaunch = false)
    {
        lock (_selectionGate)
        {
            var settings = _settings.Load();
            // A hosted provider needs no local model, and one that is not downloaded yet is warmed by
            // OnModelFilesChanged once it is.
            if (Volatile.Read(ref _disposed) != 0 || WantedModel(settings) is null ||
                !_coordinator.IsModelInstalled(settings.DictationModelId)) return;
            if (atLaunch)
            {
                // A selection or a finished download got here first.
                if (_modelPreparer.Current is not null) return;
                Volatile.Write(ref _launchWarmUpRequested, 1);
            }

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

    private string TestCancelled =>
        $"Test cancelled. {DictationRecordingModes.StartVerb(DictationRecordingModes.IsToggleActive(_settings.Load()))} the shortcut to try again.";

    // Decided on the serialized chain, so a second press always sees what the first one started.
    private Task ToggleTestAsync(DictationTestRoute route) =>
        _auxiliary.IsOwnedBy(route) && IsRecording ? StopTestAsync(route) : StartTestAsync(route);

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

            await StartAuxiliaryAsync(route, route.Microphone(), failure =>
            {
                // Escape and key conflicts already have their own setup messages.
                if (failure is not null) route.Failed(failure);
            });
            if (_auxiliary.IsOwnedBy(route) && IsRecording) Post(route.Listening);
        }
        catch (Exception exception)
        {
            var message = MicrophoneAccessDiagnostics.DescribeFailure(exception);
            _log.Error("Setup dictation test could not start.", exception);
            Post(() => route.Failed(message));
        }
    }

    private async Task StopTestAsync(DictationTestRoute route)
    {
        if (!_auxiliary.IsOwnedBy(route) || !IsRecording) return;
        // Owning the operation token is what lets Escape reach a test that is still transcribing:
        // the hook's cancel predicate sees a live operation, and RequestCancellation cancels it
        // straight away instead of waiting behind this work on the serialized chain.
        var cancellation = new CancellationTokenSource();
        _operationCancellation = cancellation;
        try
        {
            var text = await StopWithoutPersistingAsync(route, cancellation.Token);
            Post(() => route.Captured(text));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Post(() => route.Failed(TestCancelled));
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

    private void OnMicrophoneStartupFailed() => EnqueueHotkeyWork(async () =>
    {
        // Stop, Escape or the next shortcut may have won the race with the timeout.
        if (!_coordinator.IsRecording || !_coordinator.MicrophoneStartupExpired) return;
        await EndWithoutTextAsync(MicrophoneNoAudioException.UserMessage);
    }, "microphone-startup-failed");

    private Task CancelCoreAsync() => EndWithoutTextAsync(null);

    private async Task EndWithoutTextAsync(string? failure)
    {
        var notifyOwner = _auxiliary.Interrupt(failure);
        StopTimers();
        RequestCancellation();
        ReleaseHostedSession();
        await _coordinator.CancelAsync();
        await _quieting.RestoreAsync();
        _ = _analytics?.Finish(failure is null ? AnalyticsOutcome.Cancelled : AnalyticsOutcome.Failed);
        _analytics = null;
        _hotkeyState.Reset();
        _pasteTarget = IntPtr.Zero;
        Status = failure ?? "Dictation cancelled";
        if (notifyOwner is not null) Post(notifyOwner);
        _log.Info($"{failure ?? "Dictation cancelled."} trace={_captureTraceId ?? "not-started"}");
        RaiseChanged();
    }

    private void RequestCancellation()
    {
        Signal(_operationCancellation);
        Signal(_plannerSession);
    }

    /// <summary>
    /// Cancels before the first await, and so before returning to the caller. Token callbacks run
    /// on the thread pool: Cancel() would run them inline, on the keyboard-hook thread.
    /// </summary>
    private static async Task SignalAsync(CancellationTokenSource? operation)
    {
        if (operation is null) return;
        try
        {
            await operation.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The operation finished and was released while the hook callback arrived.
        }
    }

    private static void Signal(CancellationTokenSource? operation)
    {
        try
        {
            operation?.Cancel();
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
        _modelPreparer.Dispose();
        StopTimers();
        // Quitting mid-dictation must not leave the user's speakers muted or their music paused.
        try { Task.Run(_quieting.RestoreAsync).Wait(TimeSpan.FromSeconds(2)); }
        catch (Exception exception) { _log.Error("Could not restore audio while closing.", exception); }
        RequestCancellation();
        // Closes the provider's socket or request first; the coordinator waits for an in-flight
        // transcription when it is disposed, and would otherwise wait out the provider's timeout.
        ReleaseHostedSession();
        _hotkey.Dispose();
        _coordinator.LevelChanged -= OnRecordingLevelChanged;
        _coordinator.MicrophoneStartupFailed -= OnMicrophoneStartupFailed;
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
                await StartAsync(shouldPasteToActiveApp: true, decodeWhileHeld: true);
                if (!_coordinator.IsRecording) ReleaseAfterFailedStart();
                break;

            case DictationHotkeyAction.EnterHandsFree:
                // Hands-free is a distinct mode: it keeps recording after the shortcut is
                // released, and the next shortcut action stops it.
                StopTimers();
                Status = "Hands-free dictation active";
                RaiseChanged();
                await StartAsync(shouldPasteToActiveApp: true, decodeDuringCapture: true);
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
        _pasteTarget = IntPtr.Zero;
        _operationCancellation?.Dispose();
        _operationCancellation = null;
        RaiseChanged();
    }

    // Hands-free, which has no bound on its length, decodes while capture is still running; so does
    // any dictation the coordinator starts with little memory free (DictationMemoryPolicy). The held
    // shortcut may start early on the pieces of the decode after release. The rest waits for the stop.
    internal async Task StartAsync(bool shouldPasteToActiveApp, bool decodeDuringCapture = false, bool decodeWhileHeld = false)
    {
#if MUESLI_STORE
        using var activity = StoreUpdates.Policy.TryEnterWork();
        if (activity is null) { Status = "Microsoft Store update in progress"; RaiseChanged(); return; }
#endif
        if (IsRecording || IsBusy)
        {
            _log.Info($"Dictation start ignored. recording={IsRecording}; busy={IsBusy}; transcribing={IsTranscribing}");
            return;
        }
        _captureTraceId = Guid.NewGuid().ToString("N")[..12];
        _log.Info($"Dictation start requested. trace={_captureTraceId}; source={(shouldPasteToActiveApp ? "shortcut" : "dashboard")}");
        DictationStarting?.Invoke();
        // As on macOS, a dictation is private if privacy mode is on when it starts or comes on at any
        // moment before it is saved. Turning the mode off again does not make it saveable.
        _privacyMark = _settings.PrivacyMark;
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
        // As on macOS, a meeting's recording never picks up Muesli's own dictation sounds.
        var meetingActive = _meetingActive();
        _coordinator.SoundFeedback.Enabled = current.SoundEnabled && !meetingActive;
        Status = "Listening";
        RaiseChanged();
        try
        {
            ReleaseHostedSession();
            if (HostedDictationSessions.Create(current) is { } hosted)
            {
                _hostedSession = hosted;
                _coordinator.AttachHostedSession(hosted);
            }

            await _coordinator.StartAsync(
                current.MicrophoneName ?? _coordinator.PickPreferredMicrophone(),
                DictationSessionKind.Interactive,
                // A hosted provider transcribes this dictation, so nothing is decoded locally meanwhile.
                decodeDuringCapture && _hostedSession is null,
                // Not during a meeting: its live transcription needs the CPU meanwhile.
                decodeWhileHeld && _hostedSession is null && !meetingActive);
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
            }
            ReleaseHostedSession();
            _pasteTarget = IntPtr.Zero;
            RaiseChanged();
            return;
        }

        _log.Info($"Dictation capture start result. trace={_captureTraceId}; recording={_coordinator.IsRecording}; model={_coordinator.ModelId}; provider={provider}");
        if (!_coordinator.IsRecording) ReleaseHostedSession();
        else
        {
            _ = _analytics?.Finish(AnalyticsOutcome.Cancelled);
            _analytics = App.Telemetry?.Begin(AnalyticsFeature.Dictation);
        }
        Status = !_coordinator.IsRecording ? "Ready" :
            _hostedSession is not null ? $"Listening · audio goes to {DictationProviders.Label(provider)}" :
            _coordinator.ModelId == current.DictationModelId ? "Listening" : "Listening with Parakeet (low memory)";
        RaiseChanged();
        // After the start sound, so the user still hears that recording began.
        if (_coordinator.IsRecording)
        {
            await _quieting.BeginAsync(current.PauseMediaDuringDictation, current.MuteSystemAudioDuringDictation, meetingActive);
            // A meeting that went live while the media sessions were being paused already asked
            // for a restore, which ran before this pause landed.
            if (_meetingActive()) await _quieting.RestoreAsync();
        }
    }

    private async Task StopAsync()
    {
#if MUESLI_STORE
        using var activity = StoreUpdates.Policy.TryEnterWork();
        if (activity is null) { Status = "Microsoft Store update in progress"; RaiseChanged(); return; }
#endif
        _log.Info($"Dictation stop requested. trace={_captureTraceId ?? "not-started"}; recording={IsRecording}; busy={IsBusy}");
        // The user's audio comes back once the microphone has closed (CaptureEnded), so the end of
        // the recording never picks up resumed music, and before transcription. A capture that
        // already ended on its own (a microphone unplugged) has nothing left to record: restore now.
        // Nothing is restored for an auxiliary capture, which never quieted anything.
        if (!_coordinator.IsRecording)
        {
            if (!IsAuxiliarySession) await _quieting.RestoreAsync();
            return;
        }
        if (IsAuxiliarySession)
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
        // This dictation's recording. It is deleted however this method leaves, unless finally keeps
        // it as the bounded latest-dictation copy.
        using var audio = new DictationAudioHold();
        // Anything that leaves this method without setting an outcome was an unexpected failure.
        var analyticsOutcome = AnalyticsOutcome.Failed;
        var analyticsDelivery = AnalyticsValue.None;
        var asrPath = "unavailable";
        var audioDurationMs = 0L;
        // What the latency log records when the status shown to the user carries provider text.
        string? loggedOutcome = null;
        DictationLatencyMetrics? latency = null;
        _hotkeyState.Reset();
        _operationCancellation?.Dispose();
        _operationCancellation = new CancellationTokenSource();
        _delivering = true;
        Status = _hostedSession is { } sending
            ? $"Transcribing with {DictationProviders.Label(sending.Provider)}…"
            : "Transcribing locally…";
        RaiseChanged();
        try
        {
            var stop = await _coordinator.StopAsync(
                _captureTraceId ?? Guid.NewGuid().ToString("N")[..12],
                _operationCancellation.Token,
                audio);
            latency = stop.Latency;
            var result = stop.Transcription;
            audioDurationMs = result.DurationMs;
            if (_hostedSession is null && !string.IsNullOrWhiteSpace(result.Text)) _modelPreparer.ReportWorking(_coordinator.ModelId);
            asrPath = result.Diagnostic?.Split('\n')[0].TrimEnd('\r') ?? "";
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
                Status = result.DurationMs < HotkeyTriggerTiming.ShortDiscardMilliseconds
                    ? "Ready"
                    : "No speech detected";
                analyticsOutcome = AnalyticsOutcome.Discarded;
                return;
            }

            var settings = _settings.Load();
            var stageStarted = Stopwatch.StartNew();
            // The dictionary pass's own input (after cleanup and filler removal) is kept so a
            // corrected word can be traced to the rule that produced it. Hosted text skips the pass.
            var prepared = hostedText
                ? new PreparedDictationText(recognized.Trim(), "")
                : await _pipeline.PrepareDictationTextWithInputAsync(
                    recognized,
                    settings.EnableLocalCleanup,
                    settings.RemoveFillerWords,
                    _library.LoadDictionary(),
                    TranscriptionLanguageSelection.Resolve(TranscriptionModelCatalog.Get(_coordinator.ModelId)));
            var text = prepared.Text;
            pipelineMs = stageStarted.ElapsedMilliseconds;
            _operationCancellation.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(text))
            {
                Status = "No text remained after cleanup";
                analyticsOutcome = AnalyticsOutcome.Discarded;
                return;
            }

            stageStarted.Restart();
            // Decided together with the save itself: privacy mode on at any moment until now, even
            // if it is off again, keeps this dictation out of history. Its audio is decided in finally.
            var dictationId = $"dict_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Guid.NewGuid().ToString("N")[..6]}";
            persisted = _settings.SaveUnlessPrivateSince(_privacyMark, () =>
                _library.History.AppendDictation(new PersistedDictation(
                    dictationId,
                    DateTime.Now,
                    text,
                    result.DurationMs,
                    hostedText ? HostedDictationTranscriber.ModelLabel(result) : _coordinator.ModelId)));
            var isPrivate = !persisted;
            analyticsOutcome = AnalyticsOutcome.Success;
            persistenceMs = stageStarted.ElapsedMilliseconds;

            if (_pasteTarget != IntPtr.Zero)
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
                        : fellBack ? "Dictation inserted (transcribed on this PC)" : "Dictation inserted";
                    analyticsDelivery = AnalyticsValue.Success;
                    // As on macOS, no dictionary suggestions are made from a private dictation. Asked
                    // again because privacy mode may have come on while the text was being pasted.
                    if (!_settings.WasPrivateSince(_privacyMark))
                    {
                        RecordReceivingApp(dictationId, _pasteTarget);
                        DictationPasted?.Invoke(text, prepared.DictionaryInput, _pasteTarget);
                    }
                }
                catch (OperationCanceledException) when (_operationCancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception pasteException)
                {
                    await _paste.CopyTextAsync(text, CancellationToken.None);
                    deliveryMs = stageStarted.ElapsedMilliseconds;
                    Status = isPrivate ? "Paste failed; transcript copied" : "Paste failed; transcript saved and copied";
                    analyticsOutcome = AnalyticsOutcome.Partial;
                    analyticsDelivery = AnalyticsValue.Failed;
                    _log.Error("WinUI active-app paste failed after dictation persistence.", pasteException);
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
                Status = _voiceNote ? "Voice note saved" : "Dictation saved";
            }
        }
        catch (OperationCanceledException)
        {
            Status = persisted ? "Dictation saved; insertion cancelled" : "Dictation cancelled";
            analyticsOutcome = persisted ? AnalyticsOutcome.Partial : AnalyticsOutcome.Cancelled;
        }
        catch (MicrophoneNoAudioException exception)
        {
            // Stopped before the first-buffer timeout, or while the failure was queued.
            Status = exception.Message;
        }
        catch (HostedDictationException exception)
        {
            // The hosted provider failed and no local model is installed to fall back to. The
            // message can quote the provider, so the user sees it and the log gets only its category.
            Status = $"Dictation failed: {exception.Message}";
            loggedOutcome = $"Dictation failed: hosted provider error ({exception.Category})";
        }
        finally
        {
            // A stop that never reached the microphone (cancelled or failed first) still gives the
            // audio back; after CaptureEnded this finds nothing left to restore.
            await _quieting.RestoreAsync();
            // Every exit (saved, no speech, nothing left after cleanup, cancelled, failed). Audio is kept
            // only here, together with the check that privacy mode has been off since the start, so
            // there is never a private copy to take back. Off the UI thread: it can be a large file.
            try
            {
                await Task.Run(() => audio.KeepAsLatest(keep => _settings.SaveUnlessPrivateSince(_privacyMark, keep)));
            }
            catch (Exception exception)
            {
                _log.Error("Could not keep the dictation audio for the benchmark tool.", exception);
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
                $"capturePreparationMs={latency?.CapturePreparationMs ?? 0}; " +
                $"asrWallMs={latency?.TranscriptionWallMs ?? 0}; " +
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
