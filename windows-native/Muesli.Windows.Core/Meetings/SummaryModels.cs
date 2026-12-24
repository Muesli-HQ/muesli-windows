namespace Muesli.Windows.Services;

/// <summary>macOS SummaryModelPreset (2f10b23d). The first entry is the default an empty setting means.</summary>
public sealed record SummaryModelPreset(string Id, string Label)
{
    public static IReadOnlyList<SummaryModelPreset> OpenAIModels { get; } =
    [
        new("gpt-6.2-sol", "GPT-6.2 Sol (default)"), new("gpt-6.2-astra", "GPT-6.2 Astra"),
        new("gpt-6.1-terra", "GPT-6.1 Terra"), new("gpt-6.1-sol", "GPT-6.1 Sol"),
        new("gpt-6-astra", "GPT-6 Astra"), new("gpt-6-sol", "GPT-6 Sol"),
        new("gpt-6-luna", "GPT-6 Luna"), new("chat-latest", "Chat Latest (Instant)")
    ];

    public static IReadOnlyList<SummaryModelPreset> GeminiModels { get; } =
    [
        new("gemini-helium", "Gemini Helium (default)"), new("gemini-4-hydrogen", "Gemini 4 Hydrogen"),
        new("gemini-4-neon", "Gemini 4 Neon"), new("gemini-4-carbon", "Gemini 4 Carbon"),
        new("gemini-3.5-flash-lite", "Gemini 3.5 Flash-Lite")
    ];
}

/// <summary>
/// macOS ReasoningEffortPolicy: thinking levels shared by OpenAI API and ChatGPT requests. An unsupported
/// preference falls back to the model's default instead of sending an invalid API value.
/// </summary>
public static class ReasoningEffortPolicy
{
    private static readonly string[] Standard = ["none", "low", "medium", "high", "xhigh"];
    private static readonly string[] Wide = ["none", "low", "medium", "high", "xhigh", "max"];
    private static readonly string[] Sol = ["low", "medium", "high", "xhigh", "max"];

    private static (string[] Efforts, string Default)? Capabilities(string model) => model.Trim() switch
    {
        "gpt-5.4-mini" or "gpt-5.4" or "gpt-5.4-nano" or "gpt-5.2" => (Standard, "none"),
        "gpt-5.4-pro" => (["medium", "high", "xhigh"], "medium"),
        "gpt-6-astra" => (Sol, "high"),
        "gpt-6.2-sol" or "gpt-6.2-astra" or "gpt-6.1-terra" or "gpt-6.1-sol" => (Sol, "medium"),
        "gpt-6-sol" or "gpt-6-luna" => (Wide, "medium"),
        "gpt-5.6-sol" or "gpt-5.6-terra" or "gpt-5.6-luna" => (Wide, "high"),
        "gpt-5-mini" => (["minimal", "low", "medium", "high"], "medium"),
        _ => null
    };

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
    public const string DefaultOpenRouterModel = "stepfun/step-3.5-flash:free";

    public static string Provider(MuesliSettings settings) => settings.MeetingSummaryProvider.Trim().ToLowerInvariant();

    public static string Model(MuesliSettings settings) => Provider(settings) switch
    {
        SummaryProviderDisclosure.ChatGpt => ChatGptResponsesClient.NormalizeModel(settings.ChatGptModel),
        SummaryProviderDisclosure.Anthropic => AnthropicMessagesClient.NormalizeModel(settings.AnthropicModel),
        SummaryProviderDisclosure.Gemini => GeminiTextClient.NormalizeModel(settings.GeminiModel),
        SummaryProviderDisclosure.ClaudeCode => settings.ClaudeCodeModel.Trim() is { Length: > 0 } model ? model : "CLI default",
        SummaryProviderDisclosure.OpenAI => settings.OpenAIModel.Trim() is { Length: > 0 } model ? model : SummaryModelPreset.OpenAIModels[0].Id,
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
