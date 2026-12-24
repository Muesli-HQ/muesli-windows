using System.Diagnostics;
using System.IO;
using NAudio.Wave;

namespace Muesli.Windows.Services;

public enum SystemAudioCaptureMode
{
    ProcessTreeLoopback,
    EndpointLoopback
}

public sealed record SystemAudioCaptureStartResult(
    SystemAudioCaptureMode Mode,
    int? TargetProcessId,
    bool UsedFallback,
    string? Warning,
    string EndpointName);

public sealed class SystemAudioCaptureService : IDisposable
{
    private const float SignalPeak = 0.0001f;
    private const float ClippedSample = 0.98f;
    private const int RouteCheckTicks = 8;
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan SourceStopTimeout = TimeSpan.FromSeconds(3);

    private readonly string _captureDirectory;
    private readonly string _segmentPrefix;
    private readonly ISystemAudioDevices _devices;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly List<string> _deviceNames = [];
    private readonly List<string> _deviceIds = [];
    private MeetingAlignedTrack? _track;
    private RouteSession? _session;
    private SystemAudioRouteWatchdog? _watchdog;
    private System.Threading.Timer? _ticker;
    private DateTimeOffset _startedAt;
    private long _sampleCount;
    private double _sumSquares;
    private float _peak;
    private int _ticks;
    private int _ticking;
    private int _disposed;

    public SystemAudioCaptureService(
        string? captureDirectory = null,
        string? segmentPrefix = null)
        : this(captureDirectory, segmentPrefix, new WindowsSystemAudioDevices())
    {
    }

    internal SystemAudioCaptureService(
        string? captureDirectory,
        string? segmentPrefix,
        ISystemAudioDevices devices)
    {
        _captureDirectory = Path.GetFullPath(captureDirectory ?? DefaultCaptureDirectory());
        Directory.CreateDirectory(_captureDirectory);
        _segmentPrefix = string.IsNullOrWhiteSpace(segmentPrefix)
            ? MeetingSessionJournalStore.SystemCapturePrefix
            : segmentPrefix;
        _devices = devices;
        _devices.EndpointChanged += OnEndpointChanged;
    }

    public SystemAudioCaptureMode? CurrentMode { get; private set; }
    public bool IsRunning => _track is not null;
    public event EventHandler<AudioRouteChangedEventArgs>? RouteChanged;
    public event EventHandler<MeetingAudioMetrics>? MetricsAvailable;
    public event EventHandler<CaptureFaultedEventArgs>? CaptureFaulted;
    public event EventHandler<LivePcmSamplesEventArgs>? PcmSamplesAvailable;
    public event EventHandler<AudioWriteStateChangedEventArgs>? WriteStateChanged;

    /// <summary>Shown when the meeting app could not be recorded on its own.</summary>
    public const string MeetingAppAudioFallbackWarning =
        "Muesli couldn't record the meeting app on its own, so it recorded all sound from this computer. Other sounds may be included.";

    public async Task<SystemAudioCaptureStartResult> StartAsync(
        int? targetProcessId = null,
        CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await StopAndCleanupUnderGateAsync().ConfigureAwait(false);
            _startedAt = DateTimeOffset.UtcNow;
            _sampleCount = 0;
            _sumSquares = 0;
            _peak = 0;
            _deviceNames.Clear();
            _deviceIds.Clear();
            _track = new MeetingAlignedTrack(
                NewSegmentPath,
                new AlignedTrackOutput(OnTrackAudio, OnWriteFailed, OnWriteResumed, HasRoomToWrite),
                Stopwatch.GetTimestamp());
            try
            {
                var result = await OpenRouteUnderGateAsync(targetProcessId, cancellationToken).ConfigureAwait(false);
                _ticker = new System.Threading.Timer(_ => OnTick(), null, TickInterval, TickInterval);
                return result;
            }
            catch
            {
                await StopAndCleanupUnderGateAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task<SystemAudioCaptureStartResult> ReconnectAsync(
        int? targetProcessId = null,
        CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_track is null)
            {
                throw new InvalidOperationException("System audio capture is not running.");
            }
            await CloseSessionUnderGateAsync().ConfigureAwait(false);
            return await OpenRouteUnderGateAsync(targetProcessId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task<CapturedAudio> StopAsync()
    {
        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            StopTicker();
            await CloseSessionUnderGateAsync().ConfigureAwait(false);
            var track = _track ?? throw new InvalidOperationException("System audio capture has no recoverable segment.");
            _track = null;
            CurrentMode = null;
            var paths = track.Finish();
            return new CapturedAudio(
                paths[0],
                paths[0],
                paths,
                paths.Sum(path => File.Exists(path) ? new FileInfo(path).Length : 0),
                Math.Max(1, (int)(DateTimeOffset.UtcNow - _startedAt).TotalMilliseconds),
                _sampleCount == 0 ? 0 : Math.Sqrt(_sumSquares / _sampleCount),
                _peak,
                string.Join(" -> ", _deviceNames.Distinct(StringComparer.OrdinalIgnoreCase)),
                string.Join(" -> ", _deviceIds.Distinct(StringComparer.OrdinalIgnoreCase)),
                paths.Count,
                preparation: "system audio written as 16 kHz mono on the meeting clock");
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task CancelAsync()
    {
        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopAndCleanupUnderGateAsync().ConfigureAwait(false);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _devices.EndpointChanged -= OnEndpointChanged;
        _operationGate.Wait();
        try
        {
            StopAndCleanupUnderGateAsync().GetAwaiter().GetResult();
        }
        finally
        {
            _operationGate.Release();
            _operationGate.Dispose();
            _devices.Dispose();
        }
    }

    private async Task<SystemAudioCaptureStartResult> OpenRouteUnderGateAsync(
        int? targetProcessId,
        CancellationToken cancellationToken)
    {
        if (targetProcessId is > 0 && _devices.InspectProcess(targetProcessId).CanAttempt)
        {
            try
            {
                var process = await StartSessionUnderGateAsync(
                    _devices.OpenProcess(targetProcessId.Value),
                    SystemAudioCaptureMode.ProcessTreeLoopback,
                    cancellationToken).ConfigureAwait(false);
                return new SystemAudioCaptureStartResult(
                    SystemAudioCaptureMode.ProcessTreeLoopback,
                    targetProcessId,
                    false,
                    null,
                    process.DeviceName);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
            }
        }

        var endpoint = await StartSessionUnderGateAsync(
            _devices.OpenEndpoint(),
            SystemAudioCaptureMode.EndpointLoopback,
            cancellationToken).ConfigureAwait(false);
        return new SystemAudioCaptureStartResult(
            SystemAudioCaptureMode.EndpointLoopback,
            targetProcessId,
            targetProcessId is > 0,
            targetProcessId is > 0 ? MeetingAppAudioFallbackWarning : null,
            endpoint.DeviceName);
    }

    private async Task<SystemCaptureRoute> StartSessionUnderGateAsync(
        SystemCaptureRoute route,
        SystemAudioCaptureMode mode,
        CancellationToken cancellationToken)
    {
        var session = new RouteSession(
            route,
            _track ?? throw new InvalidOperationException("System audio capture is not running."),
            exception => CaptureFaulted?.Invoke(
                this,
                new CaptureFaultedEventArgs(MeetingAudioChannel.System, exception)));
        try
        {
            await route.Source.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await session.StopAsync().ConfigureAwait(false);
            throw;
        }
        _watchdog = new SystemAudioRouteWatchdog(
            mode == SystemAudioCaptureMode.ProcessTreeLoopback,
            Stopwatch.GetElapsedTime(0));
        _deviceNames.Add(route.DeviceName);
        _deviceIds.Add(route.DeviceId);
        CurrentMode = mode;
        Volatile.Write(ref _session, session);
        return route;
    }

    private async Task CloseSessionUnderGateAsync()
    {
        var session = Interlocked.Exchange(ref _session, null);
        if (session is not null)
        {
            await session.StopAsync().ConfigureAwait(false);
        }
    }

    private void OnTrackAudio(float[] samples, long startSample, bool silent)
    {
        var peak = 0f;
        var clipped = 0;
        double sumSquares = 0;
        foreach (var sample in samples)
        {
            var absolute = Math.Abs(sample);
            peak = Math.Max(peak, absolute);
            if (absolute >= ClippedSample) clipped++;
            sumSquares += sample * sample;
        }
        _sampleCount += samples.Length;
        _sumSquares += sumSquares;
        _peak = Math.Max(_peak, peak);
        if (peak > SignalPeak) _watchdog?.NoteSignal();
        MetricsAvailable?.Invoke(this, new MeetingAudioMetrics(
            MeetingAudioChannel.System,
            DateTimeOffset.UtcNow,
            samples.Length,
            Math.Sqrt(sumSquares / samples.Length),
            peak,
            clipped));
        PcmSamplesAvailable?.Invoke(this, new LivePcmSamplesEventArgs(LiveTranscriptChannel.System, samples, startSample));
    }

    private void OnWriteFailed(Exception exception) =>
        WriteStateChanged?.Invoke(this, new AudioWriteStateChangedEventArgs(MeetingAudioChannel.System, exception));

    private void OnWriteResumed() =>
        WriteStateChanged?.Invoke(this, new AudioWriteStateChangedEventArgs(MeetingAudioChannel.System, null));

    private bool HasRoomToWrite() => MeetingDiskSpace.FreeBytes(_captureDirectory) >= MeetingDiskSpace.ResumeWritingBytes;

    private void OnTick()
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _ticking, 1) != 0)
        {
            return;
        }
        try
        {
            var session = Volatile.Read(ref _session);
            var now = Stopwatch.GetTimestamp();
            if (session is null || !session.HasQueuedAudio)
            {
                _track?.FillQuiet(now, session?.LastCallbackAt ?? 0);
            }
            if (++_ticks % RouteCheckTicks == 0 &&
                session is not null &&
                _watchdog is { IsSettled: false } watchdog &&
                watchdog.Check(session.Route.DeviceId, _devices.AudibleEndpointIds(), Stopwatch.GetElapsedTime(0)) ==
                SystemAudioRouteAction.UseAudibleEndpoint)
            {
                _ = Task.Run(() => FollowAudibleEndpointAsync(session));
            }
        }
        catch (Exception exception)
        {
            CaptureFaulted?.Invoke(this, new CaptureFaultedEventArgs(MeetingAudioChannel.System, exception));
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    private void OnEndpointChanged(AudioEndpointChange change)
    {
        if (Volatile.Read(ref _disposed) != 0 || CurrentMode != SystemAudioCaptureMode.EndpointLoopback)
        {
            return;
        }
        _ = Task.Run(() => RecoverEndpointRouteAsync(change));
    }

    private Task RecoverEndpointRouteAsync(AudioEndpointChange change) => SwitchEndpointAsync(
        current => SystemAudioRouteRecoveryPolicy.ShouldRotate(current.Route.DeviceId, change) &&
                   !string.Equals(_devices.DefaultEndpointId(), current.Route.DeviceId, StringComparison.OrdinalIgnoreCase),
        endpointId: null,
        "Windows output route changed. System-audio capture continued on the new output.");

    private Task FollowAudibleEndpointAsync(RouteSession silent) => SwitchEndpointAsync(
        current => ReferenceEquals(current, silent),
        _devices.AudibleEndpointIds().FirstOrDefault(),
        silent.Route.DeviceId.StartsWith("pid:", StringComparison.Ordinal)
            ? MeetingAppAudioFallbackWarning
            : "Windows is playing sound on a different output, so system-audio capture moved to it.");

    private async Task SwitchEndpointAsync(Func<RouteSession, bool> shouldSwitch, string? endpointId, string message)
    {
        try
        {
            await _operationGate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        try
        {
            var current = _session;
            if (current is null || _track is null || !shouldSwitch(current))
            {
                return;
            }

            var previousName = current.Route.DeviceName;
            await CloseSessionUnderGateAsync().ConfigureAwait(false);
            try
            {
                var replacement = await StartSessionUnderGateAsync(
                    _devices.OpenEndpoint(endpointId),
                    SystemAudioCaptureMode.EndpointLoopback,
                    CancellationToken.None).ConfigureAwait(false);
                RouteChanged?.Invoke(this, new AudioRouteChangedEventArgs(
                    AudioRouteChangeKind.Recovered,
                    previousName,
                    replacement.DeviceName,
                    message));
            }
            catch (Exception exception)
            {
                RouteChanged?.Invoke(this, new AudioRouteChangedEventArgs(
                    AudioRouteChangeKind.Failed,
                    previousName,
                    "unavailable",
                    "System-audio output route changed and capture could not restart.",
                    exception));
            }
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private void StopTicker()
    {
        var ticker = Interlocked.Exchange(ref _ticker, null);
        ticker?.Dispose();
    }

    private async Task StopAndCleanupUnderGateAsync()
    {
        StopTicker();
        await CloseSessionUnderGateAsync().ConfigureAwait(false);
        var track = _track;
        _track = null;
        CurrentMode = null;
        if (track is null)
        {
            return;
        }
        foreach (var path in track.Finish())
        {
            CapturedAudio.TryDelete(path);
        }
    }

    private string NewSegmentPath() => Path.Combine(
        _captureDirectory,
        $"{_segmentPrefix}{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}.wav");

    private static string DefaultCaptureDirectory() =>
        Muesli.Windows.Core.Profiles.MuesliProfilePaths.Current().CaptureDirectory;

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private sealed class RouteSession
    {
        private readonly MeetingAlignedTrack _track;
        private readonly Action<Exception> _captureFaulted;
        private readonly CaptureBufferPump _pump;
        private byte[] _framed = [];
        private long _queued;
        private long _lastCallbackAt;
        private int _stopping;

        public RouteSession(SystemCaptureRoute route, MeetingAlignedTrack track, Action<Exception> captureFaulted)
        {
            Route = route;
            _track = track;
            _captureFaulted = captureFaulted;
            _pump = new CaptureBufferPump(Consume, captureFaulted);
            route.Source.DataAvailable += OnDataAvailable;
            route.Source.RecordingStopped += OnRecordingStopped;
        }

        public SystemCaptureRoute Route { get; }
        public bool HasQueuedAudio => Interlocked.Read(ref _queued) > 0;
        public long LastCallbackAt => Interlocked.Read(ref _lastCallbackAt);

        public async Task StopAsync()
        {
            if (Interlocked.Exchange(ref _stopping, 1) != 0)
            {
                await _pump.DrainAsync().ConfigureAwait(false);
                return;
            }
            await AudioCaptureService.ContainEngineCallAsync(
                () => Task.Run(Route.Source.StopAsync).WaitAsync(SourceStopTimeout)).ConfigureAwait(false);
            Route.Source.DataAvailable -= OnDataAvailable;
            Route.Source.RecordingStopped -= OnRecordingStopped;
            await _pump.DrainAsync().ConfigureAwait(false);
            _ = Task.Run(() => AudioCaptureService.ContainEngineCallAsync(() =>
            {
                Route.Source.Dispose();
                return Task.CompletedTask;
            }));
        }

        private void OnDataAvailable(object? sender, WaveInEventArgs args)
        {
            if (args.BytesRecorded <= 0) return;
            var arrivedAt = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref _lastCallbackAt, arrivedAt);
            var count = args.BytesRecorded + sizeof(long);
            if (_framed.Length < count) _framed = new byte[count];
            Buffer.BlockCopy(args.Buffer, 0, _framed, 0, args.BytesRecorded);
            BitConverter.TryWriteBytes(_framed.AsSpan(args.BytesRecorded), arrivedAt);
            Interlocked.Increment(ref _queued);
            if (!_pump.Offer(_framed, count)) Interlocked.Decrement(ref _queued);
        }

        private void Consume(byte[] buffer, int count)
        {
            try
            {
                var audioBytes = count - sizeof(long);
                _track.Accept(buffer, audioBytes, Route.Source.WaveFormat, BitConverter.ToInt64(buffer, audioBytes));
            }
            finally
            {
                Interlocked.Decrement(ref _queued);
            }
        }

        private void OnRecordingStopped(object? sender, StoppedEventArgs args)
        {
            if (Volatile.Read(ref _stopping) != 0) return;
            var exception = args.Exception ?? new InvalidOperationException("System-audio capture stopped unexpectedly.");
            _ = Task.Run(async () =>
            {
                await _pump.DrainAsync().ConfigureAwait(false);
                _captureFaulted(exception);
            });
        }
    }
}

public sealed class AudioWriteStateChangedEventArgs(MeetingAudioChannel channel, Exception? failure) : EventArgs
{
    public MeetingAudioChannel Channel { get; } = channel;
    public Exception? Failure { get; } = failure;
}
