using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Services;

/// <summary>A provider in the chat model picker. <see cref="Models"/> is empty when the model is typed in Settings.</summary>
public sealed record ChatProviderChoice(string Id, string Name, string Disclosure, bool IsCurrent, bool IsUsable,
    string CurrentModelId, IReadOnlyList<(string Id, string Label)> Models);

/// <summary>The AI providers chat can use. Chat shares the provider, model and thinking level with meeting notes.</summary>
public static class ChatProviders
{
    /// <summary>macOS canUseSummaryProvider: whether the provider is set up, without contacting it.</summary>
    public static bool CanUse(MuesliSettings settings, string provider) => provider switch
    {
        SummaryProviderDisclosure.ChatGpt => ChatGptAuthManager.Shared?.IsSignedIn == true,
        SummaryProviderDisclosure.OpenAI => HasKey("OPENAI_API_KEY", settings.ResolvedOpenAIApiKey),
        SummaryProviderDisclosure.OpenRouter => HasKey("OPENROUTER_API_KEY", settings.ResolvedOpenRouterApiKey),
        SummaryProviderDisclosure.Anthropic => HasKey("ANTHROPIC_API_KEY", settings.ResolvedAnthropicApiKey),
        SummaryProviderDisclosure.Gemini => GeminiTextClient.ResolveApiKey(settings).Length > 0,
        SummaryProviderDisclosure.ClaudeCode => ClaudeCodeSummarizer.LocateExecutable(settings.ClaudeCodeExecutablePath) is not null,
        SummaryProviderDisclosure.Ollama => true,
        SummaryProviderDisclosure.LmStudio => settings.LmStudioModel.Trim().Length > 0,
        SummaryProviderDisclosure.CustomLlm => settings.CustomLlmModel.Trim().Length > 0 && settings.CustomLlmEndpoint.Trim().Length > 0,
        _ => false
    };

    /// <summary>Every provider that is a language model; the built-in local notes are not one.</summary>
    public static IReadOnlyList<ChatProviderChoice> Choices(MuesliSettings settings)
    {
        var current = MeetingSummaryModels.Provider(settings);
        return SummaryProviderDisclosure.Available.Where(provider => MeetingSummaryService.IsModelProvider(provider.Id)).Select(provider =>
        {
            var model = MeetingSummaryModels.Model(settings with { MeetingSummaryProvider = provider.Id });
            List<(string Id, string Label)> models = provider.Id switch
            {
                SummaryProviderDisclosure.ChatGpt => [.. ChatGptResponsesClient.Models.Select(item => (item.Id, item.Label))],
                SummaryProviderDisclosure.Anthropic => [.. AnthropicMessagesClient.Models.Select(item => (item.Id, item.Label))],
                SummaryProviderDisclosure.Gemini => [.. SummaryModelPreset.GeminiModels.Select(item => (item.Id, item.Label))],
                SummaryProviderDisclosure.ClaudeCode => [.. ClaudeCodeSummarizer.Models],
                _ => []
            };
            if (provider.Id == SummaryProviderDisclosure.ClaudeCode) model = settings.ClaudeCodeModel.Trim();
            // A saved model this build does not list is still shown as selected.
            if (models.Count > 0 && models.All(item => !string.Equals(item.Id, model, StringComparison.OrdinalIgnoreCase))) models.Add((model, model));
            return new ChatProviderChoice(provider.Id, provider.DisplayName,
                SummaryProviderDisclosure.DisclosureFor(provider.Id, settings.OllamaEndpoint, settings.LmStudioEndpoint, settings.CustomLlmEndpoint),
                provider.Id == current, CanUse(settings, provider.Id), model, models);
        }).ToList();
    }

    public static MuesliSettings WithModel(MuesliSettings settings, string provider, string model) => provider switch
    {
        SummaryProviderDisclosure.ChatGpt => settings with { ChatGptModel = model },
        SummaryProviderDisclosure.ClaudeCode => settings with { ClaudeCodeModel = model },
        SummaryProviderDisclosure.Anthropic => settings with { AnthropicModel = model },
        SummaryProviderDisclosure.Gemini => settings with { GeminiModel = model },
        _ => settings
    };

    private static bool HasKey(string environmentName, string saved) =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(environmentName)) || !string.IsNullOrWhiteSpace(saved);
}
