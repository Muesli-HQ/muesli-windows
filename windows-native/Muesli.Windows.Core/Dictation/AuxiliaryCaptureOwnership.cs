namespace Muesli.Windows.Services;

/// <summary>
/// Tracks the setup test or planner request that owns a non-persisting recording.
/// Begin, stop and interruption run on the serialized dictation queue. A callback can
/// reach the UI later, so take it from the recording that actually ended.
/// </summary>
public sealed class AuxiliaryCaptureOwnership
{
    private sealed record Capture(object Owner, Action<string?> Interrupted);
    private volatile Capture? _current;

    public bool IsActive => _current is not null;

    public bool IsOwnedBy(object owner) =>
        _current is { } capture && ReferenceEquals(capture.Owner, owner);

    public void Begin(object owner, Action<string?> interrupted)
    {
        if (IsActive) throw new InvalidOperationException("Another auxiliary recording is active.");
        _current = new Capture(owner, interrupted);
    }

    public bool TryEnd(object owner)
    {
        if (!IsOwnedBy(owner)) return false;
        _current = null;
        return true;
    }

    public Action? Interrupt(string? failure)
    {
        var capture = _current;
        _current = null;
        return capture is null ? null : () => capture.Interrupted(failure);
    }
}
