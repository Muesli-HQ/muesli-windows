namespace Muesli.Windows.Core.Services;

public static class DictationFeedback
{
    public const string NothingHeard = "Didn't catch that";
    public const string GraphicsCardReset = "Graphics card was reset. Restart muesli for full speed.";
    private const string HoldHintStart = "Hold ";
    private const string HoldHintEnd = " while you speak";

    public static string HoldHint(string keyLabel) => HoldHintStart + keyLabel.Trim() + HoldHintEnd;

    public static bool IsNotice(string? status) =>
        status is not null &&
        (status is NothingHeard or GraphicsCardReset ||
         (status.StartsWith(HoldHintStart, StringComparison.Ordinal) && status.EndsWith(HoldHintEnd, StringComparison.Ordinal)));
}

public sealed class HoldHintThrottle(TimeProvider? clock = null)
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private long? _lastShown;

    public bool TryShow()
    {
        var now = _clock.GetTimestamp();
        if (_lastShown is { } shown && _clock.GetElapsedTime(shown, now) < Interval) return false;
        _lastShown = now;
        return true;
    }
}
