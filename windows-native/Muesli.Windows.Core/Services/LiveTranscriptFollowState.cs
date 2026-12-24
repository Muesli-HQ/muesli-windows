namespace Muesli.Windows.Services;

public sealed class LiveTranscriptFollowState
{
    public const double FollowTolerance = 24;

    public bool IsFollowing { get; private set; } = true;
    public bool HasPendingUpdates { get; private set; }

    public bool UpdateDistanceFromLatest(double distance)
    {
        IsFollowing = distance <= FollowTolerance;
        if (!IsFollowing || !HasPendingUpdates) return false;
        HasPendingUpdates = false;
        return true;
    }

    public bool ReceiveUpdate()
    {
        if (!IsFollowing) HasPendingUpdates = true;
        return IsFollowing;
    }

    public void ShowLatest()
    {
        IsFollowing = true;
        HasPendingUpdates = false;
    }
}
