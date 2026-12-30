namespace Muesli.Windows.Services;

/// <summary>
/// Keeps the meeting detector running exactly while its setting is on. Every settings save reports
/// the setting here, whichever surface saved it; only a real change starts or stops the detector.
/// </summary>
public sealed class MeetingDetectionSwitch(Action start, Action stop)
{
    private bool _isOn;

    /// <summary>Call from one thread. A start or stop that throws is tried again on the next call.</summary>
    public void Apply(bool enabled)
    {
        if (enabled == _isOn) return;
        if (enabled) start();
        else stop();
        _isOn = enabled;
    }
}
