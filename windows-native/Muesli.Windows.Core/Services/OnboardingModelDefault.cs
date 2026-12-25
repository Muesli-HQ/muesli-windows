namespace Muesli.Windows.Services;

public static class OnboardingModelDefault
{
    public static bool Applies(MuesliSettings settings, OnboardingProgress progress, Func<string, bool> isReady) =>
        !settings.OnboardingCompleted &&
        !progress.Completed &&
        progress.Step < OnboardingSteps.Model &&
        IsPreset(settings.DictationModelId) &&
        IsPreset(settings.FinalMeetingModelId) &&
        !isReady(settings.DictationModelId);

    private static bool IsPreset(string modelId) =>
        modelId is TranscriptionModelCatalog.DefaultModelId or TranscriptionModelCatalog.RecommendedModelId;
}
