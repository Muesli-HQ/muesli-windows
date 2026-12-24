namespace Muesli.Windows.Services;

/// <summary>Computer Use planner choice and readiness, shared by Settings and Shortcuts.</summary>
public static class ComputerUseConfiguration
{
    public const string DefaultHotkey = "Ctrl+Shift+F8";

    /// <summary>The dictation-history model label that marks a Computer Use run.</summary>
    public const string HistoryLabel = "Computer Use";

    public sealed record PlannerModel(string Id, string Label, IReadOnlyList<string> Efforts, string DefaultEffort);

    /// <summary>macOS <c>Models.swift</c> planner presets and <c>ReasoningEffortPolicy</c>.</summary>
    public static IReadOnlyList<PlannerModel> PlannerModels { get; } =
        ChatGptResponsesClient.Models
            .Select(model => new PlannerModel(model.Id, model.Label, ReasoningEffortPolicy.SelectableEfforts(model.Id), model.DefaultEffort))
            .ToList();

    /// <summary>The saved model, or the default when it is empty or not a preset.</summary>
    public static PlannerModel Model(string? id) =>
        PlannerModels.FirstOrDefault(model => model.Id == id?.Trim()) ?? PlannerModels[0];

    /// <summary>The saved effort when the model supports it, otherwise the model's default.</summary>
    public static string Effort(PlannerModel model, string? effort) =>
        model.Efforts.Contains(effort) ? effort! : model.DefaultEffort;

    public static string EffortLabel(string effort) => ReasoningEffortPolicy.Label(effort);

    public static bool TryValidate(MuesliSettings settings, bool chatGptSignedIn, out string error)
    {
        ArgumentNullException.ThrowIfNull(settings);
        error = chatGptSignedIn ? "" : "Sign in to ChatGPT in Settings > Computer Use first.";
        return error.Length == 0;
    }

    /// <summary>The steps of one run, kept beside its dictation-history record (screenshots never).</summary>
    public static string RunStepsPath(string profileRoot, string dictationId) =>
        Path.Combine(Path.GetFullPath(profileRoot), "computer-use", "runs", Path.GetFileName(dictationId) + ".json");

    public const string Notice =
        "Computer Use sends the screen of the app it works in, and your spoken command, to ChatGPT. " +
        "It asks before sending, deleting, buying or closing, and never touches terminals, password managers or sign-in prompts.";
}
