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

    /// <summary>
    /// macOS "Bring your setup over", shown only when there is something to import. Numbered after
    /// Ready, as on macOS, so saved progress keeps its meaning; an earlier version opens it as Ready.
    /// </summary>
    public const int Import = 7;

    /// <summary>A step number setup can open, whatever a progress file or a caller holds.</summary>
    public static int Clamp(int step) => step == Import ? Import : Math.Clamp(step, Welcome, Ready);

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
        new(OnboardingSteps.Welcome, "Welcome to muesli", "Dictate into apps and turn meetings into notes on this PC."),
        new(OnboardingSteps.Model, "Choose your transcription model", "Start with a fast local model. Larger models can download while you continue setup."),
        new(OnboardingSteps.Shortcut, "Dictation Shortcut", "Pick a key below, or press your own. You can change it anytime."),
        new(OnboardingSteps.Microphone, "Microphone", "Allow access, then say something to check muesli can hear you. It listens only while you dictate or take notes."),
        new(OnboardingSteps.Test, "Test Dictation", "Use your shortcut and say something. Nothing is saved or pasted."),
        new(OnboardingSteps.Summaries, "Meeting Summaries", "Summaries run locally without a key. Remote providers may send transcripts off-device."),
        new(OnboardingSteps.Ready, "You're all set", "Finish to open muesli. You can change these settings anytime.")
    ];

    /// <summary>The conditional step, kept out of <see cref="Steps"/> because most setups never show it.</summary>
    public static OnboardingStepDefinition Import { get; } = new(
        OnboardingSteps.Import, "Bring your setup over", "Choose the words, corrections and voice shortcuts to add to muesli.");

    public static OnboardingStepDefinition Get(int step) =>
        step == OnboardingSteps.Import ? Import : Steps[OnboardingSteps.Clamp(step)];
}

public sealed record OnboardingStepDefinition(int Step, string Title, string Description);

/// <summary>
/// macOS OnboardingUseCase, limited to what Windows v1 ships: dictation and meetings. The answer
/// on the Welcome screen decides which steps follow (macOS OnboardingFlow.orderedSteps).
/// </summary>
public static class OnboardingUseCases
{
    public const string Dictation = "dictation";
    public const string Meetings = "meetings";
    public const string Everything = "dictation_and_meetings";

    public static string Resolve(string? value) => value is Dictation or Meetings ? value : Everything;

    public static bool IncludesDictation(string? useCase) => Resolve(useCase) != Meetings;

    public static bool IncludesMeetings(string? useCase) => Resolve(useCase) != Dictation;

    /// <summary>Turns one workflow on or off; at least one always stays on, as on macOS.</summary>
    public static string Toggle(string? useCase, string workflow)
    {
        var dictation = IncludesDictation(useCase);
        var meetings = IncludesMeetings(useCase);
        if (workflow == Dictation) dictation = !dictation;
        else if (workflow == Meetings) meetings = !meetings;
        return (dictation, meetings) switch
        {
            (true, false) => Dictation,
            (false, true) => Meetings,
            (false, false) => Resolve(useCase),
            _ => Everything
        };
    }

    /// <summary>
    /// Dictation needs the shortcut and the dictation test; meetings need the summary choice.
    /// Every path keeps the model, the microphone and the closing checklist.
    /// </summary>
    /// <param name="includeImport">Whether there is a setup to bring over; the step follows the dictation test, or the microphone without one.</param>
    public static IReadOnlyList<int> Steps(string? useCase, bool includeImport = false)
    {
        var steps = new List<int> { OnboardingSteps.Welcome, OnboardingSteps.Model };
        if (IncludesDictation(useCase)) steps.Add(OnboardingSteps.Shortcut);
        steps.Add(OnboardingSteps.Microphone);
        if (IncludesDictation(useCase)) steps.Add(OnboardingSteps.Test);
        if (includeImport) steps.Add(OnboardingSteps.Import);
        if (IncludesMeetings(useCase)) steps.Add(OnboardingSteps.Summaries);
        steps.Add(OnboardingSteps.Ready);
        return steps;
    }

    /// <summary>A step this setup skips resolves to the next one it keeps.</summary>
    public static int Normalize(int step, string? useCase, bool includeImport = false)
    {
        var steps = Steps(useCase, includeImport);
        return steps.Contains(step) ? step : steps.FirstOrDefault(candidate => Position(candidate) > Position(step), OnboardingSteps.Ready);

        // Import comes between the dictation test and the summaries, whatever its number.
        static double Position(int number) => number == OnboardingSteps.Import ? OnboardingSteps.Test + 0.5 : number;
    }
}
