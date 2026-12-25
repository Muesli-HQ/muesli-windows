using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Muesli.Windows.Services.Chat;

/// <summary>macOS MeetingTextGenerationRequest. OutputTokenLimit caps reasoning plus visible output.
/// OnReasoningSummary receives the provider's public reasoning summary so far (ChatGPT, OpenAI) and
/// OnAnswerPreview the answer text as it arrives; both are transient display text and are never saved.</summary>
public sealed record MeetingTextGenerationRequest(string System, string User, int MaxOutputTokens = 1_500, int? OutputTokenLimit = null,
    Func<string, Task>? OnReasoningSummary = null)
{
    public Func<string, Task>? OnAnswerPreview { get; init; }
    public IReadOnlyList<ChatImageInput> Images { get; init; } = [];

    internal int OutputTokens(bool reasons)
    {
        var wanted = reasons ? Math.Max(MaxOutputTokens, MeetingNativeToolTransport.ReasoningOutputTokens) : MaxOutputTokens;
        return Math.Min(wanted, Math.Max(1, OutputTokenLimit ?? wanted));
    }
}

/// <summary>macOS MeetingTextGenerating: the text transport chat answers through.</summary>
public interface IMeetingTextGenerator
{
    string Provider { get; }
    string Model { get; }
    Task<string> GenerateAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken);

    /// <summary>Test generators opt out of background conversation titles unless they override this.</summary>
    Task<string?> GenerateTitleAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    /// <summary>Finds out what the selected model can do before a turn relies on it.</summary>
    Task<IMeetingTextGenerator> PrepareForChatAsync(CancellationToken cancellationToken) => Task.FromResult(this);
    int? ChatContextTokens => null;
    bool SupportsNativeTools => false;
    bool SupportsImages => ChatFileReader.SupportsImages(Provider);
    Task<MeetingNativeToolResponse> GenerateNativeAsync(MeetingNativeToolRequest request, CancellationToken cancellationToken) =>
        throw new SummaryProviderException("unsupported-provider");
}

/// <summary>
/// macOS MeetingTextGenerationClient over the configured meeting-summary provider. "local" is keyword
/// notes with no model behind it, so chat fails closed there with a connection prompt.
/// </summary>
public sealed class MeetingSummaryTextGenerator(MuesliSettings settings, HttpClient? httpClient = null, LocalChatCapabilities? local = null)
    : IMeetingTextGenerator
{
    // HttpClient stops timing a streamed response once its headers arrive, so RequestTimeout is the limit.
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>One request may think for minutes, but a stalled reply or heartbeats must not hold a chat
    /// open indefinitely. Covers the whole request, including reading the reply.</summary>
    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(300);

    private readonly HttpClient _http = httpClient ?? Http;

    public string Provider { get; } = MeetingSummaryModels.Provider(settings);

    public string Model => MeetingSummaryModels.Model(settings);

    public int? ChatContextTokens => local?.ContextTokens;

    /// <summary>By provider; for OpenRouter only OpenAI Responses families, and for local servers only once
    /// the server has shown that the loaded model really calls tools.</summary>
    public bool SupportsNativeTools
    {
        get
        {
            if (LocalChatToolTransport.SupportsProvider(Provider)) return local?.NativeTools == true;
            if (Provider is SummaryProviderDisclosure.ChatGpt or SummaryProviderDisclosure.OpenAI) return true;
            if (Provider != SummaryProviderDisclosure.OpenRouter) return false;
            var model = Model.ToLowerInvariant();
            return model.StartsWith("openai/gpt-", StringComparison.Ordinal) || new[] { "openai/o1", "openai/o3", "openai/o4" }
                .Any(family => model == family || model.StartsWith(family + "-", StringComparison.Ordinal) || model.StartsWith(family + ":", StringComparison.Ordinal));
        }
    }

    public async Task<IMeetingTextGenerator> PrepareForChatAsync(CancellationToken cancellationToken)
    {
        if (local is not null || !LocalChatToolTransport.SupportsProvider(Provider)) return this;
        return new MeetingSummaryTextGenerator(settings, httpClient, await Guarded(token => LocalChatToolTransport.DetectAsync(settings, _http, token), cancellationToken)) { RequestTimeout = RequestTimeout };
    }

    public Task<string> GenerateAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!MeetingSummaryService.IsModelProvider(Provider)) throw new SummaryProviderException("no-model-provider");
        if (request.Images.Count > 0 && !ChatFileReader.SupportsImages(Provider)) throw ChatFileException.UnsupportedProvider();
        return Guarded(token => GenerateCoreAsync(request, token), cancellationToken);
    }

    public async Task<string?> GenerateTitleAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken) =>
        await GenerateAsync(request, cancellationToken);

    public Task<MeetingNativeToolResponse> GenerateNativeAsync(MeetingNativeToolRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!SupportsNativeTools) throw new SummaryProviderException("unsupported-provider");
        return Guarded(token => GenerateNativeCoreAsync(request, token), cancellationToken);
    }

    private async Task<string> GenerateCoreAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken)
    {
        if (LocalChatToolTransport.SupportsProvider(Provider))
            return LocalChatToolTransport.ParseText(await SendAsync(LocalChatToolTransport.Request(settings,
                LocalChatToolTransport.TextBody(settings, request, local?.ContextTokens)), cancellationToken), Provider);
        switch (Provider)
        {
            case SummaryProviderDisclosure.ClaudeCode:
                return await ClaudeCodeSummarizer.RunAsync(request.System, request.User, settings.ClaudeCodeModel,
                    settings.ClaudeCodeExecutablePath, ClaudeCodeSummarizer.SummaryTimeout, cancellationToken);
            case SummaryProviderDisclosure.Anthropic:
                var images = request.Images.Select(image => image.AnthropicContent()).ToList();
                using (var message = AnthropicMessagesClient.BuildRequest(Key("ANTHROPIC_API_KEY", settings.ResolvedAnthropicApiKey), Model,
                           request.System, request.User, images: images))
                    return AnthropicMessagesClient.ReadText((await SendAsync(message, cancellationToken)).ToJsonString());
            case SummaryProviderDisclosure.Gemini:
                var geminiKey = GeminiTextClient.ResolveApiKey(settings);
                if (geminiKey.Length == 0) throw new SummaryProviderException("missing-key");
                return await GeminiTextClient.RespondAsync(_http, geminiKey, Model, request.System, request.User,
                    request.OutputTokens(reasons: true), cancellationToken, request.Images.Select(image => image.GeminiContent()).ToList());
            case SummaryProviderDisclosure.OpenRouter:
                using (var message = OpenRouter("https://openrouter.ai/api/v1/chat/completions"))
                {
                    JsonNode content = request.User;
                    if (request.Images.Count > 0)
                    {
                        var parts = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = request.User });
                        foreach (var image in request.Images) parts.Add(image.ChatContent());
                        content = parts;
                    }
                    message.Content = Json(new JsonObject
                    {
                        ["model"] = Model, ["max_tokens"] = request.MaxOutputTokens,
                        ["messages"] = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = request.System },
                            new JsonObject { ["role"] = "user", ["content"] = content })
                    });
                    return LocalChatToolTransport.ParseText(await SendAsync(message, cancellationToken), Provider);
                }
            default:
                // OpenAI and ChatGPT share the Responses shape; without the answer schema the text is free-form.
                var input = new JsonArray(new JsonObject
                {
                    ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = request.User })
                });
                var native = new MeetingNativeToolRequest(request, input, [], AllowTools: false);
                return (await ResponsesAsync(native, answerFormat: false, cancellationToken)).Text;
        }
    }

    private async Task<MeetingNativeToolResponse> GenerateNativeCoreAsync(MeetingNativeToolRequest request, CancellationToken cancellationToken)
    {
        if (local is null) return await ResponsesAsync(request, answerFormat: true, cancellationToken);
        var payload = await SendAsync(LocalChatToolTransport.Request(settings, LocalChatToolTransport.Body(request, settings, local)), cancellationToken);
        var response = LocalChatToolTransport.Parse(payload, local.Ollama);
        return request.AllowTools || response.Calls.Count == 0 ? response : throw new MeetingChatHarnessException(MeetingChatHarnessIssue.ToolProtocol);
    }

    /// <summary>The Codex endpoint only streams; the API endpoints stream when a preview is wanted. Partial
    /// deltas are never a completed tool call or final answer.</summary>
    private async Task<MeetingNativeToolResponse> ResponsesAsync(MeetingNativeToolRequest request, bool answerFormat, CancellationToken cancellationToken)
    {
        var chatGpt = Provider == SummaryProviderDisclosure.ChatGpt;
        var stream = chatGpt || request.Base.OnAnswerPreview is not null;
        var body = MeetingNativeToolTransport.RequestBody(request, Model, stream, MeetingSummaryModels.Effort(settings));
        if (!answerFormat)
        {
            foreach (var key in new[] { "text", "tools", "tool_choice", "parallel_tool_calls" }) body.Remove(key);
        }
        HttpRequestMessage message;
        if (chatGpt)
        {
            // ChatGPT's Codex endpoint rejects this public Responses API field.
            body.Remove("max_output_tokens");
            var auth = ChatGptAuthManager.Shared ?? throw new SummaryProviderException("not-signed-in");
            var credential = await auth.GetValidCredentialAsync(cancellationToken);
            message = ChatGptResponsesClient.BuildRequest(credential, Model, "", "",
                typeof(MeetingSummaryTextGenerator).Assembly.GetName().Version?.ToString(3) ?? "0");
        }
        else if (Provider == SummaryProviderDisclosure.OpenAI)
        {
            message = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/responses");
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Key("OPENAI_API_KEY", settings.ResolvedOpenAIApiKey));
        }
        else if (Provider == SummaryProviderDisclosure.OpenRouter) message = OpenRouter("https://openrouter.ai/api/v1/responses");
        else throw new SummaryProviderException("unsupported-provider");
        using (message)
        {
            message.Content = Json(body);
            if (!stream) return MeetingNativeToolTransport.ParseResponse(await SendAsync(message, cancellationToken));
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode) throw new SummaryProviderException($"http-{(int)response.StatusCode}");
            await using var events = await response.Content.ReadAsStreamAsync(cancellationToken);
            return await ReadNativeStreamAsync(events, cancellationToken, request.Base.OnReasoningSummary, request.Base.OnAnswerPreview);
        }
    }

    internal static async Task<MeetingNativeToolResponse> ReadNativeStreamAsync(Stream stream, CancellationToken cancellationToken,
        Func<string, Task>? onReasoningSummary = null, Func<string, Task>? onAnswerPreview = null)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var output = new MeetingNativeResponseAccumulator();
        var summary = new ReasoningSummaryAccumulator();
        var preview = new MeetingChatAnswerStream();
        var received = 0;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            received += Encoding.UTF8.GetByteCount(line);
            if (received > 8_388_608 || line.Length > MeetingNativeToolTransport.MaximumResponseBytes) throw new SummaryProviderException("empty-response");
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var raw = line[5..].Trim();
            if (raw == "[DONE]") break;
            JsonObject? payload;
            try { payload = JsonNode.Parse(raw) as JsonObject; }
            catch (JsonException) { continue; }
            if (payload is null) continue;
            if (summary.Apply(payload) && onReasoningSummary is not null) await onReasoningSummary(summary.Text);
            if (MeetingNativeToolTransport.Str(payload["type"]) == "response.output_text.delta" && MeetingNativeToolTransport.Str(payload["delta"]) is { } delta)
                await preview.AppendAsync(delta, onAnswerPreview);
            cancellationToken.ThrowIfCancellationRequested();
            if (output.Apply(payload) is { } completed)
            {
                await preview.FlushAsync(onAnswerPreview);
                return completed;
            }
        }
        throw new SummaryProviderException("empty-response");
    }

    private async Task<JsonObject> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken)
    {
        using (message)
        {
            var (payload, status) = await LocalChatToolTransport.ReadAsync(_http, message, cancellationToken);
            if (status is < 200 or >= 300)
                throw new SummaryProviderException(status == 404 && LocalChatToolTransport.SupportsProvider(Provider) ? "model-not-installed" : $"http-{status}");
            return payload ?? throw new SummaryProviderException("malformed-response");
        }
    }

    /// <summary>Connection and sign-in failures surface as a safe reason, as every other provider call does.</summary>
    private async Task<T> Guarded<T>(Func<CancellationToken, Task<T>> request, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(RequestTimeout);
        try { return await request(limit.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new SummaryProviderException("timeout"); }
        catch (ChatGptAuthException) { throw new SummaryProviderException("not-signed-in"); }
        catch (HttpRequestException) { throw new SummaryProviderException("provider-error"); }
        catch (IOException) { throw new SummaryProviderException("provider-error"); }
        catch (JsonException) { throw new SummaryProviderException("malformed-response"); }
    }

    private HttpRequestMessage OpenRouter(string url)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, url);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Key("OPENROUTER_API_KEY", settings.ResolvedOpenRouterApiKey));
        message.Headers.TryAddWithoutValidation("X-OpenRouter-Title", "Muesli Windows");
        return message;
    }

    internal static string Key(string environmentName, string saved)
    {
        var key = Environment.GetEnvironmentVariable(environmentName);
        if (string.IsNullOrWhiteSpace(key)) key = saved;
        return string.IsNullOrWhiteSpace(key) ? throw new SummaryProviderException("missing-key") : key.Trim();
    }

    internal static StringContent Json(JsonObject body)
    {
        var text = body.ToJsonString(MeetingNativeToolTransport.Wire);
        return Encoding.UTF8.GetByteCount(text) <= ChatFileReader.MaximumRequestBytes
            ? new StringContent(text, Encoding.UTF8, "application/json") : throw ChatFileException.TooLarge();
    }
}
