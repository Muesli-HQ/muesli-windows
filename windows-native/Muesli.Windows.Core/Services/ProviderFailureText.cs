namespace Muesli.Windows.Services;

public static class ProviderFailureText
{
    public static string Name(string? provider) => SummaryProviderDisclosure.For(provider).Id switch
    {
        SummaryProviderDisclosure.OpenAI => "OpenAI",
        SummaryProviderDisclosure.Anthropic => "Anthropic",
        SummaryProviderDisclosure.Gemini => "Gemini",
        SummaryProviderDisclosure.OpenRouter => "OpenRouter",
        SummaryProviderDisclosure.Ollama => "Ollama",
        SummaryProviderDisclosure.LmStudio => "LM Studio",
        SummaryProviderDisclosure.CustomLlm => "Your custom AI server",
        SummaryProviderDisclosure.ChatGpt => "ChatGPT",
        SummaryProviderDisclosure.ClaudeCode => "Claude Code",
        _ => "This PC"
    };

    public static string Describe(string reason, string? provider) => Explain(reason, Name(provider));

    internal static string Explain(string reason, string name) => reason switch
    {
        "missing-key" => $"No key is saved for {name}. Add it in Settings.",
        "not-signed-in" => "ChatGPT is not signed in. Sign in again in Settings.",
        "missing-model" => $"No model is chosen for {name}. Choose one in Settings.",
        "invalid-endpoint" => $"The address for {name} is not valid. Check it in Settings.",
        "model-not-installed" or "http-404" => $"{name} does not have the chosen model. Check the model in Settings.",
        "timeout" => $"{name} took too long to answer.",
        "empty-response" => $"{name} sent an empty answer.",
        "incomplete-response" => $"{name} stopped before its answer was finished.",
        "output-limit-reached" => $"{name}'s answer was cut off because it reached its length limit.",
        "context-window-exceeded" or "input-too-large" => $"The text is too long for {name}.",
        "refused" => $"{name} declined to answer because of its content rules.",
        "malformed-response" => $"{name} sent an answer muesli could not read.",
        "claude-code-not-found" => "Claude Code is not installed on this PC.",
        "claude-code-signed-out" => "Claude Code is not signed in. Run \"claude auth login\" in a terminal.",
        "claude-code-failed" => "Claude Code stopped with an error.",
        "http-401" or "http-403" when name == "ChatGPT" => "ChatGPT did not accept the sign-in. Sign in again in Settings.",
        "http-401" or "http-403" => $"{name} did not accept the key. Check it in Settings.",
        "http-402" => $"{name} says the account is out of credit.",
        "http-429" => $"{name} says a usage limit is reached. Wait a moment and try again.",
        _ when HttpStatus(reason) is >= 500 => $"{name} is not available right now. Try again in a moment.",
        _ when HttpStatus(reason) is { } status => $"{name} refused the request (error {status}).",
        _ => $"{name} could not complete the request. Check your connection and try again."
    };

    internal static int? HttpStatus(string reason) =>
        reason.StartsWith("http-", StringComparison.Ordinal) && int.TryParse(reason.AsSpan("http-".Length), out var status) ? status : null;
}
