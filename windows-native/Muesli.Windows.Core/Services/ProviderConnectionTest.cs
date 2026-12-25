using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Muesli.Windows.Services.Chat;

namespace Muesli.Windows.Services;

public enum ProviderConnectionStatus { Works, WrongKey, NoNetwork, ModelNotFound, Other }

public sealed record ProviderConnectionResult(ProviderConnectionStatus Status, string Message)
{
    public bool Works => Status == ProviderConnectionStatus.Works;
}

public static class ProviderConnectionTest
{
    private const int SmallestAnswerTokens = 16;
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(30);
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public static async Task<ProviderConnectionResult> RunAsync(
        string provider, MuesliSettings settings, CancellationToken cancellationToken, HttpClient? httpClient = null)
    {
        var id = SummaryProviderDisclosure.For(provider).Id;
        settings = settings with { MeetingSummaryProvider = id };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(AnswerLimit);
        try
        {
            await AskAsync(id, settings, httpClient ?? Http, limit.Token).ConfigureAwait(false);
            return new(ProviderConnectionStatus.Works,
                id == SummaryProviderDisclosure.Local ? "Runs on this PC. No connection is needed." : $"Connected to {ProviderFailureText.Name(id)}.");
        }
        catch (SummaryProviderException exception) { return Failed(exception.SafeReason); }
        catch (ChatGptAuthException) { return Failed("not-signed-in"); }
        catch (HttpRequestException)
        {
            return new(ProviderConnectionStatus.NoNetwork, LocalChatToolTransport.SupportsProvider(id)
                ? $"muesli could not reach {ProviderFailureText.Name(id)}. Check that it is running and that the address is right."
                : $"muesli could not reach {ProviderFailureText.Name(id)}. Check your internet connection.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return Failed("timeout"); }

        ProviderConnectionResult Failed(string reason) => new(StatusOf(reason), reason == "http-404" || reason == "model-not-installed"
            ? $"{ProviderFailureText.Name(id)} does not have the model “{MeetingSummaryModels.Model(settings)}”."
            : ProviderFailureText.Describe(reason, id));
    }

    private static ProviderConnectionStatus StatusOf(string reason) => reason switch
    {
        "missing-key" or "not-signed-in" or "claude-code-signed-out" or "http-401" or "http-403" => ProviderConnectionStatus.WrongKey,
        "missing-model" or "model-not-installed" or "http-404" => ProviderConnectionStatus.ModelNotFound,
        "timeout" => ProviderConnectionStatus.NoNetwork,
        _ => ProviderConnectionStatus.Other
    };

    private static async Task AskAsync(string provider, MuesliSettings settings, HttpClient http, CancellationToken cancellationToken)
    {
        var model = Uri.EscapeDataString(MeetingSummaryModels.Model(settings));
        switch (provider)
        {
            case SummaryProviderDisclosure.OpenAI:
                await SendAsync(http, WithBearer(new(HttpMethod.Get, $"https://api.openai.com/v1/models/{model}"),
                    MeetingSummaryTextGenerator.Key("OPENAI_API_KEY", settings.ResolvedOpenAIApiKey)), cancellationToken).ConfigureAwait(false);
                break;
            case SummaryProviderDisclosure.Anthropic:
                await SendAsync(http, AnthropicMessagesClient.BuildModelRequest(
                    MeetingSummaryTextGenerator.Key("ANTHROPIC_API_KEY", settings.ResolvedAnthropicApiKey), settings.AnthropicModel), cancellationToken).ConfigureAwait(false);
                break;
            case SummaryProviderDisclosure.Gemini:
                await SendAsync(http, GeminiTextClient.BuildModelRequest(
                    MeetingSummaryTextGenerator.Key(GeminiTextClient.ApiKeyEnvironmentVariable, settings.ResolvedGeminiApiKey), settings.GeminiModel), cancellationToken).ConfigureAwait(false);
                break;
            case SummaryProviderDisclosure.OpenRouter:
                var question = WithBearer(new(HttpMethod.Post, "https://openrouter.ai/api/v1/chat/completions"),
                    MeetingSummaryTextGenerator.Key("OPENROUTER_API_KEY", settings.ResolvedOpenRouterApiKey));
                question.Content = MeetingSummaryTextGenerator.Json(SmallestQuestion(settings, "max_tokens"));
                await SendAsync(http, question, cancellationToken).ConfigureAwait(false);
                break;
            case SummaryProviderDisclosure.CustomLlm:
                await SendAsync(http, LocalChatToolTransport.Request(settings, SmallestQuestion(settings,
                    MeetingSummaryService.IsOpenAI(LocalChatToolTransport.Endpoint(settings)) ? "max_completion_tokens" : "max_tokens")), cancellationToken).ConfigureAwait(false);
                break;
            case SummaryProviderDisclosure.Ollama:
                await SendAsync(http, LocalChatToolTransport.Request(settings, new JsonObject { ["model"] = MeetingSummaryModels.Model(settings) },
                    new Uri(LocalChatToolTransport.Endpoint(settings), "/api/show")), cancellationToken).ConfigureAwait(false);
                break;
            case SummaryProviderDisclosure.LmStudio:
                var models = await SendAsync(http, LocalChatToolTransport.Request(settings, null,
                    new Uri(LocalChatToolTransport.Endpoint(settings), "/v1/models")), cancellationToken).ConfigureAwait(false);
                if ((models?["data"] as JsonArray ?? []).All(entry => MeetingNativeToolTransport.Str(entry?["id"]) != MeetingSummaryModels.Model(settings)))
                    throw new SummaryProviderException("model-not-installed");
                break;
            case SummaryProviderDisclosure.ChatGpt:
                await MeetingSummaryService.CompleteWithChatGptAsync("Reply with OK.", "OK", http, cancellationToken,
                    MeetingSummaryModels.Model(settings)).ConfigureAwait(false);
                break;
            case SummaryProviderDisclosure.ClaudeCode:
                var status = await ClaudeCodeSummarizer.CheckStatusAsync(settings.ClaudeCodeExecutablePath).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (status != ClaudeCodeStatus.SignedIn)
                    throw new SummaryProviderException(status == ClaudeCodeStatus.SignedOut ? "claude-code-signed-out"
                        : status == ClaudeCodeStatus.Unknown ? "claude-code-failed" : "claude-code-not-found");
                break;
        }
    }

    private static JsonObject SmallestQuestion(MuesliSettings settings, string limitName) => new()
    {
        ["model"] = MeetingSummaryModels.Model(settings), ["stream"] = false, [limitName] = SmallestAnswerTokens,
        ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "OK" })
    };

    private static HttpRequestMessage WithBearer(HttpRequestMessage message, string key)
    {
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return message;
    }

    private static async Task<JsonObject?> SendAsync(HttpClient http, HttpRequestMessage message, CancellationToken cancellationToken)
    {
        using (message)
        {
            var (payload, status) = await LocalChatToolTransport.ReadAsync(http, message, cancellationToken).ConfigureAwait(false);
            if (payload?["error"] is JsonObject error)
            {
                if (GeminiTextClient.IsInvalidKey(error)) status = 401;
                else if (MeetingNativeToolTransport.Str(error["message"])?.Contains("not a valid model", StringComparison.OrdinalIgnoreCase) == true) status = 404;
                else if (status is >= 200 and < 300 && error["code"] is JsonValue code && code.TryGetValue<int>(out var reported)) status = reported;
            }
            return status is >= 200 and < 300 ? payload : throw new SummaryProviderException($"http-{status}");
        }
    }
}
