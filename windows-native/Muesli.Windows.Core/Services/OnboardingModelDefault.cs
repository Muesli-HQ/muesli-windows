namespace Muesli.Windows.Services;

public static class OnboardingModelDefault
{
    public static bool Applies(MuesliSettings settings, OnboardingProgress progress, Func<string, bool> isReady) =>
        !settings.OnboardingCompleted &&
        !progress.Completed &&
        progress.Step < OnboardingSteps.Model &&
        settings.DictationModelId == TranscriptionModelCatalog.DefaultModelId &&
        settings.FinalMeetingModelId == TranscriptionModelCatalog.DefaultModelId &&
        !isReady(settings.DictationModelId);
}
