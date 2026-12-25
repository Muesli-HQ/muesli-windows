using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NAudio.Wave;

namespace Muesli.Windows.Services;

public sealed class GeminiTranscriptionClient(HttpClient? httpClient = null)
{
    public const string DefaultModel = "gemini-transcribe-1";
    public const int InlineAudioLimitBytes = 14_000_000;
    public const string VerbatimPrompt =
        "Transcribe the spoken audio verbatim. Return only the transcript text with natural punctuation and no commentary, timestamps, or speaker labels.";

    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(65);
    private static readonly TimeSpan DeleteTimeout = TimeSpan.FromSeconds(5);
    private static readonly Uri Interactions = new("https://generativelanguage.googleapis.com/v1beta/interactions");
    private static readonly Uri Upload = new("https://generativelanguage.googleapis.com/upload/v1beta/files");
    private const string FilesBase = "https://generativelanguage.googleapis.com/v1beta/files/";
    private const string ModelsBase = "https://generativelanguage.googleapis.com/v1beta/models/";
    private const string InteractionsRevision = "2026-05-20";
    private const string WavMimeType = "audio/wav";
    private const string FileNamePrefix = "files/";
    private const int LongestErrorDetail = 240;

    private static readonly HashSet<string> RefusedFinishReasons = ["SAFETY", "RECITATION", "PROHIBITED_CONTENT", "BLOCKLIST", "SPII"];
    private static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient _http = httpClient ?? SharedHttp;

    public static IReadOnlyList<string> ModelPresets { get; } =
        [DefaultModel, "gemini-3.5-transcribe", "gemini-helium", "gemini-3.5-flash-lite"];

    public static string NormalizeModel(string? model) =>
        string.IsNullOrWhiteSpace(model) ? DefaultModel : GeminiTextClient.NormalizeModel(model);

    public static Uri EndpointFor(string? model) => IsDedicated(NormalizeModel(model))
        ? Interactions
        : new Uri($"{ModelsBase}{Uri.EscapeDataString(NormalizeModel(model))}:generateContent");

    public async Task<string> TranscribeAsync(
        byte[] wav, string apiKey, string? model, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var key = apiKey.Trim();
        if (key.Length == 0) throw new HostedDictationException("Gemini API key is not configured.", "missing-key");
        cancellationToken.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout ?? RequestTimeout);
        UploadedFile? uploaded = null;
        try
        {
            if (wav.Length > InlineAudioLimitBytes) uploaded = await UploadAsync(wav, key, limit.Token).ConfigureAwait(false);
            using var request = Authorized(HttpMethod.Post, EndpointFor(model), key);
            request.Content = new StringContent(
                Body(NormalizeModel(model), uploaded is null ? Convert.ToBase64String(wav) : null, uploaded?.Uri).ToJsonString(),
                Encoding.UTF8,
                "application/json");
            if (IsDedicated(NormalizeModel(model))) request.Headers.TryAddWithoutValidation("Api-Revision", InteractionsRevision);
            return ReadTranscript(await SendAsync(request, limit.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HostedDictationException("Gemini did not answer in time.", "timeout");
        }
        catch (HttpRequestException exception)
        {
            throw new HostedDictationException("Could not reach Gemini.", "network", exception);
        }
        finally
        {
            if (uploaded is not null) await DeleteAsync(uploaded.Name, key).ConfigureAwait(false);
        }
    }

    public static string ReadTranscript(string payload)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(payload); }
        catch (JsonException exception)
        {
            throw new HostedDictationException("Gemini returned a response that could not be read.", "malformed-response", exception);
        }

        if (root is not JsonObject response) throw new HostedDictationException("Gemini returned a response that could not be read.", "malformed-response");
        if (Text(response["status"])?.ToLowerInvariant() is "incomplete" or "failed" or "cancelled")
            throw new HostedDictationException("Gemini could not finish the transcript.", "incomplete");
        if (Text(response["promptFeedback"]?["blockReason"]) is not null) throw Refused();

        var candidate = (response["candidates"] as JsonArray)?.FirstOrDefault() as JsonObject;
        var finishReason = Text(candidate?["finishReason"]);
        if (finishReason is "MAX_TOKENS" or "CONTINUATION")
            throw new HostedDictationException("Gemini could not finish the transcript.", "output-limit-reached");
        if (finishReason is not null && RefusedFinishReasons.Contains(finishReason)) throw Refused();

        var text = InteractionText(response) ?? CandidateText(candidate);
        return string.IsNullOrWhiteSpace(text)
            ? throw new HostedDictationException("Gemini returned an empty transcript.", "empty-transcript")
            : text.Trim();
    }

    private static HostedDictationException Refused() => new("Gemini declined to transcribe this recording.", "refused");

    private static bool IsDedicated(string model) => model.Contains("-transcribe", StringComparison.OrdinalIgnoreCase);

    private static JsonObject Body(string model, string? inlineAudio, string? fileUri)
    {
        if (IsDedicated(model))
        {
            var audio = new JsonObject { ["type"] = "audio", ["mime_type"] = WavMimeType };
            if (inlineAudio is not null) audio["data"] = inlineAudio;
            else audio["uri"] = fileUri;
            return new JsonObject
            {
                ["model"] = model,
                ["store"] = false,
                ["stream"] = false,
                ["generation_config"] = new JsonObject
                {
                    ["transcription_config"] = new JsonObject { ["mode"] = new JsonObject { ["type"] = "verbatim" } }
                },
                ["input"] = new JsonArray(audio)
            };
        }

        var recording = inlineAudio is not null
            ? new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = WavMimeType, ["data"] = inlineAudio } }
            : new JsonObject { ["fileData"] = new JsonObject { ["mimeType"] = WavMimeType, ["fileUri"] = fileUri } };
        return new JsonObject
        {
            ["contents"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = new JsonArray(new JsonObject { ["text"] = VerbatimPrompt }, recording)
            })
        };
    }

    private async Task<UploadedFile> UploadAsync(byte[] wav, string key, CancellationToken cancellationToken)
    {
        using var request = Authorized(HttpMethod.Post, Upload, key);
        request.Headers.TryAddWithoutValidation("X-Goog-Upload-Protocol", "raw");
        request.Content = new ByteArrayContent(wav);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(WavMimeType);
        var payload = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        JsonNode? file = null;
        try { file = JsonNode.Parse(payload)?["file"]; }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException) { }
        return Text(file?["name"]) is { } name && Text(file?["uri"]) is { } uri
            ? new UploadedFile(name, uri)
            : throw new HostedDictationException("Gemini did not accept the recording.", "malformed-response");
    }

    private async Task DeleteAsync(string name, string key)
    {
        try
        {
            var id = name.StartsWith(FileNamePrefix, StringComparison.Ordinal) ? name[FileNamePrefix.Length..] : name;
            using var request = Authorized(HttpMethod.Delete, new Uri(FilesBase + Uri.EscapeDataString(id)), key);
            using var limit = new CancellationTokenSource(DeleteTimeout);
            using var response = await _http.SendAsync(request, limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
        }
    }

    private async Task<string> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return payload;
        var status = (int)response.StatusCode;
        var detail = ErrorDetail(payload);
        throw new HostedDictationException(
            detail is null ? $"Gemini transcription failed (HTTP {status})." : $"Gemini transcription failed (HTTP {status}): {detail}",
            $"http-{status}");
    }

    private static HttpRequestMessage Authorized(HttpMethod method, Uri endpoint, string key)
    {
        var request = new HttpRequestMessage(method, endpoint);
        request.Headers.TryAddWithoutValidation(GeminiTextClient.ApiKeyHeader, key);
        return request;
    }

    private static string? InteractionText(JsonObject response)
    {
        var steps = Objects(response["steps"])
            .Where(step => Text(step["type"]) == "model_output")
            .SelectMany(step => Objects(step["content"]));
        return Joined(steps.Concat(Objects(response["outputs"])).Where(block => Text(block["type"]) == "text").Select(block => Text(block["text"])), "\n");
    }

    private static string? CandidateText(JsonObject? candidate)
    {
        var parts = Objects(candidate?["content"]?["parts"]).ToList();
        return Joined(parts.Where(part => part["thought"]?.GetValueKind() != JsonValueKind.True).Select(part => Text(part["text"])), "\n")
            ?? Joined(parts.Select(part => Text(part["audioTranscription"]?["text"])?.Trim()), " ");
    }

    private static string? Joined(IEnumerable<string?> pieces, string separator)
    {
        var joined = string.Join(separator, pieces.Where(piece => !string.IsNullOrEmpty(piece)));
        return joined.Length == 0 ? null : joined;
    }

    private static IEnumerable<JsonObject> Objects(JsonNode? node) => (node as JsonArray)?.OfType<JsonObject>() ?? [];

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

    private static string? ErrorDetail(string payload)
    {
        try
        {
            var root = JsonNode.Parse(payload) as JsonObject;
            var raw = Text((root?["error"] as JsonObject)?["message"]) ?? Text(root?["message"]);
            var collapsed = string.Join(' ', (raw ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return collapsed.Length == 0 ? null : collapsed[..Math.Min(collapsed.Length, LongestErrorDetail)];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record UploadedFile(string Name, string Uri);
}

public sealed class GeminiHostedDictationSession(string apiKey, string? model, GeminiTranscriptionClient? client = null) : IHostedDictationSession
{
    private static readonly WaveFormat UploadFormat = new(16_000, 16, 1);
    private readonly GeminiTranscriptionClient _client = client ?? new GeminiTranscriptionClient();
    private readonly CancellationTokenSource _cancellation = new();

    public string Provider => DictationProviders.Gemini;
    public bool AcceptsLiveAudio => false;

    public void Append(float[] samples)
    {
    }

    public async Task<HostedDictationResult> FinishAsync(string recordedWavPath, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cancellation.Token);
        var wav = await Task.Run(() => SpeechWav(recordedWavPath), linked.Token).ConfigureAwait(false);
        var text = await _client.TranscribeAsync(wav, apiKey, model, linked.Token).ConfigureAwait(false);
        return new HostedDictationResult(
            text, "gemini-stt", GeminiTranscriptionClient.NormalizeModel(model), GeminiTranscriptionClient.EndpointFor(model).AbsoluteUri);
    }

    public void Cancel()
    {
        try { _cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        Cancel();
        _cancellation.Dispose();
    }

    private static byte[] SpeechWav(string path)
    {
        try
        {
            var samples = ResampledAudio.ReadMono16k(path, out _);
            using var output = new MemoryStream();
            using (var writer = new WaveFileWriter(output, UploadFormat)) writer.WriteSamples(samples, 0, samples.Length);
            return output.ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException or InvalidDataException or InvalidOperationException)
        {
            throw new HostedDictationException("The recording could not be read.", "recording-unreadable", exception);
        }
    }
}
