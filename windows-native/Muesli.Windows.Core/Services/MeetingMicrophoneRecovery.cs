namespace Muesli.Windows.Services;

public sealed class MeetingMicrophoneRecovery
{
    public static readonly TimeSpan StalledAfter = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan AttemptCooldown = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan SustainedHealthy = TimeSpan.FromSeconds(10);
    public const int MaximumAttemptsPerEpisode = 3;

    private DateTimeOffset _capturingSince;
    private DateTimeOffset? _healthySince;
    private DateTimeOffset? _lastAttempt;
    private int _attempts;

    public MeetingMicrophoneRecovery(DateTimeOffset capturingSince) => _capturingSince = capturingSince;

    public void NoteCaptureStarted(DateTimeOffset now) => _capturingSince = now;

    public bool ShouldRestart(MeetingChannelHealthSnapshot microphone, bool mutedByUser, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(microphone);
        var lastDelivery = microphone.LastCallbackAt is { } callback && callback > _capturingSince ? callback : _capturingSince;
        var stalled = now - lastDelivery >= StalledAfter;
        var neverHeard = microphone.LastSignalAt is null && microphone.Health == MeetingChannelHealth.Silent && !mutedByUser;
        if (!stalled && !neverHeard)
        {
            _healthySince ??= now;
            if (now - _healthySince >= SustainedHealthy)
            {
                _attempts = 0;
            }
            return false;
        }

        _healthySince = null;
        if (_attempts >= MaximumAttemptsPerEpisode || _lastAttempt is { } last && now - last < AttemptCooldown)
        {
            return false;
        }
        _attempts++;
        _lastAttempt = now;
        return true;
    }
}

public sealed class MeetingHealthWarningTracker
{
    public static readonly TimeSpan LastingAfter = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly Dictionary<string, TimeSpan> _activeFor = new(StringComparer.Ordinal);
    private IReadOnlyList<string> _active = [];
    private DateTimeOffset? _lastObservedAt;

    public IReadOnlyList<string> Active
    {
        get { lock (_gate) return _active; }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _active = [];
            _activeFor.Clear();
            _lastObservedAt = null;
        }
    }

    public IReadOnlyList<string> Observe(IReadOnlyList<string> warnings, DateTimeOffset now)
    {
        lock (_gate)
        {
            var elapsed = _lastObservedAt is { } last && now > last ? now - last : TimeSpan.Zero;
            _lastObservedAt = now;
            var lasting = new List<string>();
            foreach (var warning in warnings.Where(warning => _active.Contains(warning, StringComparer.Ordinal)))
            {
                var before = _activeFor.GetValueOrDefault(warning);
                var after = before + elapsed;
                _activeFor[warning] = after;
                if (before < LastingAfter && after >= LastingAfter)
                {
                    lasting.Add(warning);
                }
            }
            _active = warnings.ToArray();
            return lasting;
        }
    }
}
