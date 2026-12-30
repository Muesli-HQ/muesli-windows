namespace Muesli.Windows.Services;

/// <summary>
/// macOS ReasoningEffortPolicy: thinking levels shared by OpenAI API and ChatGPT requests. An unsupported
/// preference falls back to the model's default instead of sending an invalid API value.
/// </summary>
public static class ReasoningEffortPolicy
{
    private static readonly string[] Standard = ["none", "low", "medium", "high", "xhigh"];
    private static readonly string[] Wide = ["none", "low", "medium", "high", "xhigh", "max"];
    private static readonly string[] Sol = ["low", "medium", "high", "xhigh", "max"];

    private static readonly Dictionary<string, (string[] Efforts, string Default)> Known = new(StringComparer.Ordinal)
    {
        ["gpt-5.4-mini"] = (Standard, "none"), ["gpt-5.4"] = (Standard, "none"), ["gpt-5.4-nano"] = (Standard, "none"), ["gpt-5.2"] = (Standard, "none"),
        ["gpt-5.4-pro"] = (["medium", "high", "xhigh"], "medium"),
        ["gpt-6-astra"] = (Sol, "high"),
        ["gpt-6.1-sol"] = (Sol, "medium"),
        ["gpt-6-sol"] = (Wide, "medium"), ["gpt-6-luna"] = (Wide, "medium"),
        ["gpt-5.6-sol"] = (Wide, "high"), ["gpt-5.6-terra"] = (Wide, "high"), ["gpt-5.6-luna"] = (Wide, "high"),
        ["gpt-5-mini"] = (["minimal", "low", "medium", "high"], "medium")
    };

    /// <summary>The OpenAI text models this build knows, so it can offer them without asking OpenAI.</summary>
    public static IReadOnlyList<string> KnownModels { get; } = [.. Known.Keys];

    private static (string[] Efforts, string Default)? Capabilities(string model) => Known.TryGetValue(model.Trim(), out var known) ? known : null;

    public static IReadOnlyList<string> SelectableEfforts(string model) => Capabilities(model)?.Efforts ?? [];

    /// <summary>The API value to send, or null when the model takes no reasoning parameter.</summary>
    public static string? Resolved(string model, string? preferred)
    {
        if (Capabilities(model) is not { } capabilities) return null;
        return preferred is { Length: > 0 } && capabilities.Efforts.Contains(preferred) ? preferred : capabilities.Default;
    }

    public static string Label(string effort) => effort switch
    {
        "none" => "None",
        "minimal" => "Minimal",
        "low" => "Low",
        "medium" => "Medium",
        "high" => "High",
        "xhigh" => "Extra High",
        "max" => "Maximum",
        _ => effort
    };
}

/// <summary>macOS MeetingTextGenerationClient.model and the summary_thinking model lookup.</summary>
public static class MeetingSummaryModels
{
    public const string DefaultOpenAIModel = "gpt-5.4-mini";
    public const string DefaultOpenRouterModel = "stepfun/step-3.5-flash:free";

    /// <summary>
    /// The models this build knows for a provider, or null for a server that has models of its own. A saved id that
    /// is not here can still be right: only the user, in Settings, can decide to use it.
    /// </summary>
    public static IReadOnlyList<string>? KnownModels(string provider) => provider switch
    {
        SummaryProviderDisclosure.ChatGpt => [.. ChatGptResponsesClient.Models.Select(model => model.Id)],
        SummaryProviderDisclosure.Anthropic => [.. AnthropicMessagesClient.Models.Select(model => model.Id)],
        SummaryProviderDisclosure.ClaudeCode => ["CLI default", .. ClaudeCodeSummarizer.Models.Select(model => model.Id).Where(id => id.Length > 0)],
        SummaryProviderDisclosure.OpenAI => ReasoningEffortPolicy.KnownModels,
        SummaryProviderDisclosure.OpenRouter => [DefaultOpenRouterModel, .. ReasoningEffortPolicy.KnownModels.Select(model => "openai/" + model)],
        _ => null
    };

    public static string Provider(MuesliSettings settings) => settings.MeetingSummaryProvider.Trim().ToLowerInvariant();

    public static string Model(MuesliSettings settings) => Provider(settings) switch
    {
        SummaryProviderDisclosure.ChatGpt => ChatGptResponsesClient.NormalizeModel(settings.ChatGptModel),
        SummaryProviderDisclosure.Anthropic => AnthropicMessagesClient.NormalizeModel(settings.AnthropicModel),
        SummaryProviderDisclosure.ClaudeCode => settings.ClaudeCodeModel.Trim() is { Length: > 0 } model ? model : "CLI default",
        SummaryProviderDisclosure.OpenAI => settings.OpenAIModel.Trim() is { Length: > 0 } model ? model : DefaultOpenAIModel,
        SummaryProviderDisclosure.OpenRouter => settings.OpenRouterModel.Trim() is { Length: > 0 } model ? model : DefaultOpenRouterModel,
        SummaryProviderDisclosure.Ollama => settings.OllamaModel.Trim(),
        SummaryProviderDisclosure.LmStudio => settings.LmStudioModel.Trim(),
        SummaryProviderDisclosure.CustomLlm => settings.CustomLlmModel.Trim(),
        _ => ""
    };

    /// <summary>The model whose thinking levels apply; OpenRouter's OpenAI models use the bare model name.</summary>
    public static string PolicyModel(MuesliSettings settings)
    {
        var model = Model(settings);
        return Provider(settings) == SummaryProviderDisclosure.OpenRouter && model.StartsWith("openai/", StringComparison.OrdinalIgnoreCase)
            ? model["openai/".Length..] : model;
    }

    /// <summary>The thinking level chat sends, or null for a provider or model that takes none.</summary>
    public static string? Effort(MuesliSettings settings) =>
        Provider(settings) is SummaryProviderDisclosure.ChatGpt or SummaryProviderDisclosure.OpenAI or SummaryProviderDisclosure.OpenRouter
            ? ReasoningEffortPolicy.Resolved(PolicyModel(settings), settings.MeetingSummaryReasoningEffort) : null;
}
