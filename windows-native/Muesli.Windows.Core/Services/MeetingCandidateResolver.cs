namespace Muesli.Windows.Services;

/// <summary>How strong the app/window/URL evidence is, independent of sensor activity.</summary>
public enum MeetingEvidenceStrength
{
    /// <summary>Nothing meeting-shaped was observed.</summary>
    None,

    /// <summary>A window title mentions a platform. Titles are user content and lie constantly.</summary>
    Weak,

    /// <summary>A dedicated meeting process, or a validated meeting join URL, is present.</summary>
    Strong
}

public sealed record MeetingPresenceSnapshot(
    MeetingEvidenceStrength Evidence,
    bool MicrophoneInUse,
    bool CameraInUse,
    string? CandidateKey,
    bool RequiresMediaActivity = false,
    bool CandidateMicrophoneInUse = false,
    bool IsForeground = false,
    bool RequiresDuplexAudio = false,
    bool CandidateOutputInUse = false);

public enum MeetingCandidateAction
{
    /// <summary>Nothing to do.</summary>
    None,

    /// <summary>Evidence crossed the confirmation threshold; prompt the user once.</summary>
    Prompt,

    /// <summary>A previously confirmed meeting is gone.</summary>
    Ended
}

public sealed record MeetingCandidateDecision(
    MeetingCandidateAction Action,
    string? Key,
    string Reason);

/// <summary>
/// Turns a stream of presence snapshots into at most one prompt per meeting.
///
/// The policy is deliberately conservative, because a false prompt interrupts the user and a false
/// recording captures audio they did not ask to capture:
///
/// <list type="bullet">
/// <item>Camera activity alone never triggers. A webcam is used for photos, Windows Hello, and
/// camera apps, and treating it as a meeting is the single worst false positive.</item>
/// <item>Microphone activity alone never triggers. Dictation, voice notes, and games use it.</item>
/// <item>Weak evidence — a window merely titled like a platform — needs a live sensor to corroborate
/// it, because an article, a calendar invite, or a chat about Zoom is not a meeting.</item>
/// <item>Strong evidence — a dedicated meeting process or a validated join URL — stands on its own,
/// but still has to persist across consecutive scans so a transient window does not prompt.</item>
/// </list>
/// </summary>
public sealed class MeetingCandidateResolver
{
    /// <summary>Consecutive confirming scans before prompting.</summary>
    public const int RequiredConfirmations = 2;

    /// <summary>Consecutive empty scans before a confirmed meeting is treated as ended.</summary>
    public const int RequiredAbsences = 3;

    public const int RequiredAbsencesForDismissedRoom = 600;

    private readonly Dictionary<string, int> _dismissedAbsences = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _endedDismissals = new();
    private readonly Lock _gate = new();
    private string? _pendingKey;
    private int _confirmations;
    private string? _confirmedKey;
    private int _absences;

    public string? ConfirmedKey
    {
        get
        {
            using var held = _gate.EnterScope();
            return _confirmedKey;
        }
    }

    /// <summary>True when the snapshot alone justifies treating this as a meeting, before hysteresis.</summary>
    public static bool QualifiesAsMeeting(MeetingPresenceSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.CandidateKey)) return false;
        return snapshot.Evidence switch
        {
            MeetingEvidenceStrength.Strong => !snapshot.RequiresMediaActivity ||
                (snapshot.CandidateMicrophoneInUse && (!snapshot.RequiresDuplexAudio || snapshot.CandidateOutputInUse)) ||
                (snapshot.IsForeground && snapshot.MicrophoneInUse && snapshot.CameraInUse),
            // A title-only match needs a real sensor in use to corroborate it.
            MeetingEvidenceStrength.Weak => snapshot.RequiresMediaActivity
                ? snapshot.CandidateMicrophoneInUse && (!snapshot.RequiresDuplexAudio || snapshot.CandidateOutputInUse) : snapshot.MicrophoneInUse,
            _ => false
        };
    }

    /// <summary>
    /// Whether a window must also be using the microphone to count as a live meeting. A join link in
    /// the foreground is enough to offer a recording. It is not enough to say a recorded call is
    /// still on, because the page shown after leaving keeps the same link. Nor does another
    /// meeting's link say that the recorded call was left, until that meeting is live too.
    /// </summary>
    public static bool RequiresMediaActivity(bool hasJoinUrl, bool isForeground, bool recordingFollowsMicrophone,
        bool isAnotherMeeting = false) =>
        !hasJoinUrl || !isForeground || recordingFollowsMicrophone || isAnotherMeeting;

    public static string DescribeSuppression(MeetingPresenceSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.CandidateKey))
        {
            return snapshot switch
            {
                { CameraInUse: true, MicrophoneInUse: true } => "camera and microphone in use without any meeting app or link",
                { CameraInUse: true } => "camera in use without any meeting app or link",
                { MicrophoneInUse: true } => "microphone in use without any meeting app or link",
                _ => "no meeting evidence"
            };
        }
        return snapshot.Evidence == MeetingEvidenceStrength.Weak && !snapshot.MicrophoneInUse
            ? "window title mentions a meeting platform but no microphone activity corroborates it"
            : "no meeting evidence";
    }

    public MeetingCandidateDecision Observe(MeetingPresenceSnapshot snapshot)
    {
        using var held = _gate.EnterScope();
        var qualifies = QualifiesAsMeeting(snapshot);
        var key = snapshot.CandidateKey;
        NoteDismissalAbsences(qualifies ? key : null);

        if (!qualifies || key is null)
        {
            _pendingKey = null;
            _confirmations = 0;
            if (_confirmedKey is null && _endedDismissals.TryDequeue(out var endedDismissal))
            {
                return new(MeetingCandidateAction.Ended, endedDismissal, "dismissed meeting absent through the grace window");
            }
            if (_confirmedKey is null) return new(MeetingCandidateAction.None, null, DescribeSuppression(snapshot));

            _absences++;
            if (_absences < RequiredAbsences)
            {
                return new(MeetingCandidateAction.None, _confirmedKey, $"confirmed meeting missing for {_absences} scan(s)");
            }
            var ended = _confirmedKey;
            _confirmedKey = null;
            _absences = 0;
            return new(MeetingCandidateAction.Ended, ended, "confirmed meeting absent through the grace window");
        }

        _absences = 0;

        if (IsDismissed(key))
        {
            return new(MeetingCandidateAction.None, key, "candidate was dismissed by the user");
        }

        if (MeetingSourceKey.IsSameMeeting(_confirmedKey, key))
        {
            return new(MeetingCandidateAction.None, key, "already prompted for this meeting");
        }

        if (!MeetingSourceKey.IsSameMeeting(_pendingKey, key))
        {
            _pendingKey = key;
            _confirmations = 1;
        }
        else
        {
            _confirmations++;
        }

        if (_confirmations < RequiredConfirmations)
        {
            return new(MeetingCandidateAction.None, key, $"awaiting confirmation {_confirmations}/{RequiredConfirmations}");
        }

        _confirmedKey = key;
        _pendingKey = null;
        _confirmations = 0;
        return new(MeetingCandidateAction.Prompt, key, $"{snapshot.Evidence} evidence confirmed across {RequiredConfirmations} scans");
    }

    /// <summary>Suppresses further prompts for this meeting until it ends and reappears.</summary>
    public void Dismiss(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        using var held = _gate.EnterScope();
        _dismissedAbsences[key] = 0;
        if (MeetingSourceKey.IsSameMeeting(_confirmedKey, key))
        {
            _confirmedKey = null;
        }
        _pendingKey = null;
        _confirmations = 0;
    }

    /// <summary>
    /// Lets a meeting that is still going on prompt once more, after its first prompt timed out
    /// unanswered. It has to be confirmed again across consecutive scans, so a meeting that ended
    /// in the meantime stays quiet. A meeting the user dismissed is not re-offered.
    /// </summary>
    public void Reprompt(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        using var held = _gate.EnterScope();
        if (IsDismissed(key)) return;
        if (MeetingSourceKey.IsSameMeeting(_confirmedKey, key))
        {
            _confirmedKey = null;
            _absences = 0;
        }
    }

    /// <summary>Clears dismissal memory when a meeting genuinely ends, so a later session can prompt again.</summary>
    public void Forget(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        using var held = _gate.EnterScope();
        _dismissedAbsences.Remove(key);
    }

    private bool IsDismissed(string key) =>
        _dismissedAbsences.Keys.Any(dismissed => MeetingSourceKey.IsSameMeeting(dismissed, key));

    private void NoteDismissalAbsences(string? presentKey)
    {
        foreach (var dismissed in _dismissedAbsences.Keys.ToList())
        {
            if (MeetingSourceKey.IsSameMeeting(dismissed, presentKey))
            {
                _dismissedAbsences[dismissed] = 0;
                continue;
            }
            var limit = MeetingSourceKey.HasRoom(dismissed) ? RequiredAbsencesForDismissedRoom : RequiredAbsences;
            if (++_dismissedAbsences[dismissed] >= limit)
            {
                _dismissedAbsences.Remove(dismissed);
                _endedDismissals.Enqueue(dismissed);
            }
        }
    }

    public void Reset()
    {
        using var held = _gate.EnterScope();
        _dismissedAbsences.Clear();
        _endedDismissals.Clear();
        _pendingKey = null;
        _confirmedKey = null;
        _confirmations = 0;
        _absences = 0;
    }
}
