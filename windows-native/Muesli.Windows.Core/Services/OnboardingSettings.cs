namespace Muesli.Windows.Services;

public static class OnboardingSettings
{
    public static MuesliSettings Apply(MuesliSettings current, MuesliSettings draft) => current with
    {
        UserName = draft.UserName,
        OnboardingUseCase = draft.OnboardingUseCase,
        MicrophoneName = draft.MicrophoneName,
        MeetingMicrophoneName = draft.MeetingMicrophoneName,
        DictationModelId = draft.DictationModelId,
        FinalMeetingModelId = draft.FinalMeetingModelId,
        LiveMeetingModelId = draft.LiveMeetingModelId,
        Hotkey = draft.Hotkey,
        StartAtLogin = draft.StartAtLogin,
        ShowFloatingIndicator = draft.ShowFloatingIndicator,
        MeetingSummaryProvider = draft.MeetingSummaryProvider
    };

    public static MuesliSettings Finish(MuesliSettings current) => current with
    {
        OnboardingCompleted = true,
        DictationOutputMode = OnboardingUseCases.IsVoiceNotesOnly(current.OnboardingUseCase) ? DictationOutputModes.VoiceNote
            : OnboardingUseCases.IncludesDictation(current.OnboardingUseCase) ? DictationOutputModes.Paste
            : current.DictationOutputMode
    };
}
