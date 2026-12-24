namespace Muesli.Windows.Core.Services;

/// <summary>
/// The visual states the floating dictation indicator publishes. These mirror the compact pill
/// states of the retired WPF reference (<c>ToastState</c>) without pulling any WPF dependency in.
/// </summary>
public enum FloatingIndicatorState
{
    Idle,
    Preparing,
    Recording,
    Transcribing,
    Success,
    Error,
    /// <summary>A neutral line about a dictation that completed normally; neither success nor error styling.</summary>
    Notice
}

/// <summary>
/// Maps a dictation <c>Status</c> string plus the live capture flags onto one of the
/// <see cref="FloatingIndicatorState"/> values. Kept in the neutral core so the WinUI indicator
/// window (and any future host) share one truthful classification and it can be unit-tested
/// without a UI runtime.
/// </summary>
public static class FloatingIndicatorStateClassifier
{
    /// <summary>
    /// Markers that mean the user cancelled the active dictation, which returns the pill to idle
    /// rather than flashing a red error.
    /// </summary>
    private static readonly string[] CancelMarkers = ["cancelled", "cancel"];

    // "blocked"/"could not" cover MicrophoneAccessDiagnostics; "in models to dictate" covers the missing-model prompt.
    private static readonly string[] ErrorMarkers = ["failed", "error", "unavailable", "no speech", "no text remained", "blocked", "could not", "in models to dictate", "insertion stopped", "provisional text remains", "microphone stopped", "disk full"];

    /// <summary>
    /// A dictation that landed in the focused app is the normal outcome: macOS returns straight to
    /// idle (its floating pill has no completion toast), so "inserted" is deliberately absent.
    /// </summary>
    private static readonly string[] SuccessMarkers = ["saved", "captured", "pasted", "copied"];

    // Text work after the microphone stops (local or hosted cleanup) is still visible progress.
    private static readonly string[] TranscribingMarkers = ["transcribing", "cleaning up"];

    private static readonly string[] PreparingMarkers = ["preparing", "hold to dictate", "listening", "arming", "shortcut", "still connecting"];

    /// <summary>Cancellation is a user-requested return to idle, never an error toast.</summary>
    public const string Cancelled = "cancelled";

    public static FloatingIndicatorState Classify(string status, bool isRecording, bool isTranscribing)
    {
        if (isRecording)
        {
            return FloatingIndicatorState.Recording;
        }

        if (isTranscribing)
        {
            return FloatingIndicatorState.Transcribing;
        }

        if (ContainsAny(status, CancelMarkers))
        {
            return FloatingIndicatorState.Idle;
        }

        // The text was inserted normally; the pill only explains the wait.
        if (string.Equals(status, DictationSlowNotice.LowMemoryMessage, StringComparison.Ordinal) || DictationFeedback.IsNotice(status))
        {
            return FloatingIndicatorState.Notice;
        }

        if (ContainsAny(status, ErrorMarkers))
        {
            return FloatingIndicatorState.Error;
        }

        if (ContainsAny(status, SuccessMarkers))
        {
            return FloatingIndicatorState.Success;
        }

        if (ContainsAny(status, TranscribingMarkers))
        {
            return FloatingIndicatorState.Transcribing;
        }

        if (ContainsAny(status, PreparingMarkers))
        {
            return FloatingIndicatorState.Preparing;
        }

        return FloatingIndicatorState.Idle;
    }

    /// <summary>
    /// The pill state a meeting asks for, or null when no meeting owns the pill. Starting (and
    /// resuming) capture is Preparing, as on macOS; Transcribing is only for work on audio that
    /// already exists: stopping, finalizing, recovering or importing.
    /// </summary>
    public static FloatingIndicatorState? ClassifyMeeting(bool isRecording, bool isPaused, bool isStarting, bool isBusy)
    {
        if (isRecording || isPaused) return FloatingIndicatorState.Recording;
        if (isStarting) return FloatingIndicatorState.Preparing;
        return isBusy ? FloatingIndicatorState.Transcribing : null;
    }

    /// <summary>True while the pill is showing a live capture/preparation/transcription surface.</summary>
    public static bool IsActive(FloatingIndicatorState state) =>
        state is FloatingIndicatorState.Preparing
            or FloatingIndicatorState.Recording
            or FloatingIndicatorState.Transcribing;

    /// <summary>
    /// A status is either a hard failure (error), a finished-ok report (success), or a neutral
    /// outcome that should return to idle without emphasising it. Cancellation and short/no-speech
    /// outcomes are neutral.
    /// </summary>
    public static bool IsTransientOutcome(FloatingIndicatorState state) =>
        state is FloatingIndicatorState.Success or FloatingIndicatorState.Error or FloatingIndicatorState.Notice;

    /// <summary>
    /// True when an outcome pill has already had its moment on screen and must not be shown again.
    /// </summary>
    /// <remarks>
    /// The indicator derives its state from the dictation <c>Status</c> string, and that string is
    /// sticky: it keeps its last value until the next dictation changes it. Without this check the
    /// success/error dwell timer re-classifies the same text when it fires, re-enters the same
    /// outcome, and re-arms itself — so the pill never returns to idle. Comparing against the
    /// status that was actually dismissed means a genuinely new outcome still shows, even when it
    /// repeats an earlier message.
    /// </remarks>
    public static bool IsAlreadyDismissed(
        FloatingIndicatorState state,
        string? status,
        string? dismissedStatus) =>
        IsTransientOutcome(state) &&
        dismissedStatus is not null &&
        string.Equals(status ?? "", dismissedStatus, StringComparison.Ordinal);

    private static bool ContainsAny(string? value, string[] markers) =>
        markers.Any(marker => (value ?? "").Contains(marker, StringComparison.OrdinalIgnoreCase));
}
