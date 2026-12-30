using System.Text.Json.Nodes;

namespace Muesli.Windows.Services.Chat;

/// <summary>What is known about the model a change would use.</summary>
/// <param name="Problem">Why it cannot be relied on, or null when it is there and can chat. Never a name, address or server text.</param>
/// <param name="Cloud">The server on this PC passes requests for it on to a cloud service.</param>
public sealed record ChatModelCheck(string? Problem = null, bool Cloud = false);

/// <summary>
/// Asks a model server on this PC which models it has, before chat relies on one. It only ever contacts a loopback
/// address, never through a proxy or a redirect. It sends no credential and nothing the user wrote, only the model
/// id, and runs no model. Whatever stays unclear is a problem: the user can still choose it in Settings.
/// </summary>
public static class ChatModelDiscovery
{
    internal const string Elsewhere = "The user can choose it in Settings > Meetings.";
    internal const string Remote = "The model server is on another machine, and Muesli only checks models on this PC. " + Elsewhere;
    internal const string NoAnswer = "The model server on this PC did not answer, so Muesli could not check the model. The user can start it and try again.";
    internal const string NotInstalled = "The model server on this PC does not have that model. The user can install it there first.";
    internal const string NotForChat = "That model cannot write text, so it cannot be used for notes and Chat.";
    internal const string Unclear = "The model server on this PC does not say whether that model can chat. " + Elsewhere;

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };

    public static Task<ChatModelCheck> InspectAsync(MuesliSettings settings, string provider, CancellationToken cancellationToken) =>
        InspectAsync(settings, provider, Http, Limit, cancellationToken);

    internal static async Task<ChatModelCheck> InspectAsync(MuesliSettings settings, string provider, HttpClient http, TimeSpan limit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        settings = settings with { MeetingSummaryProvider = provider };
        var model = MeetingSummaryModels.Model(settings);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(limit);
        try
        {
            var endpoint = LocalChatToolTransport.Endpoint(settings);
            if (!endpoint.IsLoopback) return new ChatModelCheck(Remote);
            if (provider == SummaryProviderDisclosure.Ollama) return await OllamaAsync(model, ReadAsync);
            var path = provider == SummaryProviderDisclosure.LmStudio ? "/api/v1/models"
                : endpoint.AbsolutePath.EndsWith("chat/completions", StringComparison.Ordinal) ? endpoint.AbsolutePath[..^"chat/completions".Length] + "models" : null;
            if (path is null) return new ChatModelCheck(Unclear);
            return await ReadAsync(path, null) is { } list ? Listed(model, list) : new ChatModelCheck(NoAnswer);

            async Task<JsonObject?> ReadAsync(string at, JsonObject? body)
            {
                // A name or password in the address is not for this.
                var uri = new UriBuilder(endpoint) { UserName = "", Password = "", Path = at, Query = "", Fragment = "" }.Uri;
                using var message = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, uri);
                if (body is not null) message.Content = MeetingSummaryTextGenerator.Json(body);
                var (payload, status) = await LocalChatToolTransport.ReadAsync(http, message, bounded.Token);
                return status is >= 200 and < 300 ? payload : null;
            }
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Too slow, too long, unreadable or not there. The message could name the address.
            return new ChatModelCheck(NoAnswer);
        }
    }

    private static async Task<ChatModelCheck> OllamaAsync(string model, Func<string, JsonObject?, Task<JsonObject?>> read)
    {
        // Ollama treats a name without a tag as its latest one.
        static string Tagged(string name) => name.LastIndexOf(':') > name.LastIndexOf('/') ? name : name + ":latest";
        static bool IsCloud(JsonObject entry) => entry["remote_host"] is not null || entry["remote_model"] is not null;
        bool IsAsked(JsonNode? name) => MeetingNativeToolTransport.Str(name) is { Length: > 0 } listed && Tagged(listed).Equals(Tagged(model), StringComparison.OrdinalIgnoreCase);

        if (await read("/api/tags", null) is not { } tags || tags["models"] is not JsonArray models) return new ChatModelCheck(NoAnswer);
        if (models.OfType<JsonObject>().FirstOrDefault(entry => IsAsked(entry["name"]) || IsAsked(entry["model"])) is not { } found) return new ChatModelCheck(NotInstalled);
        // Asking for more about a cloud model could make Ollama contact its servers, so the list has to do.
        if (IsCloud(found) || SummaryProviderDisclosure.IsOllamaCloudModel(model))
            return CanChat(found["capabilities"]) == false ? new ChatModelCheck(NotForChat) : new ChatModelCheck(Cloud: true);
        if (await read("/api/show", new JsonObject { ["model"] = model, ["verbose"] = false }) is not { } details) return new ChatModelCheck(NoAnswer);
        return Verdict(CanChat(details["capabilities"])) with { Cloud = IsCloud(details) };
    }

    private static ChatModelCheck Listed(string model, JsonObject list)
    {
        bool IsAsked(JsonNode? name) => MeetingNativeToolTransport.Str(name) == model;
        var found = new[] { "models", "data" }.SelectMany(name => list[name] as JsonArray ?? []).OfType<JsonObject>()
            .Where(entry => new[] { "id", "key", "name", "model" }.Any(name => IsAsked(entry[name]))
                || (entry["loaded_instances"] as JsonArray ?? []).OfType<JsonObject>().Any(instance => IsAsked(instance["id"]))).ToList();
        if (found.Count == 0) return new ChatModelCheck(NotInstalled);
        var verdicts = found.Select(entry => MeetingNativeToolTransport.Str(entry["type"]) switch
        {
            "llm" or "vlm" => true,
            "embedding" or "embeddings" => false,
            _ => CanChat(entry["capabilities"])
        }).ToList();
        return Verdict(verdicts.Contains(false) ? false : verdicts.Contains(true) ? true : null);
    }

    private static ChatModelCheck Verdict(bool? canChat) => new(canChat switch { true => null, false => NotForChat, null => Unclear });

    /// <summary>What the server states about the model, or null when it states nothing. Never guessed from the name.</summary>
    private static bool? CanChat(JsonNode? capabilities)
    {
        string[] words = ["completion", "chat", "chat_completion", "completion_chat"];
        return capabilities switch
        {
            JsonArray { Count: > 0 } listed => listed.Any(item => words.Contains(MeetingNativeToolTransport.Str(item))),
            JsonObject named when words.Any(named.ContainsKey) => words.Any(word => named[word] is JsonValue value && value.TryGetValue<bool>(out var yes) && yes),
            _ => null
        };
    }
}
