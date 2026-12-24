namespace Muesli.Windows.Services;

public enum MeetingConnectivity
{
    Unknown,
    Online,
    Offline
}

public enum MeetingCallActivity
{
    Unknown,
    Active,
    Listening,
    Idle
}

public sealed class MeetingAutoStopFacts
{
    public static readonly TimeSpan OnlineGrace = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan OfflineGrace = TimeSpan.FromMinutes(8);
    public static readonly TimeSpan ReconnectGrace = TimeSpan.FromSeconds(60);

    private MeetingConnectivity _connectivity;
    private DateTimeOffset? _reconnectedAt;
    private DateTimeOffset? _idleSince;
    private bool _wasOffline;
    private bool _interruptedWhileIdle;

    public bool CallObserved { get; private set; }

    public void ObserveConnectivity(MeetingConnectivity connectivity, DateTimeOffset now)
    {
        if (connectivity == MeetingConnectivity.Offline)
        {
            _wasOffline = true;
            _interruptedWhileIdle |= _idleSince is not null;
        }
        else if (connectivity == MeetingConnectivity.Online && _wasOffline)
        {
            _wasOffline = false;
            _reconnectedAt = now;
        }
        _connectivity = connectivity;
    }

    public void ObserveCall(MeetingCallActivity activity, DateTimeOffset now)
    {
        CallObserved |= activity == MeetingCallActivity.Active;
        if (activity != MeetingCallActivity.Idle)
        {
            RequireFreshGrace();
            return;
        }
        if (!CallObserved || _idleSince is not null)
        {
            return;
        }
        _idleSince = now;
        _interruptedWhileIdle = _connectivity == MeetingConnectivity.Offline ||
            _reconnectedAt is { } reconnected && now - reconnected <= ReconnectGrace;
    }

    public bool ShouldStop(DateTimeOffset now)
    {
        if (_idleSince is not { } idleSince || _connectivity == MeetingConnectivity.Unknown)
        {
            return false;
        }
        if (_connectivity == MeetingConnectivity.Offline)
        {
            return now - idleSince >= OfflineGrace;
        }
        if (_interruptedWhileIdle && !(_reconnectedAt is { } reconnected && now - reconnected >= ReconnectGrace))
        {
            return false;
        }
        return now - idleSince >= OnlineGrace;
    }

    public void RequireFreshGrace()
    {
        _idleSince = null;
        _interruptedWhileIdle = false;
    }
}
