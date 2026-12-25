using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Muesli.Windows.Services.Chat;

namespace Muesli.Windows.Services;

public sealed record ChatGptModelOption(string Id, string Label, string DefaultEffort);

/// <summary>
/// Meeting-notes requests against the signed-in ChatGPT account, a port of the macOS
/// <c>ChatGPTResponsesClient</c>: a streamed Responses call whose text is assembled from the
/// server-sent events.
/// </summary>
public static class ChatGptResponsesClient
{
    public const string Endpoint = "https://chatgpt.com/backend-api/codex/responses";
    public const string DefaultModel = "gpt-6.2-sol";
    private const int MaxAnswerCharacters = 256_000;
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromMinutes(5);

    /// <summary>The macOS model presets, in its order.</summary>
    public static IReadOnlyList<ChatGptModelOption> Models { get; } =
    [
        new("gpt-6.2-sol", "GPT-6.2 Sol (default)", "medium"),
        new("gpt-6.2-astra", "GPT-6.2 Astra", "medium"),
        new("gpt-6.1-terra", "GPT-6.1 Terra", "medium"),
        new("gpt-6.1-sol", "GPT-6.1 Sol", "medium"),
        new("gpt-6-astra", "GPT-6 Astra", "high"),
        new("gpt-6-sol", "GPT-6 Sol", "medium"),
        new("gpt-6-luna", "GPT-6 Luna", "medium")
    ];

    public static string NormalizeModel(string? model)
    {
        var trimmed = model?.Trim() ?? "";
        return trimmed.Length == 0 ? DefaultModel : trimmed;
    }

    public static HttpRequestMessage BuildRequest(
        ChatGptCredential credential, string model, string instructions, string userPrompt, string appVersion, string? effort = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["store"] = false,
            ["stream"] = true,
            ["instructions"] = instructions,
            ["input"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["role"] = "user",
                    ["content"] = new object[] { new Dictionary<string, object?> { ["type"] = "input_text", ["text"] = userPrompt } }
                }
            }
        };
        // Only the known presets declare a thinking level; a custom model id is sent without one.
        if (Models.FirstOrDefault(option => option.Id.Equals(model, StringComparison.OrdinalIgnoreCase)) is { } preset)
        {
            body["reasoning"] = new Dictionary<string, object?> { ["effort"] = ReasoningEffortPolicy.Resolved(preset.Id, effort) ?? preset.DefaultEffort };
        }

        var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.AccessToken);
        if (credential.AccountId.Length > 0) request.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", credential.AccountId);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.TryAddWithoutValidation("originator", "muesli");
        request.Headers.TryAddWithoutValidation("User-Agent", $"Muesli/{appVersion}");
        request.Headers.TryAddWithoutValidation("session_id", Guid.NewGuid().ToString("D").ToLowerInvariant());
        return request;
    }

    public static async Task<string> RespondAsync(
        HttpClient http, ChatGptCredential credential, string model, string instructions, string userPrompt,
        string appVersion, CancellationToken cancellationToken, string? effort = null, TimeSpan? answerLimit = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(answerLimit ?? AnswerLimit);
        try
        {
            using var request = BuildRequest(credential, model, instructions, userPrompt, appVersion, effort);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var refusal = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
                throw new SummaryProviderException(response.StatusCode == HttpStatusCode.BadRequest && refusal.Contains("model is not supported", StringComparison.OrdinalIgnoreCase)
                    ? "model-not-installed" : $"http-{(int)response.StatusCode}");
            }
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return await ReadEventStreamAsync(reader, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new SummaryProviderException("timeout"); }
        catch (IOException) { throw new SummaryProviderException("incomplete-response"); }
    }

    public static async Task<string> ReadEventStreamAsync(TextReader reader, CancellationToken cancellationToken = default)
    {
        var deltas = new StringBuilder();
        var items = new JsonArray();
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line["data:".Length..].Trim();
            if (data == "[DONE]") break;
            if (data is "ping" or "heartbeat" or "keep-alive" or "") continue;
            var payload = FinishedAnswer.Parse(data);
            switch (MeetingNativeToolTransport.Str(payload["type"]))
            {
                case "response.output_text.delta":
                    deltas.Append(MeetingNativeToolTransport.Str(payload["delta"]));
                    if (deltas.Length > MaxAnswerCharacters) throw new SummaryProviderException("output-limit-reached");
                    break;
                case "response.output_item.done":
                    items.Add(payload["item"]?.DeepClone());
                    break;
                case "response.failed" or "error":
                    throw new SummaryProviderException("provider-error");
                case "response.incomplete":
                    throw new SummaryProviderException(FinishedAnswer.UnfinishedReason(payload["response"] as JsonObject ?? []) ?? "incomplete-response");
                case "response.completed":
                    return FinishedAnswer.FromResponses(payload["response"] as JsonObject ?? [], items, deltas.ToString());
            }
        }
        throw new SummaryProviderException("incomplete-response");
    }
}
