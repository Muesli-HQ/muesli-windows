using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Muesli.Windows.Services.Chat;

namespace Muesli.Windows.Services;

public static class GeminiTextClient
{
    public const string DefaultModel = "gemini-helium";
    public const string ApiKeyEnvironmentVariable = "GEMINI_API_KEY";
    public const string ApiKeyHeader = "x-goog-api-key";
    private const string ModelsEndpoint = "https://generativelanguage.googleapis.com/v1beta/models/";
    private const string ModelPrefix = "models/";

    private static readonly HashSet<string> RefusedFinishReasons =
        ["SAFETY", "RECITATION", "PROHIBITED_CONTENT", "BLOCKLIST", "SPII", "LANGUAGE"];

    public static string NormalizeModel(string? model)
    {
        var trimmed = model?.Trim() ?? "";
        if (trimmed.StartsWith(ModelPrefix, StringComparison.Ordinal)) trimmed = trimmed[ModelPrefix.Length..].Trim();
        return trimmed.Length == 0 ? DefaultModel : trimmed;
    }

    public static string ResolveApiKey(MuesliSettings settings) =>
        Environment.GetEnvironmentVariable(ApiKeyEnvironmentVariable)?.Trim() is { Length: > 0 } fromEnvironment
            ? fromEnvironment
            : settings.ResolvedGeminiApiKey.Trim();

    public static HttpRequestMessage BuildModelRequest(string apiKey, string? model)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ModelsEndpoint + Uri.EscapeDataString(NormalizeModel(model))));
        request.Headers.TryAddWithoutValidation(ApiKeyHeader, apiKey.Trim());
        return request;
    }

    internal static bool IsInvalidKey(JsonObject error) =>
        (error["details"] as JsonArray ?? []).OfType<JsonObject>().Any(detail => MeetingNativeToolTransport.Str(detail["reason"]) == "API_KEY_INVALID");

    public static HttpRequestMessage BuildRequest(string apiKey, string? model, string systemPrompt, string userPrompt, int? outputLimit = null,
        IReadOnlyList<JsonObject>? images = null)
    {
        var parts = TextParts(userPrompt);
        foreach (var image in images ?? []) parts.Add(image);
        var body = new JsonObject
        {
            ["contents"] = new JsonArray(new JsonObject { ["role"] = "user", ["parts"] = parts })
        };
        if (!string.IsNullOrWhiteSpace(systemPrompt)) body["systemInstruction"] = new JsonObject { ["parts"] = TextParts(systemPrompt) };
        if (outputLimit is { } limit) body["generationConfig"] = new JsonObject { ["maxOutputTokens"] = limit };

        var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"{ModelsEndpoint}{Uri.EscapeDataString(NormalizeModel(model))}:generateContent"));
        request.Headers.TryAddWithoutValidation(ApiKeyHeader, apiKey.Trim());
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return request;
    }

    public static async Task<string> RespondAsync(HttpClient httpClient, string apiKey, string? model, string systemPrompt, string userPrompt,
        int? outputLimit, CancellationToken cancellationToken, IReadOnlyList<JsonObject>? images = null)
    {
        using var request = BuildRequest(apiKey, model, systemPrompt, userPrompt, outputLimit, images);
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var reply = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return ReadText(reply);
        throw new SummaryProviderException(response.StatusCode == HttpStatusCode.BadRequest && FinishedAnswer.Parse(reply)["error"] is JsonObject error && IsInvalidKey(error)
            ? "http-401" : $"http-{(int)response.StatusCode}");
    }

    public static string ReadText(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new SummaryProviderException("malformed-response");
        if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0)
        {
            var isBlocked = root.TryGetProperty("promptFeedback", out var feedback) && Text(feedback, "blockReason").Length > 0;
            throw new SummaryProviderException(isBlocked ? "refused" : "empty-response");
        }

        var candidate = candidates[0];
        var finishReason = Text(candidate, "finishReason");
        if (finishReason is "MAX_TOKENS" or "CONTINUATION") throw new SummaryProviderException("output-limit-reached");
        if (RefusedFinishReasons.Contains(finishReason)) throw new SummaryProviderException("refused");
        if (finishReason is not ("" or "STOP")) throw new SummaryProviderException("incomplete-response");

        var visible = new List<string>();
        if (candidate.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object &&
            content.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object || IsThought(part)) continue;
                if (Text(part, "text") is { Length: > 0 } text) visible.Add(text);
            }
        }
        var joined = string.Join("\n", visible).Trim();
        return joined.Length == 0 ? throw new SummaryProviderException("empty-response") : joined;
    }

    private static bool IsThought(JsonElement part) =>
        part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True;

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : "";

    private static JsonArray TextParts(string text) => new(new JsonObject { ["text"] = text });
}
