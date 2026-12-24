using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Core.Services;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Indicator;
using Windows.UI.ViewManagement;

namespace Muesli.Windows.WinUI.Services;

/// <summary>
/// Drives the in-process floating indicator from the dictation, meeting and computer-use contexts.
/// It derives one idempotent <see cref="IndicatorSnapshot"/> per state change, applies it to the
/// <see cref="FloatingIndicatorWindow"/>, and routes the window's commands back into the owning
/// context. If the window cannot be created, Muesli carries on without a floating pill.
/// </summary>
public sealed class WinUiIndicatorHost : IDisposable
{
    private readonly WinUiDictationContext _dictation;
    private readonly WinUiMeetingContext _meetings;
    private readonly WinUiComputerUseContext _computerUse;
    private readonly WinUiQuillContext _quill;
    private ComputerUseOutcome? _retiredQuillOutcome;
    private readonly IUiDispatcher _dispatcher;
    private readonly AppLogService _log = new();

    private FloatingIndicatorWindow? _window;

    /// <summary>The pill's screen rectangle in physical pixels while it is shown, for placing prompts next to it.</summary>
    public global::Windows.Graphics.RectInt32? CurrentFrame => _window?.CurrentFrame;

    private CancellationTokenSource? _dwell;
    private FileSystemWatcher? _probeWatcher;
    private int _disposed;

    private FloatingIndicatorState _state = FloatingIndicatorState.Idle;
    private string _status = "";
    private ComputerUseOutcome? _retiredOutcome; // Already flashed; never shown again.
    private string _owner = IndicatorOwnerKind.None;
    private bool _meetingPaused;
    private long _sessionId;
    // Written by the audio pipeline, read by the window's 30 fps animation; never marshalled per buffer.
    private float _amplitude;
    private string? _dismissedOutcomeStatus;
    private string? _pendingOutcomeStatus;
    private FloatingIndicatorState? _probeState;
    private string _indicatorAnchor = "Middle Right";
    private double? _savedLeft;
    private double? _savedTop;

    public WinUiIndicatorHost(
        WinUiDictationContext dictation,
        WinUiMeetingContext meetings,
        WinUiComputerUseContext computerUse,
        WinUiQuillContext quill,
        IUiDispatcher dispatcher)
    {
        _quill = quill;
        _quill.Changed += OnStateSourceChanged;
        _dictation = dictation;
        _meetings = meetings;
        _computerUse = computerUse;
        _dispatcher = dispatcher;

        _dictation.Changed += OnStateSourceChanged;
        _dictation.RecordingLevelChanged += OnRecordingLevel;
        _meetings.Changed += OnStateSourceChanged;
        _computerUse.Changed += OnStateSourceChanged;
        App.Settings.Changed += OnSettingsChanged;
    }

    /// <summary>Creates the hidden indicator window. Must run on the UI thread.</summary>
    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        try
        {
            _window = new FloatingIndicatorWindow(OnCommand, LiveLevel, OnWindowFailure);
            _log.Info("Floating indicator ready (in-process).");
        }
        catch (Exception exception)
        {
            _log.Error("Floating indicator window could not be created; continuing without the floating pill.", exception);
            _window = null;
        }

        _probeWatcher = TryStartPresentationProbe();
        LoadPosition();
        UpdateState();
    }

    // ─── Snapshot engine ──────────────────────────────────────────────────────────────────────

    private void OnStateSourceChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(UpdateState);

    /// <summary>
    /// A position picked in Settings moves the pill at once. A drag saves the position it already
    /// holds, so reloading it here changes nothing.
    /// </summary>
    private void OnSettingsChanged(object? sender, MuesliSettings settings) => _dispatcher.TryEnqueue(() =>
    {
        LoadPosition();
        UpdateState();
    });

    private void OnRecordingLevel(object? sender, float peak) => Volatile.Write(ref _amplitude, Math.Clamp(peak, 0f, 1f));

    /// <summary>
    /// What the waveform draws, polled by the window's animation timer on the UI thread. A meeting
    /// reads the capture level of both channels straight from the audio pipeline, so the bars move
    /// with the microphone and the call audio whether or not live transcription is running.
    /// </summary>
    private float LiveLevel() =>
        _owner != IndicatorOwnerKind.Meeting ? Volatile.Read(ref _amplitude)
        : _meetingPaused ? 0f
        : _meetings.CurrentLevel;

    // macOS 9d0ad706 caches feedback configuration. Live meetings update several times a second, and each update
    // read and normalized the settings file up to three times. The file's write time invalidates the cache, so a
    // save from any settings context is seen.
    private MuesliSettings? _feedbackSettings;
    private DateTime _feedbackSettingsStamp;

    private MuesliSettings FeedbackSettings()
    {
        DateTime stamp;
        try { stamp = File.GetLastWriteTimeUtc(App.Library.Profile.SettingsPath); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { stamp = DateTime.MinValue; }
        if (_feedbackSettings is null || stamp != _feedbackSettingsStamp || stamp == DateTime.MinValue)
        {
            _feedbackSettings = App.Settings.Load();
            _feedbackSettingsStamp = stamp;
        }
        return _feedbackSettings;
    }

    private void UpdateState()
    {
        if (Volatile.Read(ref _disposed) != 0 || _window is null) return;

        var status = _dictation.Status ?? "";
        var state = FloatingIndicatorStateClassifier.Classify(status, _dictation.IsRecording, _dictation.IsTranscribing);
        var owner = IndicatorOwnerKind.Dictation;
        var meetingPaused = false;

        // A dictation made during a meeting has the pill while it records and transcribes, so its
        // waveform, stop and cancel belong to the dictation; the meeting's comes back after it.
        var dictationActive = state is FloatingIndicatorState.Preparing or FloatingIndicatorState.Recording or FloatingIndicatorState.Transcribing;
        if (!dictationActive && FloatingIndicatorStateClassifier.ClassifyMeeting(
                _meetings.IsRecording, _meetings.IsPaused, _meetings.IsStarting, _meetings.IsBusy) is { } meetingState)
        {
            // Starting a meeting is Preparing; Transcribing is kept for stop, recovery and import.
            // The waveform reads the capture level itself (LiveLevel), so nothing is copied here.
            owner = IndicatorOwnerKind.Meeting;
            meetingPaused = _meetings.IsPaused;
            state = meetingState;
        }
        else if (_computerUse.IsListening)
        {
            owner = IndicatorOwnerKind.ComputerUse;
            state = FloatingIndicatorState.Recording;
        }
        else if (_computerUse.IsRunning)
        {
            owner = IndicatorOwnerKind.ComputerUse;
            state = FloatingIndicatorState.Transcribing;
            status = _computerUse.PillText;
        }
        else if (_quill.IsRunning)
        {
            // Quill listens through the dictation capture; afterwards the pill shows its own progress.
            state = FloatingIndicatorState.Transcribing;
            status = _quill.Status;
        }
        else if (state == FloatingIndicatorState.Idle && _quill.Outcome is { } quillOutcome && !ReferenceEquals(quillOutcome, _retiredQuillOutcome))
        {
            state = quillOutcome.Succeeded ? FloatingIndicatorState.Success : FloatingIndicatorState.Error;
            status = quillOutcome.Message;
        }
        else if (state == FloatingIndicatorState.Idle && _computerUse.Outcome is { } outcome && !ReferenceEquals(outcome, _retiredOutcome))
        {
            // macOS flashes the run's result like a dictation notice, then returns to idle.
            owner = IndicatorOwnerKind.ComputerUse;
            state = outcome.Succeeded ? FloatingIndicatorState.Success : FloatingIndicatorState.Error;
            status = outcome.Message;
        }

        if (_probeState is { } probed)
        {
            state = probed;
            status = FloatingIndicatorProbe.StatusFor(probed);
        }

        if (FloatingIndicatorStateClassifier.IsAlreadyDismissed(state, status, _dismissedOutcomeStatus))
        {
            state = FloatingIndicatorState.Idle;
        }
        else if (state == FloatingIndicatorState.Idle)
        {
            _dismissedOutcomeStatus = null;
        }

        // Notes written after a Stop have the pill only while nothing newer wants it: a meeting
        // started or a dictation made meanwhile shows instead, and the notes come back after it.
        if (state == FloatingIndicatorState.Idle && _probeState is null && _meetings.HasNotesInProgress)
        {
            owner = IndicatorOwnerKind.MeetingNotes;
            state = FloatingIndicatorState.Transcribing;
        }

        if (state != _state || owner != _owner || meetingPaused != _meetingPaused)
        {
            _sessionId++;
        }

        _state = state;
        _owner = owner;
        _status = status;
        _meetingPaused = meetingPaused;

        UpdateReturnDwell(state, status);
        LoadPosition();
        try
        {
            _window.Apply(BuildSnapshot());
        }
        catch (Exception exception)
        {
            OnWindowFailure(exception);
        }
    }

    /// <summary>
    /// The pill is optional: any rendering failure (state update, pointer input, timer, display
    /// change) drops it and logs, and never takes dictation or meetings down.
    /// </summary>
    private void OnWindowFailure(Exception exception)
    {
        var window = _window;
        if (window is null) return;
        _window = null;
        _log.Error("Floating indicator failed to render; continuing without the floating pill.", exception);
        // Closed from a fresh dispatcher turn: the failure may be raised inside one of the window's
        // own event handlers.
        _dispatcher.TryEnqueue(() =>
        {
            try { window.Close(); } catch (Exception) { }
        });
    }

    private void UpdateReturnDwell(FloatingIndicatorState state, string status)
    {
        _dwell?.Cancel();
        if (FloatingIndicatorStateClassifier.IsTransientOutcome(state))
        {
            _pendingOutcomeStatus = status;
            _dwell = new CancellationTokenSource();
            var token = _dwell.Token;
            var duration = FloatingIndicatorLayout.ReturnMilliseconds(state);
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(duration), token);
                    if (token.IsCancellationRequested) return;
                    _dismissedOutcomeStatus = _pendingOutcomeStatus;
                    if (_owner == IndicatorOwnerKind.ComputerUse) _retiredOutcome = _computerUse.Outcome;
                    else _retiredQuillOutcome = _quill.Outcome;
                    _pendingOutcomeStatus = null;
                    _probeState = null;
                    _dispatcher.TryEnqueue(UpdateState);
                }
                catch (OperationCanceledException)
                {
                }
            }, token);
        }
        else
        {
            if (FloatingIndicatorStateClassifier.IsActive(state)) _dismissedOutcomeStatus = null;
            _pendingOutcomeStatus = null;
        }
    }

    private IndicatorSnapshot BuildSnapshot()
    {
        var settings = FeedbackSettings();
        return new IndicatorSnapshot
        {
            SessionId = _sessionId,
            State = StateName(_state),
            Owner = _owner,
            Visible = _state != FloatingIndicatorState.Idle || settings.ShowFloatingIndicator,
            HotkeyLabel = string.IsNullOrWhiteSpace(settings.Hotkey) ? "shortcut" : settings.Hotkey,
            Message = _owner == IndicatorOwnerKind.ComputerUse && _state == FloatingIndicatorState.Transcribing
                ? _status
                : ComposeMessage(_state, _dictation.Status ?? "", _owner switch
                {
                    IndicatorOwnerKind.Meeting => _meetings.ProcessingStage,
                    IndicatorOwnerKind.MeetingNotes => string.IsNullOrEmpty(_meetings.NotesStage) ? "Writing Notes" : _meetings.NotesStage,
                    _ => null
                }),
            // macOS clears the reason outside recording and for meetings.
            RecordingNotice = _owner == IndicatorOwnerKind.Dictation ? CaptureNotice(_state, _status) : null,
            RecordingColorHex = settings.RecordingColorHex,
            IndicatorStyle = settings.IndicatorStyle,
            MeetingPaused = _meetingPaused,
            // Double-tap does nothing while the shortcut toggles, so the hint does not offer it.
            PressToToggle = DictationRecordingModes.IsToggleActive(settings),
            HandsFree = settings.EnableDoubleTapDictation && !DictationRecordingModes.IsToggleActive(settings),
            // A switched-off shortcut does nothing, so the pill does not advertise it.
            ShowHotkeyHint = settings.ShowHotkeyOnFloatingIndicator && settings.EnablePushToTalk,
            IndicatorAnchor = _indicatorAnchor,
            SavedLeft = _savedLeft,
            SavedTop = _savedTop,
            Theme = settings.Theme,
            HighContrast = new AccessibilitySettings().HighContrast
        };
    }

    private static string? CaptureNotice(FloatingIndicatorState state, string status) => state switch
    {
        FloatingIndicatorState.Recording or FloatingIndicatorState.Preparing when status == DictationCaptureHealth.StillConnecting =>
            DictationCaptureHealth.StillConnectingTitle,
        FloatingIndicatorState.Recording => BufferedDictationInsertionStops.FromStatus(status)?.Title(),
        _ => null
    };

    private static string ComposeMessage(FloatingIndicatorState state, string status, string? meetingStage) =>
        state switch
        {
            // A meeting names the step it is on after Stop, as the macOS pill does.
            FloatingIndicatorState.Transcribing => string.IsNullOrWhiteSpace(meetingStage) ? "Transcribing" : meetingStage,
            FloatingIndicatorState.Success or FloatingIndicatorState.Error or FloatingIndicatorState.Notice => status,
            FloatingIndicatorState.Recording => BufferedDictationInsertionStops.FromStatus(status)?.Detail() ?? "",
            _ => ""
        };

    private static string StateName(FloatingIndicatorState state) =>
        state switch
        {
            FloatingIndicatorState.Preparing => "preparing",
            FloatingIndicatorState.Recording => "recording",
            FloatingIndicatorState.Transcribing => "transcribing",
            FloatingIndicatorState.Success => "success",
            FloatingIndicatorState.Error => "error",
            FloatingIndicatorState.Notice => "notice",
            _ => "idle"
        };

    // ─── Command routing ──────────────────────────────────────────────────────────────────────

    // A meeting discard deletes audio and can delete written notes, so the pill asks first (macOS
    // discardMeetingWithConfirmation). The dashboard is raised so the dialog is actually visible.
    private async Task DiscardMeetingWithConfirmationAsync()
    {
        try
        {
            if (App.Window is MainWindow main) main.ShowDashboard("recording");
            await _meetings.ConfirmAndDiscardAsync(App.Dialogs, !string.IsNullOrWhiteSpace(_meetings.ManualNotes));
        }
        catch (Exception exception)
        {
            _log.Error("Meeting discard from the floating indicator failed.", exception);
        }
    }

    private void OnCommand(IndicatorCommand command)
    {
        if (Volatile.Read(ref _disposed) != 0 || IndicatorProtocol.IsStaleSession(command.SessionId, _sessionId)) return;
        // The notes pill only reports progress: nothing on it stops, cancels or pauses anything.
        if (_owner == IndicatorOwnerKind.MeetingNotes && command.Type != IndicatorCommandType.Drag) return;

        switch (command.Type)
        {
            case IndicatorCommandType.Stop:
                if (_owner == IndicatorOwnerKind.Meeting) _ = _meetings.StopAndSaveAsync();
                else if (_owner == IndicatorOwnerKind.ComputerUse) _ = _computerUse.ToggleVoiceAsync();
                else _ = _dictation.StopRecordingAsync();
                break;

            case IndicatorCommandType.Cancel:
                if (_owner == IndicatorOwnerKind.Meeting) _ = DiscardMeetingWithConfirmationAsync();
                else if (_owner == IndicatorOwnerKind.ComputerUse) _ = _computerUse.CancelAsync();
                else _ = _dictation.CancelAsync();
                break;

            case IndicatorCommandType.Pause:
                _ = _meetings.PauseAsync();
                break;

            case IndicatorCommandType.Resume:
                _ = _meetings.ResumeAsync();
                break;

            case IndicatorCommandType.Drag:
                ApplyCustomPosition(command.DragLeft, command.DragTop);
                break;

            case IndicatorCommandType.HoverEnter:
                if (_owner == IndicatorOwnerKind.Meeting && FeedbackSettings().ShowLiveWaveformOnHover &&
                    command.IndicatorX is { } x && command.IndicatorY is { } y &&
                    command.IndicatorWidth is > 0 and < 2000 && command.IndicatorHeight is > 0 and < 2000)
                {
                    App.LiveTranscript.ShowOnIndicatorHover(new global::Windows.Graphics.RectInt32(x, y, command.IndicatorWidth.Value, command.IndicatorHeight.Value));
                }
                break;

            case IndicatorCommandType.HoverExit:
                App.LiveTranscript.ScheduleHoverExit();
                break;
        }
    }

    private void ApplyCustomPosition(double? left, double? top)
    {
        if (left is not { } x || !double.IsFinite(x) || top is not { } y || !double.IsFinite(y)) return;

        _savedLeft = x;
        _savedTop = y;
        _indicatorAnchor = "Custom";
        try
        {
            App.Settings.Save(App.Settings.Load() with
            {
                IndicatorAnchor = _indicatorAnchor,
                IndicatorLeft = _savedLeft,
                IndicatorTop = _savedTop
            });
        }
        catch (Exception exception)
        {
            _log.Error("Could not save the floating indicator position.", exception);
        }
    }

    private void LoadPosition()
    {
        var settings = FeedbackSettings();
        // The same choice Settings shows: an unusable anchor (Notch, or Custom without a saved spot)
        // is Middle Right in both places.
        _indicatorAnchor = FloatingIndicatorLayout.PositionChoice(settings);
        _savedLeft = settings.IndicatorLeft;
        _savedTop = settings.IndicatorTop;
    }

    // ─── Presentation probe (UI automation tests) ─────────────────────────────────────────────

    private FileSystemWatcher? TryStartPresentationProbe()
    {
        if (!FloatingIndicatorProbe.IsEnabledForCurrentProcess()) return null;
        try
        {
            var root = MuesliProfilePaths.Current().RootDirectory;
            Directory.CreateDirectory(root);
            var statePath = Path.Combine(root, FloatingIndicatorProbe.StateFileName);
            ApplyProbeFile(statePath);
            var watcher = new FileSystemWatcher(root, FloatingIndicatorProbe.StateFileName)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.FileName
            };
            watcher.Changed += (_, _) => _dispatcher.TryEnqueue(() => ApplyProbeFile(statePath));
            watcher.Created += (_, _) => _dispatcher.TryEnqueue(() => ApplyProbeFile(statePath));
            watcher.Deleted += (_, _) => _dispatcher.TryEnqueue(() =>
            {
                _probeState = null;
                UpdateState();
            });
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void ApplyProbeFile(string statePath)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            if (!File.Exists(statePath)) return;
            using var stream = new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var parsed = FloatingIndicatorProbe.ParseState(reader.ReadToEnd());
            if (parsed is null) return;
            _probeState = parsed;
            UpdateState();
        }
        catch (IOException)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _dictation.Changed -= OnStateSourceChanged;
        _dictation.RecordingLevelChanged -= OnRecordingLevel;
        _meetings.Changed -= OnStateSourceChanged;
        _computerUse.Changed -= OnStateSourceChanged;
        _quill.Changed -= OnStateSourceChanged;
        App.Settings.Changed -= OnSettingsChanged;

        _probeWatcher?.Dispose();
        _dwell?.Cancel();
        try { _window?.Close(); } catch (Exception) { }
        _window = null;
    }
}
