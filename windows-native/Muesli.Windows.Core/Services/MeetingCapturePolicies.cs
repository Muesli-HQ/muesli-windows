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

/// <summary>Whether the app a recording follows holds the microphone or speakers.</summary>
public enum MeetingSourceAudio
{
    /// <summary>Not read, or Windows could not say. Never evidence that a call ended.</summary>
    Unknown,
    InUse,
    /// <summary>The app holds neither.</summary>
    Released
}

public sealed class MeetingAutoStopTracker
{
    /// <summary>Long enough for a breakout room or a device change, which close the audio for a moment.</summary>
    public static readonly TimeSpan CallEndedGrace = TimeSpan.FromSeconds(15);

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
    private bool _sourceAudioObserved;
    private DateTimeOffset? _audioReleasedSince;
    private int _audioReleasedObservations;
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

    /// <summary>
    /// True once the recorded app, after using audio, has held neither the microphone nor the speakers
    /// for <see cref="CallEndedGrace"/>. Muting does not look like this: the call can still be heard.
    /// </summary>
    public bool CallEnded { get; private set; }

    /// <summary>What is being said now is not the recorded call, so it does not withdraw a notice.</summary>
    public bool EndsDespiteSpeech => MovedToAnotherMeeting || CallEnded;

    public void NoteTranscriptActivity(DateTimeOffset now) => _lastTranscriptActivity = now;
    /// <summary>No further notice until the recorded call is seen again.</summary>
    public void SuppressWarning() => _warningSuppressed = true;
    public void DismissWarning() => _dismissed = true;

    public bool ShouldStop(bool stopWhenMeetingEnds) => stopWhenMeetingEnds && CallEnded && !_dismissed;

    public bool Observe(string? visibleSourceKey, DateTimeOffset now, string? visiblePlatform = null, string? visibleLink = null,
        MeetingSourceAudio sourceAudio = MeetingSourceAudio.Unknown, bool visibleUsesMicrophone = false)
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
        var sourceVisible = !otherMeeting && (string.Equals(visibleSourceKey, _sourceKey, StringComparison.OrdinalIgnoreCase) ||
            (_sourcePlatform is not null && visiblePlatform is not null &&
             string.Equals(visiblePlatform, _sourcePlatform, StringComparison.OrdinalIgnoreCase)));
        // The call may have moved from a browser to the desktop app, which then holds the microphone.
        ObserveSourceAudio(sourceVisible && visibleUsesMicrophone ? MeetingSourceAudio.InUse : sourceAudio, now);
        if (CallEnded)
        {
            // The page shown after leaving can keep the meeting's link, so being visible is no answer.
            return !_dismissed && !_warningSuppressed;
        }

        if (sourceVisible)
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

    private void ObserveSourceAudio(MeetingSourceAudio audio, DateTimeOffset now)
    {
        if (audio == MeetingSourceAudio.Released && _sourceAudioObserved)
        {
            _audioReleasedSince ??= now;
            _audioReleasedObservations++;
        }
        else
        {
            // A reading that failed breaks the run; it cannot count toward continuous absence.
            _audioReleasedSince = null;
            _audioReleasedObservations = 0;
            if (audio == MeetingSourceAudio.InUse)
            {
                if (CallEnded) _warningSuppressed = false;
                _sourceAudioObserved = true;
            }
        }
        CallEnded = _audioReleasedObservations >= _minimumMissingObservations && now - _audioReleasedSince >= CallEndedGrace;
    }
}
