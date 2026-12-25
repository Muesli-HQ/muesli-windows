namespace Muesli.Windows.Services;

/// <summary>
/// Setup steps in the macOS order (OnboardingFlow.Step): welcome, model, shortcut, then the
/// permission, the dictation test and meeting summaries. Windows ends on a Ready checklist where
/// macOS asks for calendar access.
/// </summary>
public static class OnboardingSteps
{
    public const int Welcome = 0;
    public const int Model = 1;
    public const int Shortcut = 2;
    public const int Microphone = 3;
    public const int Test = 4;
    public const int Summaries = 5;
    public const int Ready = 6;

    /// <summary>Schema 1 put Microphone at 1, Model at 2 and Shortcut at 3.</summary>
    public static int FromSchema1(int step) => step switch
    {
        1 => Microphone,
        2 => Model,
        3 => Shortcut,
        _ => step
    };
}

/// <summary>Shared setup-window copy, indexed by <see cref="OnboardingSteps"/>.</summary>
public static class OnboardingStepCatalog
{
    public static IReadOnlyList<OnboardingStepDefinition> Steps { get; } =
    [
        // User-facing copy in the macOS onboarding register: lowercase "muesli", no internals.
        new(OnboardingSteps.Welcome, "Welcome to muesli", "Dictate, take notes, and record meetings."),
        new(OnboardingSteps.Model, "Choose your transcription model", "Start with a fast local model. Larger models can download while you continue setup."),
        new(OnboardingSteps.Shortcut, "Dictation shortcut", "Choose one key to hold while you speak. Release it to finish."),
        new(OnboardingSteps.Microphone, "Microphone", "Allow access, then say something to check muesli can hear you. It listens only while you dictate or take notes."),
        new(OnboardingSteps.Test, "Test Dictation", "Hold your shortcut and say something. Nothing is saved or pasted."),
        new(OnboardingSteps.Summaries, "Meeting Summaries", "Connect an LLM provider for AI-powered meeting notes.\nRemote summaries may send transcripts and notes off-device.\nSkip to make notes on this PC without AI."),
        new(OnboardingSteps.Ready, "You're all set", "Everything below is ready. Finish to open muesli, or set up the rest later.")
    ];

    public static OnboardingStepDefinition Get(int step)
    {
        var index = Math.Clamp(step, 0, OnboardingProgress.LastStep);
        return Steps[index];
    }
}

public sealed record OnboardingStepDefinition(int Step, string Title, string Description);

/// <summary>
/// macOS OnboardingUseCase, limited to what Windows ships: voice notes, dictation and meetings. The answer
/// on the Welcome screen decides which steps follow (macOS OnboardingFlow.orderedSteps).
/// </summary>
public static class OnboardingUseCases
{
    public const string VoiceNotes = "voice_notes";
    public const string Dictation = "dictation";
    public const string Meetings = "meetings";
    public const string Everything = "everything";
    public const string Default = "dictation_and_meetings";

    public static string Resolve(string? value) =>
        OnboardingFlow.Format(OnboardingFlow.Parse(value)) == value ? value : Default;

    public static bool IncludesVoiceNotes(string? useCase) => Parse(useCase).HasFlag(OnboardingCapabilities.VoiceNotes);

    public static bool IncludesDictation(string? useCase) => Parse(useCase).HasFlag(OnboardingCapabilities.Dictation);

    public static bool IncludesMeetings(string? useCase) => Parse(useCase).HasFlag(OnboardingCapabilities.Meetings);

    public static bool UsesShortcut(string? useCase) => OnboardingFlow.IncludesPushToTalk(Parse(useCase));

    public static bool IsVoiceNotesOnly(string? useCase) => OnboardingFlow.IsVoiceNotesOnly(Resolve(useCase));

    /// <summary>Turns one workflow on or off; at least one always stays on, as on macOS.</summary>
    public static string Toggle(string? useCase, string workflow) =>
        OnboardingFlow.Format(OnboardingFlow.Toggle(Parse(useCase), OnboardingFlow.Parse(workflow)));

    private static OnboardingCapabilities Parse(string? useCase) => OnboardingFlow.Parse(Resolve(useCase));

    /// <summary>
    /// The shortcut needs its step and the dictation test; meetings need the summary choice.
    /// Every path keeps the model, the microphone and the closing checklist.
    /// </summary>
    public static IReadOnlyList<int> Steps(string? useCase)
    {
        var steps = new List<int> { OnboardingSteps.Welcome, OnboardingSteps.Model };
        if (UsesShortcut(useCase)) steps.Add(OnboardingSteps.Shortcut);
        steps.Add(OnboardingSteps.Microphone);
        if (UsesShortcut(useCase)) steps.Add(OnboardingSteps.Test);
        if (IncludesMeetings(useCase)) steps.Add(OnboardingSteps.Summaries);
        steps.Add(OnboardingSteps.Ready);
        return steps;
    }

    /// <summary>A step the use case skips resolves to the next one it keeps.</summary>
    public static int Normalize(int step, string? useCase)
    {
        var steps = Steps(useCase);
        return steps.Contains(step) ? step : steps.FirstOrDefault(candidate => candidate > step, OnboardingSteps.Ready);
    }
}
