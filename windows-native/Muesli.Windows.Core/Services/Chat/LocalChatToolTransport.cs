using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Muesli.Windows.Services.Chat;

/// <summary>What the selected local or custom model showed it can do. Never inferred from a model name.</summary>
public sealed record LocalChatCapabilities(bool Ollama, bool NativeTools, int? ContextTokens);

/// <summary>
/// Port of macOS LocalChatToolTransport (e4a58e1): function calling over Ollama's chat API and
/// OpenAI-compatible chat completions (LM Studio, custom endpoints).
/// </summary>
internal static partial class LocalChatToolTransport
{
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(90);

    // Only synthetic probe verdicts are remembered, under a hash that covers the credential too.
    private static readonly ConcurrentDictionary<string, (bool Tools, DateTimeOffset Until)> Probes = new();

    public static bool SupportsProvider(string provider) =>
        provider is SummaryProviderDisclosure.Ollama or SummaryProviderDisclosure.LmStudio or SummaryProviderDisclosure.CustomLlm;

    public static Uri Endpoint(MuesliSettings settings)
    {
        static Uri Base(string value, string path) =>
            Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                ? new Uri(uri, path) : throw new SummaryProviderException("invalid-endpoint");
        return MeetingSummaryModels.Provider(settings) switch
        {
            SummaryProviderDisclosure.Ollama => Base(settings.OllamaEndpoint is { Length: > 0 } url ? url : "http://localhost:11434", "/api/chat"),
            SummaryProviderDisclosure.LmStudio => Base(settings.LmStudioEndpoint is { Length: > 0 } url ? url : "http://localhost:1234", "/v1/chat/completions"),
            SummaryProviderDisclosure.CustomLlm when MeetingSummaryService.TryResolveCustomLlmUri(settings.CustomLlmEndpoint, out var uri) => uri,
            _ => throw new SummaryProviderException("invalid-endpoint")
        };
    }

    public static HttpRequestMessage Request(MuesliSettings settings, JsonObject? body, Uri? uri = null)
    {
        if (MeetingSummaryModels.Model(settings).Length == 0) throw new SummaryProviderException("missing-model");
        var message = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, uri ?? Endpoint(settings));
        if (CustomKey(settings) is { Length: > 0 } key) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (body is not null) message.Content = MeetingSummaryTextGenerator.Json(body);
        return message;
    }

    private static string CustomKey(MuesliSettings settings)
    {
        if (MeetingSummaryModels.Provider(settings) != SummaryProviderDisclosure.CustomLlm) return "";
        var key = Environment.GetEnvironmentVariable("MUESLI_CUSTOM_LLM_API_KEY");
        return (string.IsNullOrWhiteSpace(key) ? settings.ResolvedCustomLlmApiKey : key).Trim();
    }

    public static async Task<(JsonObject? Payload, int Status)> ReadAsync(HttpClient http, HttpRequestMessage message, CancellationToken cancellationToken)
    {
        using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[65_536];
        while (await stream.ReadAsync(chunk, cancellationToken) is > 0 and var count)
        {
            if (buffer.Length + count > MeetingNativeToolTransport.MaximumResponseBytes) throw MeetingNativeToolTransportException.ResponseTooLarge();
            buffer.Write(chunk, 0, count);
        }
        JsonObject? payload;
        try { payload = JsonNode.Parse(buffer.ToArray()) as JsonObject; }
        catch (JsonException) { payload = null; }
        return (payload, (int)response.StatusCode);
    }

    public static async Task<LocalChatCapabilities> DetectAsync(MuesliSettings settings, HttpClient http, CancellationToken cancellationToken)
    {
        var provider = MeetingSummaryModels.Provider(settings);
        var ollama = provider == SummaryProviderDisclosure.Ollama;
        var model = MeetingSummaryModels.Model(settings);
        if (model.Length == 0) throw new SummaryProviderException("missing-model");
        bool? tools = null;
        int? context = null;
        if (await MetadataAsync(settings, provider, model, http, cancellationToken) is { } metadata)
        {
            if (ollama)
            {
                if (metadata["capabilities"] is JsonArray capabilities) tools = capabilities.Any(item => MeetingNativeToolTransport.Str(item) == "tools");
                var info = metadata["model_info"] as JsonObject ?? [];
                var ceiling = (MeetingNativeToolTransport.Str(info["general.architecture"]) is { } architecture ? Integer(info[architecture + ".context_length"]) : null)
                    ?? info.Where(item => item.Key.EndsWith(".context_length", StringComparison.Ordinal)).Select(item => Integer(item.Value)).Min();
                var configured = (MeetingNativeToolTransport.Str(metadata["parameters"]) ?? "").Split('\n')
                    .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                    .Where(words => words.Length == 2 && words[0] == "num_ctx" && int.TryParse(words[1], out var value) && value is >= 1 and <= 1_048_576)
                    .Select(words => int.Parse(words[1])).DefaultIfEmpty(8_192).Last();
                // num_ctx is pinned on inference too: the architecture maximum alone does not describe
                // the context window the server actually allocates.
                context = Math.Min(configured, ceiling ?? configured);
            }
            else
            {
                var models = (metadata["models"] as JsonArray ?? metadata["data"] as JsonArray ?? []).OfType<JsonObject>();
                static IEnumerable<JsonObject> Instances(JsonObject entry) => (entry["loaded_instances"] as JsonArray ?? []).OfType<JsonObject>();
                var matches = models.Where(entry => MeetingNativeToolTransport.Str(entry["id"]) == model || MeetingNativeToolTransport.Str(entry["key"]) == model
                    || Instances(entry).Any(instance => MeetingNativeToolTransport.Str(instance["id"]) == model)).ToList();
                if (matches is [var entry])
                {
                    if (entry["capabilities"] is JsonObject named) tools = Flag(named["trained_for_tool_use"]) ?? Flag(named["tool_calling"]) ?? Flag(named["tools"]);
                    else if (entry["capabilities"] is JsonArray listed) tools = listed.Any(item => MeetingNativeToolTransport.Str(item) is "tools" or "tool_calling");
                    var instances = Instances(entry).ToList();
                    if (instances.Where(instance => MeetingNativeToolTransport.Str(instance["id"]) == model).ToList() is { Count: > 0 } exact) instances = exact;
                    context = instances.Select(instance => Integer((instance["config"] as JsonObject)?["context_length"])).Min() ?? Integer(entry["context_length"]);
                    // An unloaded LM Studio model's architecture maximum is not the size it will be loaded with.
                    if (provider != SummaryProviderDisclosure.LmStudio) context ??= Integer(entry["max_context_length"]);
                }
            }
        }
        if (tools is null)
        {
            var identity = string.Join('\n', Endpoint(settings), model, CustomKey(settings));
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            if (Probes.TryGetValue(key, out var known) && known.Until > DateTimeOffset.UtcNow) tools = known.Tools;
            else
            {
                tools = await ProbeAsync(settings, ollama, model, http, cancellationToken);
                if (Probes.Count >= 32) Probes.Clear();
                Probes[key] = (tools.Value, DateTimeOffset.UtcNow.AddSeconds(tools.Value ? 300 : 30));
            }
        }
        return new LocalChatCapabilities(ollama, tools.Value, context);
    }

    private static async Task<JsonObject?> MetadataAsync(MuesliSettings settings, string provider, string model, HttpClient http, CancellationToken cancellationToken)
    {
        var endpoint = Endpoint(settings);
        JsonObject? body = null;
        Uri uri;
        if (provider == SummaryProviderDisclosure.Ollama)
        {
            uri = new Uri(endpoint, "/api/show");
            body = new JsonObject { ["model"] = model, ["verbose"] = false };
        }
        else if (provider == SummaryProviderDisclosure.LmStudio) uri = new Uri(endpoint, "/api/v1/models");
        else if (endpoint.AbsolutePath.EndsWith("chat/completions", StringComparison.Ordinal))
            uri = new UriBuilder(endpoint) { Path = endpoint.AbsolutePath[..^"chat/completions".Length] + "models" }.Uri;
        else return null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(MetadataTimeout);
            using var message = Request(settings, body, uri);
            var (payload, status) = await ReadAsync(http, message, limit.Token);
            if (status is 404 or 405 or 501) return null;
            if (status is < 200 or >= 300) throw new SummaryProviderException($"http-{status}");
            return payload ?? throw new SummaryProviderException("malformed-response");
        }
        // A compatible gateway need not expose or authorize its model list. Only this optional
        // discovery is skipped; the probe below still has to succeed.
        catch (Exception) when (provider == SummaryProviderDisclosure.CustomLlm && !cancellationToken.IsCancellationRequested) { return null; }
    }

    private static async Task<bool> ProbeAsync(MuesliSettings settings, bool ollama, string model, HttpClient http, CancellationToken cancellationToken)
    {
        var nonce = Guid.NewGuid().ToString();
        var body = new JsonObject
        {
            ["model"] = model, ["stream"] = false,
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = $"Call muesli_capability_probe with token {nonce}. This is a synthetic capability check; do not answer in prose."
            }),
            ["tools"] = new JsonArray(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "muesli_capability_probe", ["description"] = "Synthetic API capability check; no action is executed.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject { ["token"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(nonce) } },
                        ["required"] = new JsonArray("token"), ["additionalProperties"] = false
                    }
                }
            })
        };
        if (ollama) body["options"] = new JsonObject { ["num_predict"] = 128 };
        else
        {
            body["max_tokens"] = 128;
            body["tool_choice"] = new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "muesli_capability_probe" } };
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ProbeTimeout);
        using var message = Request(settings, body);
        var (payload, status) = await ReadAsync(http, message, limit.Token);
        if (status is 400 or 422 && payload is not null)
        {
            var text = (MeetingNativeToolTransport.Str((payload["error"] as JsonObject)?["message"]) ?? MeetingNativeToolTransport.Str(payload["error"]) ?? "").ToLowerInvariant();
            if ((text.Contains("tool") || text.Contains("function"))
                && new[] { "not support", "unsupported", "not implemented", "unknown", "unrecognized" }.Any(text.Contains)) return false;
        }
        if (status is < 200 or >= 300) throw new SummaryProviderException(status == 404 ? "model-not-installed" : $"http-{status}");
        MeetingNativeToolResponse response;
        // A model that ran out of its 128 tokens or answered in prose has not shown that it calls tools.
        try { response = Parse(payload, ollama); }
        catch (MeetingNativeToolTransportException) { return false; }
        return response.Calls is [{ Name: "muesli_capability_probe" } call]
            && JsonNode.Parse(call.Arguments) is JsonObject { Count: 1 } arguments && MeetingNativeToolTransport.Str(arguments["token"]) == nonce;
    }

    /// <summary>A plain request without tools, for the JSON protocol, summaries and titles.</summary>
    public static JsonObject TextBody(MuesliSettings settings, MeetingTextGenerationRequest request, int? contextTokens)
    {
        var body = new JsonObject
        {
            ["model"] = MeetingSummaryModels.Model(settings), ["stream"] = false,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = request.System },
                new JsonObject { ["role"] = "user", ["content"] = request.User })
        };
        Limit(body, MeetingSummaryModels.Provider(settings) == SummaryProviderDisclosure.Ollama, request.MaxOutputTokens, contextTokens);
        return body;
    }

    private static void Limit(JsonObject body, bool ollama, int tokens, int? contextTokens)
    {
        if (!ollama) { body["max_tokens"] = tokens; return; }
        var options = new JsonObject { ["num_predict"] = tokens };
        if (contextTokens is { } context) options["num_ctx"] = context;
        body["options"] = options;
    }

    public static string ParseText(JsonObject payload, string provider)
    {
        var message = provider == SummaryProviderDisclosure.Ollama ? payload["message"] as JsonObject
            : ((payload["choices"] as JsonArray)?.FirstOrDefault() as JsonObject)?["message"] as JsonObject;
        var text = message?["content"] is JsonArray parts
            ? string.Concat(parts.OfType<JsonObject>().Select(part => MeetingNativeToolTransport.Str(part["text"])))
            : MeetingNativeToolTransport.Str(message?["content"]);
        return string.IsNullOrWhiteSpace(text) ? throw new SummaryProviderException("empty-response") : text;
    }

    public static JsonObject Body(MeetingNativeToolRequest request, MuesliSettings settings, LocalChatCapabilities capabilities)
    {
        static MeetingChatHarnessException Protocol() => new(MeetingChatHarnessIssue.ToolProtocol);
        if (request.Base.Images.Count > 0) throw ChatFileException.UnsupportedProvider();
        var wire = capabilities.Ollama ? "ollama" : "openAI";
        var messages = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = request.Base.System });
        var names = new Dictionary<string, string>();
        var waiting = new HashSet<string>();
        foreach (var item in request.InputItems.OfType<JsonObject>())
        {
            switch (MeetingNativeToolTransport.Str(item["type"]))
            {
                case "local_chat_assistant":
                    if (waiting.Count > 0 || MeetingNativeToolTransport.Str(item["wire"]) != wire || item["message"] is not JsonObject message
                        || item["call_ids"] is not JsonArray ids || message["tool_calls"] is not JsonArray calls || ids.Count != calls.Count) throw Protocol();
                    foreach (var (id, call) in ids.Zip(calls))
                    {
                        if (MeetingNativeToolTransport.Str(id) is not { } callId || MeetingNativeToolTransport.Str(call?["function"]?["name"]) is not { } name
                            || !names.TryAdd(callId, name)) throw Protocol();
                        waiting.Add(callId);
                    }
                    messages.Add(message.DeepClone());
                    break;
                case "function_call_output":
                    if (MeetingNativeToolTransport.Str(item["call_id"]) is not { } outputId || !waiting.Remove(outputId)
                        || MeetingNativeToolTransport.Str(item["output"]) is not { } output) throw Protocol();
                    messages.Add(capabilities.Ollama
                        ? new JsonObject { ["role"] = "tool", ["tool_name"] = names[outputId], ["content"] = output }
                        : new JsonObject { ["role"] = "tool", ["tool_call_id"] = outputId, ["content"] = output });
                    break;
                default:
                    if (waiting.Count > 0 || MeetingNativeToolTransport.Str(item["role"]) != "user" || item["content"] is not JsonArray blocks
                        || blocks.Any(block => MeetingNativeToolTransport.Str(block?["type"]) != "input_text")) throw Protocol();
                    messages.Add(new JsonObject { ["role"] = "user", ["content"] = string.Join("\n", blocks.Select(block => MeetingNativeToolTransport.Str(block?["text"]))) });
                    break;
            }
        }
        if (waiting.Count > 0) throw Protocol();
        var body = new JsonObject { ["model"] = MeetingSummaryModels.Model(settings), ["messages"] = messages, ["stream"] = false };
        if (request.AllowTools)
        {
            body["tools"] = new JsonArray(request.Tools.OfType<JsonObject>().Select(tool => (JsonNode)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = tool["name"]?.DeepClone(), ["description"] = tool["description"]?.DeepClone(), ["parameters"] = tool["parameters"]?.DeepClone()
                }
            }).ToArray());
            if (!capabilities.Ollama) body["tool_choice"] = "auto";
        }
        Limit(body, capabilities.Ollama, Math.Min(request.Base.MaxOutputTokens, request.Base.OutputTokenLimit ?? request.Base.MaxOutputTokens), capabilities.ContextTokens);
        return body;
    }

    public static MeetingNativeToolResponse Parse(JsonObject? payload, bool ollama)
    {
        if (payload is null || payload["error"] is not null) throw MeetingNativeToolTransportException.InvalidResponse();
        JsonObject? message;
        if (ollama)
        {
            message = Flag(payload["done"]) == true && MeetingNativeToolTransport.Str(payload["done_reason"]) != "length" ? payload["message"] as JsonObject : null;
        }
        else
        {
            message = payload["choices"] is JsonArray { Count: 1 } choices && choices[0] is JsonObject choice
                && MeetingNativeToolTransport.Str(choice["finish_reason"]) is "stop" or "tool_calls" ? choices[0]!["message"] as JsonObject : null;
        }
        if (message is null) throw MeetingNativeToolTransportException.IncompleteResponse();
        if (MeetingNativeToolTransport.Str(message["role"]) != "assistant" || message["refusal"] is not null) throw MeetingNativeToolTransportException.InvalidResponse();
        var rawCalls = message["tool_calls"] switch
        {
            null => [],
            JsonArray { Count: <= MuesliTaskRunner.MaximumToolCalls } array => array,
            _ => throw MeetingNativeToolTransportException.MalformedToolCall()
        };
        var calls = new List<MeetingNativeToolCall>();
        var normalized = new JsonArray();
        var seen = new HashSet<string>();
        foreach (var raw in rawCalls)
        {
            if (raw is not JsonObject entry || entry["type"] is not null && MeetingNativeToolTransport.Str(entry["type"]) != "function"
                || entry["function"] is not JsonObject function || MeetingNativeToolTransport.Str(function["name"]) is not { } name || !ToolName().IsMatch(name))
                throw MeetingNativeToolTransportException.MalformedToolCall();
            JsonObject? argumentObject;
            string arguments;
            if (ollama && function["arguments"] is JsonObject given)
            {
                argumentObject = given;
                arguments = given.ToJsonString(MeetingNativeToolTransport.Wire);
            }
            else
            {
                arguments = MeetingNativeToolTransport.Str(function["arguments"]) ?? "";
                try { argumentObject = JsonNode.Parse(arguments) as JsonObject; }
                catch (JsonException) { argumentObject = null; }
            }
            var id = MeetingNativeToolTransport.Str(entry["id"]) ?? (ollama ? Guid.NewGuid().ToString() : "");
            if (argumentObject is null || Encoding.UTF8.GetByteCount(arguments) > 16_384 || id.Length is 0 or > 256 || !seen.Add(id))
                throw MeetingNativeToolTransportException.MalformedToolCall();
            calls.Add(new MeetingNativeToolCall(id, name, arguments));
            if (ollama)
            {
                var replayed = new JsonObject { ["name"] = name, ["arguments"] = argumentObject.DeepClone() };
                if (function["index"] is JsonValue index) replayed["index"] = index.DeepClone();
                normalized.Add(new JsonObject { ["type"] = "function", ["function"] = replayed });
            }
            else normalized.Add(new JsonObject { ["type"] = "function", ["id"] = id, ["function"] = new JsonObject { ["name"] = name, ["arguments"] = arguments } });
        }
        var text = MeetingNativeToolTransport.Str(message["content"]) ?? "";
        if (calls.Count == 0) return text.Trim().Length > 0 ? new MeetingNativeToolResponse([], calls, text) : throw MeetingNativeToolTransportException.EmptyOutput();
        var replay = new JsonObject { ["role"] = "assistant", ["content"] = text, ["tool_calls"] = normalized };
        // Some local parsers need their own opaque reasoning back during the tool loop. It stays in
        // this attempt's memory and is never shown or saved.
        foreach (var key in new[] { "thinking", "reasoning_content" })
            if (MeetingNativeToolTransport.Str(message[key]) is { } value) replay[key] = value;
        return new MeetingNativeToolResponse([new JsonObject
        {
            ["type"] = "local_chat_assistant", ["wire"] = ollama ? "ollama" : "openAI", ["message"] = replay,
            ["call_ids"] = new JsonArray(calls.Select(call => (JsonNode)call.Id).ToArray())
        }], calls, text);
    }

    private static int? Integer(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<double>(out var number) && number is >= 1 and <= 1_048_576 && number == Math.Floor(number) ? (int)number : null;

    private static bool? Flag(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,127}$")]
    private static partial Regex ToolName();
}
