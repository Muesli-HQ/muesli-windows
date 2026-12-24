namespace Muesli.Windows.Services;

public enum MeetingRecordingPhase
{
    Idle,
    Preparing,
    Recording,
    Paused,
    Processing,
    NeedsAttention
}

public readonly record struct MeetingRuntimeFlags(
    bool IsRecording,
    bool IsPaused,
    bool IsBusy,
    bool IsStarting,
    bool FinalizationFailed);

public static class MeetingRecordingPhases
{
    public static MeetingRecordingPhase Next(MeetingRecordingPhase previous, MeetingRuntimeFlags flags)
    {
        if (flags.IsRecording) return MeetingRecordingPhase.Recording;
        if (flags.IsPaused) return flags.FinalizationFailed ? MeetingRecordingPhase.NeedsAttention : MeetingRecordingPhase.Paused;
        if (flags.IsStarting)
        {
            return previous is MeetingRecordingPhase.Paused or MeetingRecordingPhase.NeedsAttention
                ? previous
                : MeetingRecordingPhase.Preparing;
        }
        return flags.IsBusy ? MeetingRecordingPhase.Processing : MeetingRecordingPhase.Idle;
    }

    public static string StatusLabel(MeetingRecordingPhase phase, string? processingStage = null) => phase switch
    {
        MeetingRecordingPhase.Preparing => "Preparing",
        MeetingRecordingPhase.Recording => "Recording",
        MeetingRecordingPhase.Paused => "Paused",
        MeetingRecordingPhase.Processing => string.IsNullOrWhiteSpace(processingStage) ? "Processing" : processingStage,
        MeetingRecordingPhase.NeedsAttention => "Needs attention",
        _ => ""
    };

    public static string AccessibleStatus(MeetingRecordingPhase phase, string? processingStage = null) => phase switch
    {
        MeetingRecordingPhase.Paused => "Recording paused",
        MeetingRecordingPhase.Preparing => "Preparing to record",
        MeetingRecordingPhase.NeedsAttention => "Needs attention. The recording is not saved yet",
        _ => StatusLabel(phase, processingStage)
    };

    public static string Disclosure(MeetingRecordingPhase phase, string captureStatus) => phase switch
    {
        MeetingRecordingPhase.Preparing => "Your microphone and this computer's sound will be recorded.",
        MeetingRecordingPhase.NeedsAttention => "Saving failed. The recording is kept on this PC. Choose Save again, or resume recording.",
        MeetingRecordingPhase.Processing => "Recording has stopped. The meeting is being saved on this PC.",
        MeetingRecordingPhase.Paused => "Paused. Nothing is being recorded.",
        _ => captureStatus
    };

    public static bool ShowsControls(MeetingRecordingPhase phase) =>
        phase is MeetingRecordingPhase.Recording or MeetingRecordingPhase.Paused or MeetingRecordingPhase.NeedsAttention;
}
