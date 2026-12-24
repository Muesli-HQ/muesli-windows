namespace Muesli.Windows.Services;

public sealed record CleanupSource(string Id, string Label);

public static class CleanupSources
{
    public const string ThisPc = SummaryProviderDisclosure.Local;
    private const string DelayNote = " This can add a moment before pasting.";

    public static IReadOnlyList<CleanupSource> All { get; } =
        SummaryProviderDisclosure.Available
            .Select(provider => new CleanupSource(provider.Id, provider.Id == ThisPc ? "This PC" : provider.DisplayName))
            .ToList();

    public static int IndexOf(string? id)
    {
        var index = All.TakeWhile(source => !source.Id.Equals(id?.Trim(), StringComparison.OrdinalIgnoreCase)).Count();
        return index < All.Count ? index : 0;
    }

    public static string Disclosure(string? id, string? ollamaEndpoint, string? lmStudioEndpoint, string? customEndpoint)
    {
        var source = All[IndexOf(id)].Id;
        if (source == ThisPc) return "Refines dictated text on this PC. Nothing leaves your computer.";
        var name = ShortName(source);
        if (!SummaryProviderDisclosure.LeavesMachine(source, ollamaEndpoint, lmStudioEndpoint, customEndpoint))
        {
            return $"Sends dictated text to {name} on this PC. Nothing leaves your computer while the address stays on localhost.";
        }

        return source switch
        {
            SummaryProviderDisclosure.ChatGpt =>
                "Sends dictated text to ChatGPT over the internet, using your ChatGPT account." + DelayNote,
            SummaryProviderDisclosure.ClaudeCode =>
                "Sends dictated text to Claude over the internet, using the Claude Code sign-in on this PC." + DelayNote,
            SummaryProviderDisclosure.Ollama or SummaryProviderDisclosure.LmStudio or SummaryProviderDisclosure.CustomLlm =>
                $"Sends dictated text to {name}, which is not on this PC." + DelayNote,
            _ => $"Sends dictated text to {name} over the internet, using your API key." + DelayNote,
        };
    }

    private static string ShortName(string id) => id switch
    {
        SummaryProviderDisclosure.OpenAI => "OpenAI",
        SummaryProviderDisclosure.Anthropic => "Anthropic",
        SummaryProviderDisclosure.Gemini => "Google Gemini",
        SummaryProviderDisclosure.OpenRouter => "OpenRouter",
        SummaryProviderDisclosure.Ollama => "your Ollama server",
        SummaryProviderDisclosure.LmStudio => "your LM Studio server",
        SummaryProviderDisclosure.CustomLlm => "your custom endpoint",
        _ => All[IndexOf(id)].Label,
    };
}
