using System.IO;

namespace Muesli.Windows.Services;

internal sealed record CapturePairStartResult(
    SystemAudioCaptureMode? SystemCaptureMode,
    string? Warning,
    Exception? MicrophoneFailure,
    Exception? SystemFailure);

internal sealed record MeetingCaptureRepairHost(
    Func<bool> IsRecording,
    Func<MeetingSessionState> State,
    Func<MeetingSessionJournal?> Journal,
    Action<MeetingSessionJournal> SetJournal,
    Action<string> AddWarning,
    Action<MeetingSessionTrigger, string> Transition,
    Func<MeetingSessionTrigger, string, bool> TryTransition,
    Action<MeetingSessionState, string?> SaveState,
    Action<string> LogDiagnostic,
    SemaphoreSlim LifecycleGate,
    Func<CancellationToken> LifecycleToken)
{
    public Action<IReadOnlyList<string>, DateTimeOffset> ObserveWarnings { get; init; } = static (_, _) => { };
}

/// <summary>
/// Microphone and system capture, live-stream ownership, and route health. Callbacks enqueue bounded
/// work on thread-pool tasks and never dispatch to the WPF UI thread.
/// </summary>
internal sealed class MeetingCaptureSession : IDisposable
{
    private readonly MeetingPersistenceBoundary _persistence;
    private readonly AppLogService? _logService;
    private readonly NativeTranscriptionClient _transcription;
    private MeetingRollingTranscriber? _rollingPreview;
    private IReadOnlyList<LiveTranscriptSegment> _rollingCommitted = [];
    private IReadOnlyList<LiveTranscriptGap> _rollingGaps = [];
    private readonly object _liveCheckpointGate = new();
    private readonly SemaphoreSlim _repairGate = new(1, 1);
    private IReadOnlyList<LiveTranscriptSegment>? _pendingLiveCheckpoint;
    private int _liveCheckpointScheduled;
    private const long NotStarted = -1;
    private const int AppCheckSeconds = 5;
    private const int DiskCheckSeconds = 10;
    private const int RouteAnchorToleranceMs = 300;
    private static readonly TimeSpan SegmentAnchorTolerance = TimeSpan.FromSeconds(5);
    private long _micPartStartedAtMs = NotStarted;
    private long _systemPartStartedAtMs = NotStarted;
    private long _micLiveShiftMs;
    private int _micRouteAnchorPending;
    private AudioCaptureService? _micCapture;
    private SystemAudioCaptureService? _systemCapture;
    private MeetingAudioHealthMonitor? _healthMonitor;
    private MeetingLiveTranscriptionSession? _liveSession;
    private MeetingLiveTranscriptionResult? _liveResult;
    private LiveTranscriptionConfiguration? _liveConfiguration;
    private Task? _healthLoop;
    private DateTime _startedAt;
    private string? _microphoneName;
    private int? _targetProcessId;
    private bool _micAvailable;
    private bool _systemAvailable;
    private int _disposed;
    private MeetingCaptureRepairHost? _repairHost;
    private MeetingLiveOnlyMicrophone? _liveOnlyMicrophone;
    private MeetingMicrophoneRecovery? _microphoneRecovery;
    private MeetingAppFollower? _appFollower;
    private string? _diskWarning;
    private bool _systemWriteFailed;
    private int _repairingMicrophone;

    public MeetingCaptureSession(MeetingPersistenceBoundary persistence, NativeTranscriptionClient transcription, AppLogService? logService = null)
    {
        _persistence = persistence;
        _transcription = transcription;
        _logService = logService;
    }

    public event EventHandler<MeetingAudioHealthChangedEventArgs>? HealthChanged;
    public event EventHandler<AudioLevelEventArgs>? LevelChanged;
    public event EventHandler<LiveTranscriptSnapshot>? LiveTranscriptChanged;
    public event EventHandler<Exception>? LiveTranscriptionFailed;

    /// <summary>16 kHz mono system-track samples in capture order, for live diarization.</summary>
    public event Action<float[]>? SystemPcmSamplesAvailable;

    /// <summary>Capture has stopped and the last pieces of the recording are being transcribed.</summary>
    public event Action? FinishingTranscript;

    internal Func<CancellationToken, Task<string>> PrepareSpeechDetection { get; set; } = StreamingModelInstaller.PrepareMeetingVadAsync;
    internal Func<AudioCaptureService, string?, Task> StartMicrophone { get; set; } =
        static (capture, name) => capture.StartAsync(name);
    internal Func<SystemAudioCaptureService, int?, CancellationToken, Task<SystemAudioCaptureStartResult>> StartSystemAudio { get; set; } =
        static (capture, processId, token) => capture.StartAsync(processId, token);

    internal bool HasLiveTranscript => _liveSession is not null || _rollingPreview is not null;
    public bool MicrophoneAvailable => _micAvailable;
    public bool SystemAvailable => _systemAvailable;
    public MeetingLiveTranscriptionResult? LiveResult => _liveResult;
    public MeetingEndSuggestionTracker EndSuggestions { get; } = new();

    /// <summary>Live microphone and system-audio levels for the waveform, fed from every captured buffer.</summary>
    public MeetingLevelMeter Levels { get; } = new();

    public void BindRepairHost(MeetingCaptureRepairHost host) => _repairHost = host;

    public void Prepare(
        DateTime startedAt,
        string? microphoneName,
        int? targetProcessId,
        LiveTranscriptionConfiguration? liveConfiguration,
        bool resetLiveResult = true,
        DateTimeOffset? healthAnchor = null)
    {
        _startedAt = startedAt;
        _microphoneName = string.IsNullOrWhiteSpace(microphoneName)
            ? AudioCaptureService.SystemDefaultMicrophone
            : microphoneName;
        _targetProcessId = targetProcessId is > 0 ? targetProcessId : null;
        _liveConfiguration = liveConfiguration;
        EndSuggestions.BeginCapture(DateTimeOffset.UtcNow, newRecording: resetLiveResult);
        if (resetLiveResult)
        {
            _liveResult = null;
            _rollingCommitted = [];
            _rollingGaps = [];
        }
        _healthMonitor = new MeetingAudioHealthMonitor(
            healthAnchor ?? new DateTimeOffset(startedAt),
            expectsRemoteAudio: _targetProcessId is not null);
        _microphoneRecovery = new MeetingMicrophoneRecovery(DateTimeOffset.UtcNow);
        _appFollower = _targetProcessId is { } processId ? new MeetingAppFollower(processId) : null;
        _diskWarning = null;
        _systemWriteFailed = false;
        _micAvailable = false;
        _systemAvailable = false;
        ResetMicrophoneAnchor();
        Interlocked.Exchange(ref _systemPartStartedAtMs, NotStarted);
    }

    private long ResetMicrophoneAnchor()
    {
        Interlocked.Exchange(ref _micLiveShiftMs, 0);
        return Interlocked.Exchange(ref _micPartStartedAtMs, NotStarted);
    }

    public void RestoreLiveResult(MeetingLiveTranscriptionResult? liveResult) => _liveResult = liveResult;

    public async Task StartLiveAsync(CancellationToken cancellationToken)
    {
        if (HasLiveTranscript)
        {
            return;
        }
        if (_liveConfiguration is null)
        {
            await StartRollingPreviewAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        try
        {
            var model = StreamingModelCatalog.GetRequired(_liveConfiguration.ModelId);
            _liveSession = await Task.Run(
                () => new MeetingLiveTranscriptionSession(model, _liveConfiguration.OwnershipMode),
                cancellationToken).ConfigureAwait(false);
            _liveSession.SnapshotChanged += OnLiveTranscriptSnapshot;
            _liveSession.Failed += OnLiveTranscriptionFailed;
        }
        catch (Exception exception)
        {
            if (_liveConfiguration.OwnershipMode == LiveTranscriptOwnershipMode.UnifiedLiveAndFinal)
            {
                _liveResult = new MeetingLiveTranscriptionResult(
                    [],
                    [
                        new LiveTranscriptGap(LiveTranscriptChannel.Microphone, 0, long.MaxValue, "streaming-engine-unavailable"),
                        new LiveTranscriptGap(LiveTranscriptChannel.System, 0, long.MaxValue, "streaming-engine-unavailable")
                    ],
                    0,
                    _liveConfiguration.ModelId,
                    LiveTranscriptOwnershipMode.UnifiedLiveAndFinal);
            }
            _repairHost?.AddWarning("Live transcription could not start; retained audio will still be finalized locally.");
            _logService?.Info($"Live transcription unavailable. model={_liveConfiguration.ModelId}; category={exception.GetType().Name}");
            LiveTranscriptionFailed?.Invoke(this, exception);
            await StartRollingPreviewAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task StartRollingPreviewAsync(CancellationToken cancellationToken)
    {
        ILiveVad? vad = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var path = await PrepareSpeechDetection(timeout.Token).ConfigureAwait(false);
            vad = new NativeSileroVad(path, maxSpeechDuration: 15);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            _repairHost?.AddWarning("Speech detection is unavailable. Live captions will use timed audio chunks.");
            _logService?.Info($"Meeting speech detection unavailable. category={exception.GetType().Name}");
        }
        _rollingPreview = new MeetingRollingTranscriber(_transcription.TranscribeAsync, _rollingCommitted, vad, _rollingGaps);
        _rollingPreview.SnapshotChanged += OnRollingSnapshot;
        _rollingPreview.Failed += OnLiveTranscriptionFailed;
    }

    private void OnRollingSnapshot(object? sender, LiveTranscriptSnapshot snapshot)
    {
        _rollingCommitted = snapshot.Committed;
        if (_liveConfiguration?.OwnershipMode == LiveTranscriptOwnershipMode.UnifiedLiveAndFinal)
        {
            EndSuggestions.ObserveTranscript(snapshot, DateTimeOffset.UtcNow);
            LiveTranscriptChanged?.Invoke(this, snapshot);
        }
        else OnLiveTranscriptSnapshot(sender, snapshot);
    }

    public async Task<CapturePairStartResult> StartPairAsync(
        MeetingSessionJournal journal,
        CancellationToken cancellationToken)
    {
        var sessionDirectory = _persistence.GetSessionDirectory(journal.SessionId);
        _micCapture = CreateMicrophoneCapture(sessionDirectory);
        _systemCapture = new SystemAudioCaptureService(
            sessionDirectory,
            MeetingSessionJournalStore.SystemCapturePrefix);
        SubscribeCaptureEvents();

        Exception? micFailure = null;
        Exception? systemFailure = null;
        SystemAudioCaptureStartResult? systemStart = null;
        var micTask = Task.Run(async () =>
        {
            try
            {
                await StartMicrophone(_micCapture, _microphoneName).ConfigureAwait(false);
                Interlocked.CompareExchange(ref _micPartStartedAtMs, ElapsedMeetingMs(), NotStarted);
                _microphoneRecovery?.NoteCaptureStarted(DateTimeOffset.UtcNow);
                _micAvailable = true;
            }
            catch (Exception exception)
            {
                micFailure = exception;
                _micAvailable = false;
            }
        }, cancellationToken);
        var systemTask = Task.Run(async () =>
        {
            try
            {
                Interlocked.Exchange(ref _systemPartStartedAtMs, ElapsedMeetingMs());
                systemStart = await StartSystemAudio(_systemCapture, _targetProcessId, cancellationToken).ConfigureAwait(false);
                _systemAvailable = true;
            }
            catch (Exception exception)
            {
                systemFailure = exception;
                _systemAvailable = false;
            }
        }, cancellationToken);
        await Task.WhenAll(micTask, systemTask).ConfigureAwait(false);

        if (micFailure is not null)
        {
            _repairHost?.AddWarning("Microphone audio could not start; your side may be missing.");
        }
        if (systemFailure is not null)
        {
            _repairHost?.AddWarning(MeetingFinalizationPipeline.SystemAudioMissingWarning);
        }
        if (!string.IsNullOrWhiteSpace(systemStart?.Warning))
        {
            _repairHost?.AddWarning(systemStart.Warning);
        }

        return new CapturePairStartResult(
            systemStart?.Mode,
            systemStart?.Warning,
            micFailure,
            systemFailure);
    }

    public async Task CheckpointAllAsync()
    {
        StopLiveOnlyMicrophone();
        await CheckpointChannelAsync(MeetingAudioChannel.Microphone).ConfigureAwait(false);
        await CheckpointChannelAsync(MeetingAudioChannel.System).ConfigureAwait(false);
        await DisposeCaptureAsync().ConfigureAwait(false);
        if (_repairHost?.Journal() is { } journal)
        {
            _repairHost.SetJournal(_persistence.AdoptUnlistedCaptures(journal));
        }
        await FinishLiveAsync().ConfigureAwait(false);
        if (!MeetingPersistenceBoundary.HasAudio(_repairHost?.Journal()))
        {
            throw new InvalidOperationException("Meeting capture produced no recoverable audio track.");
        }
    }

    public async Task CheckpointChannelAsync(MeetingAudioChannel channel)
    {
        var journal = _repairHost?.Journal();
        var isMicrophone = channel == MeetingAudioChannel.Microphone;
        if (journal is null || (isMicrophone ? _micCapture is null : _systemCapture is null))
        {
            return;
        }
        var held = _persistence.HoldLiveCaptures(journal, channel);
        var startedAtMs = Interlocked.Read(ref (isMicrophone ? ref _micPartStartedAtMs : ref _systemPartStartedAtMs));
        try
        {
            Func<Task<CapturedAudio>> stop = isMicrophone
                ? () => _micCapture!.StopAsync(keepLatestDictationAlias: false)
                : () => _systemCapture!.StopAsync();
            await SecureCaptureAsync(channel, held, startedAtMs, stop).ConfigureAwait(false);
        }
        finally
        {
            MarkChannelUnavailable(channel);
            Interlocked.Exchange(ref (isMicrophone ? ref _micPartStartedAtMs : ref _systemPartStartedAtMs), NotStarted);
        }
    }

    internal async Task SecureCaptureAsync(
        MeetingAudioChannel channel,
        IReadOnlyList<HeldMeetingCapture> held,
        long startedAtMs,
        Func<Task<CapturedAudio>> stop)
    {
        CapturedAudio? audio = null;
        Exception? stopFailure = null;
        try
        {
            audio = await stop().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            stopFailure = exception;
            _logService?.Info($"Meeting channel stop failed. channel={channel}; category={exception.GetType().Name}; heldParts={held.Count}");
        }

        IReadOnlyList<HeldMeetingCapture> captures = held.Count > 0
            ? held
            : audio is null ? [] : [new HeldMeetingCapture(audio.TranscriptionPath, startedAtMs < 0 ? null : startedAtMs)];
        var secured = 0;
        var failed = captures.Count == 0 && stopFailure is not null;
        for (var index = 0; index < captures.Count; index++)
        {
            var journal = _repairHost?.Journal();
            if (journal is null)
            {
                return;
            }
            var capture = captures[index];
            try
            {
                var updated = _persistence.AppendPart(journal, channel, capture.Path, PartAnchorMs(capture, index, startedAtMs));
                _repairHost?.SetJournal(updated);
                secured++;
                if (held.Count > 0)
                {
                    MeetingSessionJournalStore.ReleaseHeldCaptures([capture]);
                }
            }
            catch (Exception exception)
            {
                failed = true;
                _logService?.Info($"Meeting channel checkpoint failed. channel={channel}; category={exception.GetType().Name}; audioKept=true");
            }
        }

        if (secured == captures.Count)
        {
            audio?.Dispose();
        }
        if (failed)
        {
            _repairHost?.AddWarning(channel == MeetingAudioChannel.Microphone
                ? "Microphone audio could not be finalized; your side may be incomplete."
                : MeetingFinalizationPipeline.SystemAudioMissingWarning);
        }
    }

    internal static long? PartAnchorMs(HeldMeetingCapture capture, int index, long startedAtMs) =>
        index == 0 && startedAtMs >= 0 &&
        (capture.StartOffsetMs is not { } named || Math.Abs(startedAtMs - named) <= SegmentAnchorTolerance.TotalMilliseconds)
            ? startedAtMs
            : capture.StartOffsetMs;

    public void StartHealthLoop(CancellationToken token)
    {
        _healthLoop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            var elapsedSeconds = 0;
            try
            {
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    var snapshot = _healthMonitor?.Evaluate(DateTimeOffset.UtcNow);
                    if (snapshot is null)
                    {
                        continue;
                    }
                    try
                    {
                        CheckCaptureHealth(snapshot, elapsedSeconds++);
                    }
                    catch (Exception exception)
                    {
                        _logService?.Info($"Meeting capture health check failed. category={exception.GetType().Name}");
                    }
                    HealthChanged?.Invoke(this, new MeetingAudioHealthChangedEventArgs(snapshot));
                    var host = _repairHost;
                    if (snapshot.IsDegraded && host?.State() == MeetingSessionState.Recording)
                    {
                        host.TryTransition(MeetingSessionTrigger.Degrade, "audio health warning");
                    }
                    else if (!snapshot.IsDegraded)
                    {
                        TryRestoreHealthyState("audio health recovered");
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, token);
    }

    private void CheckCaptureHealth(MeetingAudioHealthSnapshot snapshot, int elapsedSeconds)
    {
        var now = DateTimeOffset.UtcNow;
        var muted = snapshot.Microphone.Health == MeetingChannelHealth.Silent && MicrophoneMuteState.IsMuted(_microphoneName);
        if (elapsedSeconds % DiskCheckSeconds == 0)
        {
            CheckDiskSpace();
        }
        var warnings = snapshot.Warnings
            .Select(warning => muted && warning == snapshot.Microphone.Warning ? MicrophoneMutedWarning : warning)
            .Append(_diskWarning)
            .OfType<string>()
            .ToList();
        _repairHost?.ObserveWarnings(warnings, now);

        if (_liveOnlyMicrophone is null && _micAvailable && _repairHost?.IsRecording() == true &&
            _microphoneRecovery?.ShouldRestart(snapshot.Microphone, muted, now) == true)
        {
            _logService?.Info($"Meeting microphone stopped delivering audio; restarting it. health={snapshot.Microphone.Health}");
            _ = RepairChannelAsync(MeetingAudioChannel.Microphone, new TimeoutException("Microphone stopped delivering audio."));
        }
        if (elapsedSeconds % AppCheckSeconds == 0 && _systemAvailable &&
            _systemCapture?.CurrentMode == SystemAudioCaptureMode.ProcessTreeLoopback &&
            _appFollower?.RestartedProcessId() is { } restarted)
        {
            _logService?.Info("Meeting app restarted during the recording; following the new process.");
            _targetProcessId = restarted;
            _ = RepairChannelAsync(MeetingAudioChannel.System, new InvalidOperationException("Meeting app restarted."));
        }
    }

    internal const string MicrophoneMutedWarning = "Microphone is muted in Windows, so your side isn't being recorded.";
    internal const string RecordingStoppedForSpaceWarning =
        "Recording audio stopped for part of this meeting because the drive was full. The transcript continued.";
    internal const string DriveFullWarning =
        "This drive is full, so audio is no longer being saved. The transcript continues. Free up space to save audio again.";

    private void CheckDiskSpace()
    {
        if (_repairHost?.Journal() is not { } journal)
        {
            return;
        }
        var free = MeetingDiskSpace.FreeBytes(_persistence.GetSessionDirectory(journal.SessionId));
        if (_liveOnlyMicrophone is not null && free >= MeetingDiskSpace.ResumeWritingBytes)
        {
            _logService?.Info("Drive has room again; saving meeting audio resumed.");
            StopLiveOnlyMicrophone();
            _ = RepairChannelAsync(MeetingAudioChannel.Microphone, new InvalidOperationException("Saving microphone audio again."));
        }
        _diskWarning = _liveOnlyMicrophone is not null || _systemWriteFailed
            ? DriveFullWarning
            : MeetingDiskSpace.LowSpaceWarning(free);
    }

    private void StartLiveOnlyMicrophone()
    {
        if (_liveOnlyMicrophone is not null)
        {
            return;
        }
        var microphone = new MeetingLiveOnlyMicrophone(_microphoneName);
        microphone.MetricsAvailable += metrics => OnAudioMetrics(this, metrics);
        microphone.PcmSamplesAvailable += samples => OnLivePcmSamples(this, samples);
        microphone.Faulted += exception =>
        {
            StopLiveOnlyMicrophone();
            _ = RepairChannelAsync(MeetingAudioChannel.Microphone, exception);
        };
        ResetMicrophoneAnchor();
        microphone.Start();
        _liveOnlyMicrophone = microphone;
        _micAvailable = true;
        _diskWarning = DriveFullWarning;
        _repairHost?.AddWarning(RecordingStoppedForSpaceWarning);
        _logService?.Info("Drive is full; the microphone continues for the transcript only.");
    }

    private void StopLiveOnlyMicrophone() => Interlocked.Exchange(ref _liveOnlyMicrophone, null)?.Dispose();

    private void OnSystemWriteStateChanged(object? sender, AudioWriteStateChangedEventArgs args)
    {
        _systemWriteFailed = args.Failure is not null;
        if (args.Failure is null)
        {
            _logService?.Info("Meeting system audio is being saved again.");
            return;
        }
        _logService?.Info($"Meeting system audio could not be saved; the transcript continues. category={args.Failure.GetType().Name}");
        _diskWarning = DriveFullWarning;
        _repairHost?.AddWarning(RecordingStoppedForSpaceWarning);
    }

    public Task AwaitHealthLoopAsync() => _healthLoop ?? Task.CompletedTask;

    public async Task CancelCaptureAsync()
    {
        try
        {
            if (_micCapture is not null)
            {
                await _micCapture.CancelAsync().ConfigureAwait(false);
            }
        }
        catch
        {
        }
        try
        {
            if (_systemCapture is not null)
            {
                await _systemCapture.CancelAsync().ConfigureAwait(false);
            }
        }
        catch
        {
        }
        await DisposeCaptureAsync(keepUnsecuredAudio: false).ConfigureAwait(false);
        _micAvailable = false;
        _systemAvailable = false;
    }

    public async Task CancelLiveAsync()
    {
        var rolling = Interlocked.Exchange(ref _rollingPreview, null);
        if (rolling is not null)
        {
            rolling.SnapshotChanged -= OnRollingSnapshot;
            rolling.Failed -= OnLiveTranscriptionFailed;
            await rolling.FinishAsync(cancel: true).ConfigureAwait(false);
        }
        var session = Interlocked.Exchange(ref _liveSession, null);
        if (session is null)
        {
            return;
        }
        session.SnapshotChanged -= OnLiveTranscriptSnapshot;
        session.Failed -= OnLiveTranscriptionFailed;
        session.Cancel();
        await session.DisposeAsync().ConfigureAwait(false);
    }

    public Task DisposeCaptureAsync(bool keepUnsecuredAudio = true)
    {
        StopLiveOnlyMicrophone();
        if (keepUnsecuredAudio && (_micCapture ?? (object?)_systemCapture) is not null && _repairHost?.Journal() is { } journal)
        {
            _persistence.HoldLiveCaptures(journal, MeetingAudioChannel.Microphone);
            _persistence.HoldLiveCaptures(journal, MeetingAudioChannel.System);
        }
        UnsubscribeCaptureEvents();
        _micCapture?.Dispose();
        _micCapture = null;
        _systemCapture?.Dispose();
        _systemCapture = null;
        return Task.CompletedTask;
    }

    private static AudioCaptureService CreateMicrophoneCapture(string sessionDirectory) => new(
        sessionDirectory,
        MeetingSessionJournalStore.MicrophoneCapturePrefix,
        cleanupInterruptedDictation: false);

    public async Task RepairChannelAsync(MeetingAudioChannel channel, Exception? failure)
    {
        if (Volatile.Read(ref _disposed) != 0 || _repairHost is null)
        {
            return;
        }
        var isMicrophone = channel == MeetingAudioChannel.Microphone;
        if (isMicrophone && Interlocked.Exchange(ref _repairingMicrophone, 1) != 0)
        {
            return;
        }
        await _repairGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            for (var completedAttempts = 0; ; completedAttempts++)
            {
                var peerAvailable = channel == MeetingAudioChannel.Microphone ? _systemAvailable : _micAvailable;
                var decision = MeetingCaptureRepairPolicy.Decide(completedAttempts, peerAvailable);
                if (decision.Action == MeetingCaptureRepairAction.ContinueDegraded)
                {
                    _repairHost.AddWarning($"{ChannelLabel(channel)} could not restart after {completedAttempts} attempts; the other channel is still recording.");
                    _repairHost.SaveState(MeetingSessionState.DegradedRecording, $"{channel}-repair-exhausted");
                    return;
                }
                if (decision.Action == MeetingCaptureRepairAction.PreserveForRecovery)
                {
                    await _repairHost.LifecycleGate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        if (_repairHost.IsRecording())
                        {
                            try
                            {
                                await CheckpointAllAsync().ConfigureAwait(false);
                            }
                            catch when (MeetingPersistenceBoundary.HasAudio(_repairHost.Journal()))
                            {
                            }
                            if (MeetingPersistenceBoundary.HasAudio(_repairHost.Journal()))
                            {
                                _repairHost.Transition(MeetingSessionTrigger.Interrupt, "both capture channels unavailable");
                                _repairHost.SaveState(MeetingSessionState.RecoverableInterruption, "capture-repair-exhausted");
                            }
                            else
                            {
                                _repairHost.Transition(MeetingSessionTrigger.Fail, "capture repair exhausted without audio");
                                _repairHost.SaveState(MeetingSessionState.Failed, "capture-repair-no-audio");
                            }
                        }
                    }
                    finally
                    {
                        _repairHost.LifecycleGate.Release();
                    }
                    return;
                }

                if (decision.Delay > TimeSpan.Zero)
                {
                    try
                    {
                        await Task.Delay(decision.Delay, _repairHost.LifecycleToken()).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }

                await _repairHost.LifecycleGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (!_repairHost.IsRecording() || _repairHost.Journal() is null)
                    {
                        return;
                    }
                    MarkChannelUnavailable(channel);
                    if (_repairHost.State() == MeetingSessionState.Recording)
                    {
                        _repairHost.Transition(MeetingSessionTrigger.Degrade, $"{channel} capture fault");
                    }
                    try
                    {
                        if (isMicrophone && await ContinueWithoutSavingAsync(failure).ConfigureAwait(false))
                        {
                            return;
                        }
                        if (isMicrophone)
                        {
                            await RestartMicrophoneAsync().ConfigureAwait(false);
                        }
                        else
                        {
                            await RestartSystemAudioAsync().ConfigureAwait(false);
                        }
                        _repairHost.AddWarning($"{ChannelLabel(channel)} recording was interrupted and restarted; a few words may be missing.");
                        UpdateRepairAttempts(channel, decision.Attempt);
                        TryRestoreHealthyState($"{channel} capture restarted");
                        _repairHost.SaveState(_repairHost.State(), null);
                        _repairHost.LogDiagnostic("capture-repaired");
                        return;
                    }
                    catch (Exception exception)
                    {
                        failure = exception;
                        UpdateRepairAttempts(channel, decision.Attempt);
                        _logService?.Info(
                            $"Meeting capture repair failed. channel={channel}; attempt={decision.Attempt}; category={exception.GetType().Name}");
                    }
                }
                finally
                {
                    _repairHost.LifecycleGate.Release();
                }
            }
        }
        finally
        {
            if (isMicrophone)
            {
                Volatile.Write(ref _repairingMicrophone, 0);
            }
            _repairGate.Release();
        }
    }

    private async Task<bool> ContinueWithoutSavingAsync(Exception? failure)
    {
        var journal = _repairHost?.Journal();
        if (journal is null || !MeetingDiskSpace.IsDiskFull(failure) ||
            MeetingDiskSpace.FreeBytes(_persistence.GetSessionDirectory(journal.SessionId)) >= MeetingDiskSpace.ResumeWritingBytes)
        {
            return false;
        }
        StartLiveOnlyMicrophone();
        await RetireMicrophoneAsync().ConfigureAwait(false);
        _repairHost!.SaveState(_repairHost.State(), "drive-full");
        return true;
    }

    private async Task RestartMicrophoneAsync()
    {
        var journal = _repairHost?.Journal() ?? throw new InvalidOperationException("Meeting journal is unavailable.");
        var previous = _micCapture;
        var held = _persistence.HoldLiveCaptures(journal, MeetingAudioChannel.Microphone);
        var previousStartedAtMs = ResetMicrophoneAnchor();
        UnsubscribeMicrophone(previous);
        var replacement = CreateMicrophoneCapture(_persistence.GetSessionDirectory(journal.SessionId));
        SubscribeMicrophone(replacement);
        try
        {
            await StartMicrophone(replacement, _microphoneName).ConfigureAwait(false);
        }
        catch
        {
            UnsubscribeMicrophone(replacement);
            replacement.Dispose();
            Interlocked.Exchange(ref _micPartStartedAtMs, previousStartedAtMs);
            throw;
        }
        Interlocked.CompareExchange(ref _micPartStartedAtMs, ElapsedMeetingMs(), NotStarted);
        _microphoneRecovery?.NoteCaptureStarted(DateTimeOffset.UtcNow);
        _micCapture = replacement;
        _micAvailable = true;
        if (previous is not null)
        {
            await SecureCaptureAsync(
                MeetingAudioChannel.Microphone,
                held,
                previousStartedAtMs,
                () => previous.StopAsync(keepLatestDictationAlias: false)).ConfigureAwait(false);
            previous.Dispose();
        }
    }

    private async Task RetireMicrophoneAsync()
    {
        var journal = _repairHost?.Journal();
        var previous = Interlocked.Exchange(ref _micCapture, null);
        if (journal is null || previous is null)
        {
            return;
        }
        UnsubscribeMicrophone(previous);
        var held = _persistence.HoldLiveCaptures(journal, MeetingAudioChannel.Microphone);
        await SecureCaptureAsync(
            MeetingAudioChannel.Microphone,
            held,
            NotStarted,
            () => previous.StopAsync(keepLatestDictationAlias: false)).ConfigureAwait(false);
        previous.Dispose();
    }

    private async Task RestartSystemAudioAsync()
    {
        var capture = _systemCapture ?? throw new InvalidOperationException("System audio capture is unavailable.");
        SystemAudioCaptureStartResult result;
        if (capture.IsRunning)
        {
            result = await capture.ReconnectAsync(_targetProcessId).ConfigureAwait(false);
        }
        else
        {
            Interlocked.Exchange(ref _systemPartStartedAtMs, ElapsedMeetingMs());
            result = await StartSystemAudio(capture, _targetProcessId, CancellationToken.None).ConfigureAwait(false);
        }
        _systemAvailable = true;
        UpdateSystemCaptureMode();
        if (!string.IsNullOrWhiteSpace(result.Warning))
        {
            _repairHost?.AddWarning(result.Warning);
        }
    }

    private void UpdateSystemCaptureMode()
    {
        if (_systemCapture?.CurrentMode?.ToString() is { } mode && _repairHost?.Journal() is { } journal &&
            journal.SystemCaptureMode != mode)
        {
            _repairHost.SetJournal(journal with { SystemCaptureMode = mode });
        }
    }

    public void WaitRepairGate() => _repairGate.Wait();
    public void ReleaseRepairGate() => _repairGate.Release();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _repairGate.Dispose();
    }

    internal static MeetingLiveTranscriptionResult MergeLiveResults(
        MeetingLiveTranscriptionResult? prior,
        MeetingLiveTranscriptionResult current)
    {
        if (prior is null)
        {
            return current;
        }
        var finiteGapEnds = prior.Gaps.Where(gap => gap.EndSample != long.MaxValue).Select(gap => gap.EndSample);
        var offset = prior.Committed.Select(segment => segment.EndSample).Concat(finiteGapEnds).DefaultIfEmpty(0).Max();
        var shiftedSegments = current.Committed.Select(segment => segment with
        {
            Id = $"resume_{prior.Committed.Count}_{segment.Id}",
            StartSample = segment.StartSample + offset,
            EndSample = segment.EndSample + offset
        });
        var shiftedGaps = current.Gaps.Select(gap => gap with
        {
            StartSample = gap.StartSample + offset,
            EndSample = gap.EndSample == long.MaxValue ? long.MaxValue : gap.EndSample + offset
        });
        return current with
        {
            Committed = prior.Committed.Concat(shiftedSegments).ToList(),
            Gaps = MeetingLiveTranscriptionSession.CoalesceGaps(prior.Gaps.Concat(shiftedGaps)),
            DroppedPackets = prior.DroppedPackets + current.DroppedPackets
        };
    }

    private async Task FinishLiveAsync()
    {
        var rolling = Interlocked.Exchange(ref _rollingPreview, null);
        if (rolling is not null)
        {
            FinishingTranscript?.Invoke();
            try { await rolling.FinishAsync().ConfigureAwait(false); }
            finally
            {
                rolling.SnapshotChanged -= OnRollingSnapshot;
                rolling.Failed -= OnLiveTranscriptionFailed;
            }
            _rollingGaps = rolling.Gaps;
            if (_liveSession is null)
            {
                // The meeting model transcribed the recording as it went, so that is the final
                // transcript (macOS does the same). Stop only repairs what it could not keep up with.
                _liveResult = RollingTranscriptOwnership.Build(_rollingCommitted, _rollingGaps, rolling.DroppedChunks, _transcription.ModelId);
                _logService?.Info($"Meeting transcript built during recording. segments={_liveResult.Committed.Count}; gaps={_liveResult.Gaps.Count}; skippedPieces={rolling.DroppedChunks}; transcriptLogged=false");
            }
            var rollingJournal = _repairHost?.Journal();
            if (rollingJournal is not null && _liveConfiguration?.OwnershipMode != LiveTranscriptOwnershipMode.UnifiedLiveAndFinal)
            {
                SaveLiveJournal(rollingJournal with { LiveTranscriptSegments = _rollingCommitted.ToList() });
            }
        }
        var session = Interlocked.Exchange(ref _liveSession, null);
        if (session is null)
        {
            return;
        }
        session.SnapshotChanged -= OnLiveTranscriptSnapshot;
        session.Failed -= OnLiveTranscriptionFailed;
        try
        {
            var current = await session.FinishAsync(CancellationToken.None).ConfigureAwait(false);
            _liveResult = MergeLiveResults(_liveResult, current);
            var journal = _repairHost?.Journal();
            if (journal is not null)
            {
                SaveLiveJournal(journal with
                {
                    LiveDroppedPacketCount = _liveResult.DroppedPackets,
                    LiveTranscriptGaps = _liveResult.Gaps.ToList(),
                    LiveTranscriptSegments = _liveResult.Committed.ToList()
                });
            }
            _logService?.Info($"Live transcription finalized. model={_liveResult.ModelId}; ownership={_liveResult.OwnershipMode}; segments={_liveResult.Committed.Count}; gaps={_liveResult.Gaps.Count}; dropped={_liveResult.DroppedPackets}; transcriptLogged=false");
        }
        finally
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void SaveLiveJournal(MeetingSessionJournal journal)
    {
        _repairHost?.SetJournal(journal);
        try
        {
            _persistence.Save(journal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logService?.Info($"Live transcript could not be saved to the journal. category={exception.GetType().Name}; transcriptLogged=false");
        }
    }

    private void SubscribeMicrophone(AudioCaptureService? capture)
    {
        if (capture is null) return;
        capture.RouteChanged += OnMicrophoneRouteChanged;
        capture.MetricsAvailable += OnAudioMetrics;
        capture.CaptureFaulted += OnCaptureFaulted;
        capture.LevelChanged += OnMicrophoneLevelChanged;
        capture.PcmSamplesAvailable += OnLivePcmSamples;
    }

    private void UnsubscribeMicrophone(AudioCaptureService? capture)
    {
        if (capture is null) return;
        capture.RouteChanged -= OnMicrophoneRouteChanged;
        capture.MetricsAvailable -= OnAudioMetrics;
        capture.CaptureFaulted -= OnCaptureFaulted;
        capture.LevelChanged -= OnMicrophoneLevelChanged;
        capture.PcmSamplesAvailable -= OnLivePcmSamples;
    }

    private void SubscribeCaptureEvents()
    {
        SubscribeMicrophone(_micCapture);
        if (_systemCapture is not null)
        {
            _systemCapture.WriteStateChanged += OnSystemWriteStateChanged;
            _systemCapture.RouteChanged += OnSystemRouteChanged;
            _systemCapture.MetricsAvailable += OnAudioMetrics;
            _systemCapture.CaptureFaulted += OnCaptureFaulted;
            _systemCapture.PcmSamplesAvailable += OnLivePcmSamples;
        }
    }

    private void UnsubscribeCaptureEvents()
    {
        UnsubscribeMicrophone(_micCapture);
        if (_systemCapture is not null)
        {
            _systemCapture.WriteStateChanged -= OnSystemWriteStateChanged;
            _systemCapture.RouteChanged -= OnSystemRouteChanged;
            _systemCapture.MetricsAvailable -= OnAudioMetrics;
            _systemCapture.CaptureFaulted -= OnCaptureFaulted;
            _systemCapture.PcmSamplesAvailable -= OnLivePcmSamples;
        }
    }

    private long ElapsedMeetingMs() => Math.Max(0, (long)(DateTime.Now - _startedAt).TotalMilliseconds);

    /// <summary>macOS screenAudioSink: the meeting's 16 kHz mic/system feed for screen-recording clips,
    /// positioned on the meeting clock (samples since the meeting started).</summary>
    public Action<float[], long, bool>? ScreenAudioSink { get; set; }

    public long ElapsedMeetingSamples => ElapsedMeetingMs() * 16;

    private void OnMicrophoneLevelChanged(object? sender, AudioLevelEventArgs e) =>
        LevelChanged?.Invoke(this, e);

    private void OnLivePcmSamples(object? sender, LivePcmSamplesEventArgs e)
    {
        if (!IsQuietFilledIn(e))
        {
            EndSuggestions.ObserveAudio(e.Channel, e.Samples, DateTimeOffset.UtcNow);
        }
        _liveSession?.TryEnqueue(e);
        if (e.Channel == LiveTranscriptChannel.System)
        {
            SystemPcmSamplesAvailable?.Invoke(e.Samples);
        }
        var meetingSample = e.StartSample + (e.Channel == LiveTranscriptChannel.Microphone
            ? MicrophoneOffsetMs(e)
            : Math.Max(0, Interlocked.Read(ref _systemPartStartedAtMs))) * 16;
        _rollingPreview?.Feed(new LivePcmSamplesEventArgs(e.Channel, e.Samples, meetingSample));
        ScreenAudioSink?.Invoke(e.Samples, meetingSample, e.Channel == LiveTranscriptChannel.Microphone);
    }

    private static bool IsQuietFilledIn(LivePcmSamplesEventArgs packet) =>
        packet.Channel == LiveTranscriptChannel.System && !packet.Samples.AsSpan().ContainsAnyExcept(0f);

    private long MicrophoneOffsetMs(LivePcmSamplesEventArgs packet)
    {
        var arrivedOffsetMs = Math.Max(0, ElapsedMeetingMs() - ((packet.StartSample + packet.Samples.Length) / 16));
        var anchor = Interlocked.CompareExchange(ref _micPartStartedAtMs, arrivedOffsetMs, NotStarted);
        if (anchor == NotStarted) return arrivedOffsetMs;
        if (Interlocked.Exchange(ref _micRouteAnchorPending, 0) != 0 && arrivedOffsetMs > anchor + RouteAnchorToleranceMs)
        {
            Interlocked.Exchange(ref _micLiveShiftMs, arrivedOffsetMs - anchor);
        }
        return anchor + Interlocked.Read(ref _micLiveShiftMs);
    }

    private void OnLiveTranscriptSnapshot(object? sender, LiveTranscriptSnapshot snapshot)
    {
        EndSuggestions.ObserveTranscript(snapshot, DateTimeOffset.UtcNow);
        lock (_liveCheckpointGate)
        {
            _pendingLiveCheckpoint = snapshot.Committed;
        }
        if (Interlocked.Exchange(ref _liveCheckpointScheduled, 1) == 0)
        {
            _ = Task.Run(FlushLiveCheckpointAsync);
        }
        LiveTranscriptChanged?.Invoke(this, snapshot);
    }

    private async Task FlushLiveCheckpointAsync()
    {
        var host = _repairHost;
        if (host is null)
        {
            return;
        }
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            await host.LifecycleGate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        try
        {
            Interlocked.Exchange(ref _liveCheckpointScheduled, 0);
            IReadOnlyList<LiveTranscriptSegment>? pending;
            lock (_liveCheckpointGate)
            {
                pending = _pendingLiveCheckpoint;
                _pendingLiveCheckpoint = null;
            }
            var journal = host.Journal();
            if (pending is null || journal is null || pending.Count <= journal.LiveTranscriptSegments.Count)
            {
                return;
            }
            journal = journal with { LiveTranscriptSegments = pending.ToList() };
            _persistence.Save(journal);
            host.SetJournal(journal);
        }
        catch (Exception exception)
        {
            _logService?.Info($"Live transcript checkpoint failed. category={exception.GetType().Name}; transcriptLogged=false");
        }
        finally
        {
            host.LifecycleGate.Release();
        }
    }

    private void OnLiveTranscriptionFailed(object? sender, Exception exception)
    {
        _repairHost?.AddWarning("Live transcription stopped; retained audio remains available for final transcription and measured gap recovery.");
        _logService?.Info($"Live transcription stopped. category={exception.GetType().Name}; transcriptLogged=false");
        LiveTranscriptionFailed?.Invoke(this, exception);
    }

    private void OnAudioMetrics(object? sender, MeetingAudioMetrics metrics)
    {
        Levels.Note(metrics.Channel, metrics.Rms);
        _healthMonitor?.Note(metrics);
    }

    private void OnMicrophoneRouteChanged(object? sender, AudioRouteChangedEventArgs args)
    {
        if (args.Kind == AudioRouteChangeKind.Failed)
        {
            _ = RepairChannelAsync(MeetingAudioChannel.Microphone, args.Exception);
            return;
        }
        _repairHost?.AddWarning(args.Message);
        if (args.Kind == AudioRouteChangeKind.Recovered)
        {
            _micAvailable = true;
            TryRestoreHealthyState("microphone route recovered");
        }
        Volatile.Write(ref _micRouteAnchorPending, 1);
    }

    private void OnSystemRouteChanged(object? sender, AudioRouteChangedEventArgs args)
    {
        if (args.Kind == AudioRouteChangeKind.Failed)
        {
            _ = RepairChannelAsync(MeetingAudioChannel.System, args.Exception);
            return;
        }
        _repairHost?.AddWarning(args.Message);
        if (args.Kind == AudioRouteChangeKind.Recovered)
        {
            _systemAvailable = true;
            UpdateSystemCaptureMode();
            TryRestoreHealthyState("system route recovered");
        }
    }

    private void OnCaptureFaulted(object? sender, CaptureFaultedEventArgs args) =>
        _ = RepairChannelAsync(args.Channel, args.Exception);

    private void MarkChannelUnavailable(MeetingAudioChannel channel)
    {
        if (channel == MeetingAudioChannel.Microphone)
        {
            _micAvailable = false;
        }
        else
        {
            _systemAvailable = false;
        }
    }

    private void UpdateRepairAttempts(MeetingAudioChannel channel, int attempts)
    {
        var journal = _repairHost?.Journal();
        if (journal is null)
        {
            return;
        }
        journal = channel == MeetingAudioChannel.Microphone
            ? journal with { MicrophoneRepairAttempts = attempts }
            : journal with { SystemRepairAttempts = attempts };
        _repairHost?.SetJournal(journal);
    }

    private void TryRestoreHealthyState(string reason)
    {
        var host = _repairHost;
        if (_micAvailable && _systemAvailable && _healthMonitor?.Evaluate(DateTimeOffset.UtcNow).IsDegraded != true && host?.State() == MeetingSessionState.DegradedRecording)
        {
            host.TryTransition(MeetingSessionTrigger.Recover, reason);
        }
    }

    private static string ChannelLabel(MeetingAudioChannel channel) =>
        channel == MeetingAudioChannel.Microphone ? "Microphone" : "System audio";
}
