namespace Muesli.Windows.Services;

public sealed class MeetingAutoStopObserver : IDisposable
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan ObservationGap = TimeSpan.FromSeconds(30);

    private readonly Func<MeetingCallActivity> _readCall;
    private readonly Func<MeetingConnectivity> _readConnectivity;
    private readonly Func<bool> _isWatching;
    private readonly Func<bool> _tryStop;
    private readonly CancellationTokenSource _cancellation = new();
    private MeetingAutoStopFacts _facts = new();
    private DateTimeOffset? _lastPollAt;

    public MeetingAutoStopObserver(
        Func<MeetingCallActivity> readCall,
        Func<MeetingConnectivity> readConnectivity,
        Func<bool> isWatching,
        Func<bool> tryStop)
    {
        _readCall = readCall;
        _readConnectivity = readConnectivity;
        _isWatching = isWatching;
        _tryStop = tryStop;
    }

    public bool HasObservedCall => Volatile.Read(ref _facts).CallObserved;

    public void Start()
    {
        var cancellation = _cancellation.Token;
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(PollInterval);
            try
            {
                while (!Poll(DateTimeOffset.UtcNow))
                {
                    await timer.WaitForNextTickAsync(cancellation).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, cancellation);
    }

    internal bool Poll(DateTimeOffset now)
    {
        var continuous = _lastPollAt is { } last && now - last <= ObservationGap;
        _lastPollAt = now;
        if (!_isWatching())
        {
            Volatile.Write(ref _facts, new MeetingAutoStopFacts());
            return false;
        }
        if (!continuous)
        {
            Volatile.Write(ref _facts, new MeetingAutoStopFacts());
        }
        _facts.ObserveConnectivity(_readConnectivity(), now);
        _facts.ObserveCall(_readCall(), now);
        if (_cancellation.IsCancellationRequested || !_facts.ShouldStop(now))
        {
            return false;
        }
        if (_tryStop())
        {
            return true;
        }
        _facts.RequireFreshGrace();
        return false;
    }

    public void Dispose() => _cancellation.Cancel();
}
