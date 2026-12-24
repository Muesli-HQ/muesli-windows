namespace Muesli.Windows.Services;

public enum MeetingChatProviderIssue { None, NotConnected, MissingApiKey, SignInRequired, MissingModel, AppNotFound }

public sealed record MeetingChatProviderStatus(MeetingChatProviderIssue Issue, string Message)
{
    private static readonly IReadOnlyDictionary<string, string> ApiKeyVariables = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [SummaryProviderDisclosure.OpenAI] = "OPENAI_API_KEY",
        [SummaryProviderDisclosure.OpenRouter] = "OPENROUTER_API_KEY",
        [SummaryProviderDisclosure.Anthropic] = "ANTHROPIC_API_KEY",
        [SummaryProviderDisclosure.Gemini] = GeminiTextClient.ApiKeyEnvironmentVariable
    };

    public static MeetingChatProviderStatus Ready { get; } = new(MeetingChatProviderIssue.None, "");

    public bool IsReady => Issue == MeetingChatProviderIssue.None;

    public static MeetingChatProviderStatus For(
        MuesliSettings settings, bool isChatGptSignedIn,
        Func<string, string?>? environment = null, Func<string?, string?>? locateClaudeCode = null)
    {
        var provider = SummaryProviderDisclosure.For(settings.MeetingSummaryProvider);
        switch (provider.Id)
        {
            case SummaryProviderDisclosure.Local:
                return new(MeetingChatProviderIssue.NotConnected, "Chat needs an AI provider. Connect one in Settings to ask questions.");
            case SummaryProviderDisclosure.ChatGpt:
                return isChatGptSignedIn ? Ready
                    : new(MeetingChatProviderIssue.SignInRequired, "Sign in to ChatGPT in Settings to use Chat.");
            case SummaryProviderDisclosure.ClaudeCode:
                return (locateClaudeCode ?? ClaudeCodeSummarizer.LocateExecutable)(settings.ClaudeCodeExecutablePath) is not null ? Ready
                    : new(MeetingChatProviderIssue.AppNotFound, "Claude Code was not found on this PC. Install it or set its location in Settings.");
        }
        if (ApiKeyVariables.TryGetValue(provider.Id, out var variable) && !HasKey(settings, provider.Id, (environment ?? Environment.GetEnvironmentVariable)(variable)))
            return new(MeetingChatProviderIssue.MissingApiKey, $"Add your {provider.DisplayName} key in Settings to use Chat.");
        return MeetingSummaryModels.Model(settings).Trim().Length > 0 ? Ready
            : new(MeetingChatProviderIssue.MissingModel, $"Choose a model for {provider.DisplayName} in Settings to use Chat.");
    }

    private static bool HasKey(MuesliSettings settings, string provider, string? fromEnvironment) =>
        !string.IsNullOrWhiteSpace(fromEnvironment) || !string.IsNullOrWhiteSpace(provider switch
        {
            SummaryProviderDisclosure.OpenAI => settings.ResolvedOpenAIApiKey,
            SummaryProviderDisclosure.OpenRouter => settings.ResolvedOpenRouterApiKey,
            SummaryProviderDisclosure.Anthropic => settings.ResolvedAnthropicApiKey,
            _ => settings.ResolvedGeminiApiKey
        });
}
