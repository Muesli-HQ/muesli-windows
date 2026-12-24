namespace Muesli.Windows.Services;

internal enum SystemAudioRouteAction
{
    Keep,
    UseAudibleEndpoint
}

internal sealed class SystemAudioRouteWatchdog
{
    private static readonly TimeSpan EndpointPatience = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ProcessPatience = TimeSpan.FromSeconds(30);
    private const int AudibleChecksNeeded = 3;

    private readonly TimeSpan _startedAt;
    private readonly bool _followsProcess;
    private bool _heardSignal;
    private int _audibleElsewhere;

    public SystemAudioRouteWatchdog(bool followsProcess, TimeSpan startedAt)
    {
        _followsProcess = followsProcess;
        _startedAt = startedAt;
    }

    public bool IsSettled => _heardSignal;

    public void NoteSignal() => _heardSignal = true;

    public SystemAudioRouteAction Check(string currentDeviceId, IReadOnlyList<string> audibleEndpointIds, TimeSpan now)
    {
        if (_heardSignal || now - _startedAt < (_followsProcess ? ProcessPatience : EndpointPatience))
        {
            return SystemAudioRouteAction.Keep;
        }
        var audibleElsewhere = audibleEndpointIds.Count > 0 &&
                               !audibleEndpointIds.Contains(currentDeviceId, StringComparer.OrdinalIgnoreCase);
        _audibleElsewhere = audibleElsewhere ? _audibleElsewhere + 1 : 0;
        if (_audibleElsewhere < AudibleChecksNeeded)
        {
            return SystemAudioRouteAction.Keep;
        }
        _audibleElsewhere = 0;
        return SystemAudioRouteAction.UseAudibleEndpoint;
    }
}

public static class SystemAudioRouteRecoveryPolicy
{
    public static bool ShouldRotate(string currentDeviceId, AudioEndpointChange change) => change.Kind switch
    {
        AudioEndpointChangeKind.DefaultChanged => !string.Equals(change.DeviceId, currentDeviceId, StringComparison.OrdinalIgnoreCase),
        AudioEndpointChangeKind.Removed => change.DeviceId.Equals(currentDeviceId, StringComparison.OrdinalIgnoreCase),
        AudioEndpointChangeKind.StateChanged =>
            change.DeviceId.Equals(currentDeviceId, StringComparison.OrdinalIgnoreCase) &&
            change.State is NAudio.CoreAudioApi.DeviceState.Disabled
                or NAudio.CoreAudioApi.DeviceState.NotPresent
                or NAudio.CoreAudioApi.DeviceState.Unplugged,
        _ => false
    };
}
