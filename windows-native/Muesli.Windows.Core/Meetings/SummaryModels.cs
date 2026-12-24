namespace Muesli.Windows.Services;

/// <summary>macOS SummaryModelPreset (2f10b23d). The first entry is the default an empty setting means.</summary>
public sealed record SummaryModelPreset(string Id, string Label, int? ContextWindowTokens = null)
{
    private const int MillionTokenContext = 1_050_000;
    private const int GeminiContext = 1_048_576;

    public static IReadOnlyList<SummaryModelPreset> OpenAIModels { get; } =
    [
        new("gpt-6.2-sol", "GPT-6.2 Sol (default)", MillionTokenContext), new("gpt-6.2-astra", "GPT-6.2 Astra", MillionTokenContext),
        new("gpt-6.1-terra", "GPT-6.1 Terra", MillionTokenContext), new("gpt-6.1-sol", "GPT-6.1 Sol", MillionTokenContext),
        new("gpt-6-astra", "GPT-6 Astra", MillionTokenContext), new("gpt-6-sol", "GPT-6 Sol", MillionTokenContext),
        new("gpt-6-luna", "GPT-6 Luna", MillionTokenContext), new("chat-latest", "Chat Latest (Instant)")
    ];

    public static IReadOnlyList<SummaryModelPreset> ChatGptModels { get; } =
    [
        new("gpt-6.2-sol", "GPT-6.2 Sol (default)", 500_000), new("gpt-6.2-astra", "GPT-6.2 Astra", 272_000),
        new("gpt-6.1-terra", "GPT-6.1 Terra", 500_000), new("gpt-6.1-sol", "GPT-6.1 Sol", 500_000),
        new("gpt-6-astra", "GPT-6 Astra"), new("gpt-6-sol", "GPT-6 Sol"), new("gpt-6-luna", "GPT-6 Luna")
    ];

    public static IReadOnlyList<SummaryModelPreset> GeminiModels { get; } =
    [
        new("gemini-helium", "Gemini Helium (default)", GeminiContext), new("gemini-4-hydrogen", "Gemini 4 Hydrogen", GeminiContext),
        new("gemini-4-neon", "Gemini 4 Neon", GeminiContext), new("gemini-4-carbon", "Gemini 4 Carbon", GeminiContext),
        new("gemini-3.5-flash-lite", "Gemini 3.5 Flash-Lite", GeminiContext)
    ];

    public static IReadOnlyList<SummaryModelPreset> AnthropicModels { get; } =
        AnthropicMessagesClient.Models.Select(model => new SummaryModelPreset(model.Id, model.Label)).ToList();

    public static IReadOnlyList<SummaryModelPreset> ClaudeCodeModels { get; } =
    [
        new("", "Claude Code default"), new("sonnet", "Claude Sonnet"), new("opus", "Claude Opus"), new("haiku", "Claude Haiku")
    ];

    /// <summary>The preset list a provider's model menu offers; empty for free-text providers.</summary>
    public static IReadOnlyList<SummaryModelPreset> For(string provider) => provider switch
    {
        "chatgpt" => ChatGptModels,
        "openai" => OpenAIModels,
        "gemini" => GeminiModels,
        "anthropic" => AnthropicModels,
        "claude_code" => ClaudeCodeModels,
        _ => []
    };

    public static IReadOnlyList<SummaryModelPreset> MenuPresets(string provider, string currentModel)
    {
        var presets = For(provider);
        var model = currentModel.Trim();
        return model.Length == 0 || presets.Any(preset => preset.Id == model)
            ? presets
            : [.. presets, new SummaryModelPreset(model, presets.Count == 0 ? model : $"Custom: {model}")];
    }
}

/// <summary>
/// macOS ReasoningEffortPolicy: reasoning levels shared by OpenAI API and ChatGPT requests. An unsupported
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
    public static string Provider(MuesliSettings settings) => settings.MeetingSummaryProvider.Trim().ToLowerInvariant();

    public static string Model(MuesliSettings settings) => Provider(settings) switch
    {
        "chatgpt" => FirstConfigured(settings.ChatGptModel, settings.ChatGptSummaryModel, SummaryModelPreset.ChatGptModels[0].Id),
        "openai" => FirstConfigured(settings.OpenAIModel, SummaryModelPreset.OpenAIModels[0].Id),
        "gemini" => GeminiTextClient.NormalizeModel(settings.GeminiModel),
        "anthropic" => AnthropicMessagesClient.NormalizeModel(settings.AnthropicModel),
        "claude_code" => settings.ClaudeCodeModel,
        "openrouter" => settings.OpenRouterModel,
        "ollama" => settings.OllamaModel,
        "lmstudio" => settings.LmStudioModel,
        "custom" => settings.CustomLlmModel,
        _ => ""
    };

    public static MuesliSettings WithModel(MuesliSettings settings, string provider, string model)
    {
        var id = model.Trim();
        return provider switch
        {
            "chatgpt" => settings with { ChatGptModel = id, ChatGptSummaryModel = "" },
            "openai" => settings with { OpenAIModel = id },
            "gemini" => settings with { GeminiModel = id },
            "anthropic" => settings with { AnthropicModel = id },
            "claude_code" => settings with { ClaudeCodeModel = id },
            "openrouter" => settings with { OpenRouterModel = id },
            "ollama" => settings with { OllamaModel = id },
            "lmstudio" => settings with { LmStudioModel = id },
            "custom" => settings with { CustomLlmModel = id },
            _ => settings
        };
    }

    public static int? ContextWindowTokens(MuesliSettings settings)
    {
        var model = Model(settings);
        return SummaryModelPreset.For(Provider(settings)).FirstOrDefault(preset => preset.Id == model)?.ContextWindowTokens;
    }

    private static string FirstConfigured(params string?[] candidates) =>
        candidates.Select(candidate => candidate?.Trim() ?? "").First(candidate => candidate.Length > 0);

    /// <summary>The model whose reasoning levels apply; OpenRouter OpenAI models use the bare model name.</summary>
    public static string PolicyModel(MuesliSettings settings)
    {
        var provider = settings.MeetingSummaryProvider.Trim().ToLowerInvariant();
        var model = Model(settings);
        return provider == "openrouter" && model.StartsWith("openai/", StringComparison.OrdinalIgnoreCase) ? model["openai/".Length..] : model;
    }

    /// <summary>The reasoning effort meeting summaries and Ask Meetings send, or null for none.</summary>
    public static string? Effort(MuesliSettings settings) =>
        ReasoningEffortPolicy.Resolved(PolicyModel(settings), settings.MeetingSummaryReasoningEffort);
}
