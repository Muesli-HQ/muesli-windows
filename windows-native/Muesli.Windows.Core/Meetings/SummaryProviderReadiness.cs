namespace Muesli.Windows.Services;

/// <summary>macOS canUseSummaryProvider: whether a notes and chat provider is set up, without contacting it.</summary>
public static class SummaryProviderReadiness
{
    public const string OpenAIKeyVariable = "OPENAI_API_KEY";
    public const string OpenRouterKeyVariable = "OPENROUTER_API_KEY";
    public const string AnthropicKeyVariable = "ANTHROPIC_API_KEY";
    public const string CustomKeyVariable = "MUESLI_CUSTOM_LLM_API_KEY";

    public static bool HasEnvironmentKey(string name) => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name));

    /// <summary>False for the built-in local notes, which are not a language model.</summary>
    public static bool CanUse(MuesliSettings settings, string provider) => provider switch
    {
        SummaryProviderDisclosure.ChatGpt => ChatGptAuthManager.Shared?.IsSignedIn == true,
        SummaryProviderDisclosure.OpenAI => HasKey(OpenAIKeyVariable, settings.ResolvedOpenAIApiKey),
        SummaryProviderDisclosure.OpenRouter => HasKey(OpenRouterKeyVariable, settings.ResolvedOpenRouterApiKey),
        SummaryProviderDisclosure.Anthropic => HasKey(AnthropicKeyVariable, settings.ResolvedAnthropicApiKey),
        SummaryProviderDisclosure.ClaudeCode => ClaudeCodeSummarizer.LocateExecutable(settings.ClaudeCodeExecutablePath) is not null,
        SummaryProviderDisclosure.Ollama => true,
        SummaryProviderDisclosure.LmStudio => settings.LmStudioModel.Trim().Length > 0,
        SummaryProviderDisclosure.CustomLlm => settings.CustomLlmModel.Trim().Length > 0 && settings.CustomLlmEndpoint.Trim().Length > 0,
        _ => false
    };

    private static bool HasKey(string environmentName, string saved) => HasEnvironmentKey(environmentName) || !string.IsNullOrWhiteSpace(saved);
}
