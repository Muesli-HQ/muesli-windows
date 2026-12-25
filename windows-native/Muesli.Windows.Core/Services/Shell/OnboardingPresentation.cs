namespace Muesli.Windows.Services.Shell;

public enum OnboardingSecondaryAction
{
    None,
    Skip,
    SetUpLater
}

public static class OnboardingPresentation
{
    public static IReadOnlyList<string> ModifierKeys { get; } = ["Right Shift", "Right Alt", "Right Win", "Right Ctrl"];

    public static IReadOnlyList<string> FunctionKeys { get; } = [.. Enumerable.Range(1, 12).Select(number => $"F{number}")];

    public static bool IsListedKey(string? hotkey) =>
        ModifierKeys.Contains(hotkey, StringComparer.OrdinalIgnoreCase) ||
        FunctionKeys.Contains(hotkey, StringComparer.OrdinalIgnoreCase);

    public static bool CanContinue(int step, string? userName, bool testPassed, bool summariesReady) => step switch
    {
        OnboardingSteps.Welcome => !string.IsNullOrWhiteSpace(userName),
        OnboardingSteps.Test => testPassed,
        OnboardingSteps.Summaries => summariesReady,
        _ => true
    };

    public static OnboardingSecondaryAction SecondaryAction(int step, bool testPassed, bool everythingReady) => step switch
    {
        OnboardingSteps.Test => testPassed ? OnboardingSecondaryAction.None : OnboardingSecondaryAction.Skip,
        OnboardingSteps.Summaries => OnboardingSecondaryAction.Skip,
        OnboardingSteps.Ready => everythingReady ? OnboardingSecondaryAction.None : OnboardingSecondaryAction.SetUpLater,
        _ => OnboardingSecondaryAction.SetUpLater
    };

    public static bool SummariesReady(string? providerId, bool hasApiKey, bool chatGptSignedIn, bool claudeCodeSignedIn) =>
        providerId switch
        {
            SummaryProviderDisclosure.ChatGpt => chatGptSignedIn,
            SummaryProviderDisclosure.ClaudeCode => claudeCodeSignedIn,
            SummaryProviderDisclosure.OpenAI or
            SummaryProviderDisclosure.Anthropic or
            SummaryProviderDisclosure.Gemini or
            SummaryProviderDisclosure.OpenRouter => hasApiKey,
            _ => true
        };

    public static string ShortcutPrompt(string? hotkey, bool recording) =>
        recording ? "Press and release your shortcut keys. Esc cancels."
        : DictationRecordingModes.IsCombination(hotkey) ? "Hold your shortcut to dictate, or choose a single key below."
        : "Choose one key to hold while you speak. Release it to finish.";

    public static IReadOnlyList<string> SummaryTabs { get; } =
    [
        SummaryProviderDisclosure.ChatGpt,
        SummaryProviderDisclosure.OpenAI,
        SummaryProviderDisclosure.Anthropic,
        SummaryProviderDisclosure.Gemini,
        SummaryProviderDisclosure.ClaudeCode,
        SummaryProviderDisclosure.OpenRouter,
        SummaryProviderDisclosure.Ollama
    ];

    public static string SummaryTab(string? savedProvider, bool claudeCodeInstalled) =>
        savedProvider is not null && SummaryTabs.Contains(savedProvider) &&
        (claudeCodeInstalled || savedProvider != SummaryProviderDisclosure.ClaudeCode)
            ? savedProvider
            : SummaryProviderDisclosure.ChatGpt;

    public static string TestTitle(bool voiceNotesOnly) =>
        voiceNotesOnly ? "Test Voice Note" : OnboardingStepCatalog.Get(OnboardingSteps.Test).Title;

    public static string TestPrompt(string hotkey, string model, bool modelReady, bool downloading, bool voiceNotesOnly) =>
        modelReady && voiceNotesOnly ? $"Hold {hotkey} to record a voice note, then release.\nYour words appear below. Nothing is saved."
        : modelReady ? $"Hold {hotkey} and say something, then release.\nYour words appear below. Nothing is saved or pasted."
        : downloading ? $"Preparing {model} for your first test.\n{(voiceNotesOnly ? "The voice note test" : "Dictation")} unlocks when the model is ready."
        : $"The test needs {model}.\nDownload it to try your shortcut, or skip this step.";

    public static (string Title, string Description) ReadyHeading(bool everythingReady) => everythingReady
        ? (OnboardingStepCatalog.Get(OnboardingSteps.Ready).Title, "Everything below is ready. Finish to open muesli.")
        : ("Almost there", "Finish the steps below, or set them up later.");
}
