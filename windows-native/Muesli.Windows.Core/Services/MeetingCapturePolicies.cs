namespace Muesli.Windows.Services;

public enum MeetingCaptureRepairAction
{
    RestartNow,
    RestartAfterBackoff,
    ContinueDegraded,
    PreserveForRecovery
}

public sealed record MeetingCaptureRepairDecision(
    MeetingCaptureRepairAction Action,
    TimeSpan Delay,
    int Attempt);

public static class MeetingCaptureRepairPolicy
{
    public const int MaximumAttempts = 3;

    public static MeetingCaptureRepairDecision Decide(
        int completedAttempts,
        bool peerChannelAvailable)
    {
        if (completedAttempts < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(completedAttempts));
        }

        if (completedAttempts >= MaximumAttempts)
        {
            return new MeetingCaptureRepairDecision(
                peerChannelAvailable
                    ? MeetingCaptureRepairAction.ContinueDegraded
                    : MeetingCaptureRepairAction.PreserveForRecovery,
                TimeSpan.Zero,
                completedAttempts);
        }

        var delay = completedAttempts switch
        {
            0 => TimeSpan.Zero,
            1 => TimeSpan.FromSeconds(2),
            _ => TimeSpan.FromSeconds(5)
        };
        return new MeetingCaptureRepairDecision(
            delay == TimeSpan.Zero
                ? MeetingCaptureRepairAction.RestartNow
                : MeetingCaptureRepairAction.RestartAfterBackoff,
            delay,
            completedAttempts + 1);
    }
}

public enum MeetingRecordingStartOrigin
{
    Manual,
    DetectedMeeting
}

public sealed class MeetingAutoStopTracker
{
    private readonly MeetingRecordingStartOrigin _origin;
    private readonly string? _sourceKey;
    private readonly string? _sourcePlatform;
    private readonly string? _sourceLink;
    private readonly TimeSpan _gracePeriod;
    private readonly int _minimumMissingObservations;
    private bool _observedDuringRecording;
    private DateTimeOffset? _missingSince;
    private int _missingObservations;
    private DateTimeOffset? _otherMeetingSince;
    private int _otherMeetingObservations;
    private DateTimeOffset? _lastTranscriptActivity;
    private bool _warningSuppressed;
    private bool _dismissed;

    public MeetingAutoStopTracker(
        MeetingRecordingStartOrigin origin,
        string? sourceKey,
        TimeSpan? gracePeriod = null,
        int minimumMissingObservations = 3,
        string? sourcePlatform = null,
        string? sourceLink = null)
    {
        _origin = origin;
        _sourceKey = string.IsNullOrWhiteSpace(sourceKey) ? null : sourceKey;
        _sourcePlatform = string.IsNullOrWhiteSpace(sourcePlatform) ? null : sourcePlatform;
        _sourceLink = string.IsNullOrWhiteSpace(sourceLink) ? null : sourceLink;
        _gracePeriod = gracePeriod ?? TimeSpan.FromSeconds(60);
        _minimumMissingObservations = Math.Max(1, minimumMissingObservations);
    }

    public bool IsArmed => _origin == MeetingRecordingStartOrigin.DetectedMeeting && _sourceKey is not null;

    /// <summary>
    /// True once a link to a different meeting has been live for the whole grace period. Speech does
    /// not postpone this, because what is being said now belongs to the other meeting.
    /// </summary>
    public bool MovedToAnotherMeeting { get; private set; }

    public void NoteTranscriptActivity(DateTimeOffset now) => _lastTranscriptActivity = now;
    public void SuppressWarning() => _warningSuppressed = true;
    public void DismissWarning() => _dismissed = true;

    public bool Observe(string? visibleSourceKey, DateTimeOffset now, string? visiblePlatform = null, string? visibleLink = null)
    {
        if (!IsArmed)
        {
            return false;
        }

        // A join link in a browser and the native meeting window have different keys even
        // though they belong to the same live meeting. Detection only supplies a platform
        // after it has independently confirmed meeting evidence for the current window.
        // Two links to different meetings are never the same meeting, even on one platform.
        var otherMeeting = MeetingUrlParser.AreDifferentMeetings(_sourceLink, visibleLink);
        _otherMeetingSince = otherMeeting ? _otherMeetingSince ?? now : null;
        _otherMeetingObservations = otherMeeting ? _otherMeetingObservations + 1 : 0;
        MovedToAnotherMeeting = _otherMeetingObservations >= _minimumMissingObservations &&
            now - _otherMeetingSince >= _gracePeriod;
        if (!otherMeeting && (string.Equals(visibleSourceKey, _sourceKey, StringComparison.OrdinalIgnoreCase) ||
            (_sourcePlatform is not null && visiblePlatform is not null &&
             string.Equals(visiblePlatform, _sourcePlatform, StringComparison.OrdinalIgnoreCase))))
        {
            _observedDuringRecording = true;
            _missingSince = null;
            _missingObservations = 0;
            _warningSuppressed = false;
            return false;
        }

        if (!_observedDuringRecording)
        {
            return false;
        }

        _missingSince ??= now;
        _missingObservations++;
        // Losing the source is a warning, never authorization to stop capture. Match macOS's
        // 45-second speech quiet period and dismissal for the rest of this recording.
        return !_dismissed && !_warningSuppressed && (MovedToAnotherMeeting ||
               ((_lastTranscriptActivity is null || now - _lastTranscriptActivity >= TimeSpan.FromSeconds(45)) &&
               _missingObservations >= _minimumMissingObservations &&
               now - _missingSince >= _gracePeriod));
    }
}
