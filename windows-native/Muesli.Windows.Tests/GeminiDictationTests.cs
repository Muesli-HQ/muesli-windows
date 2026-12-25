using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Muesli.Windows.Services;
using NAudio.Wave;

namespace Muesli.Windows.Tests;

public sealed class GeminiDictationTests : IDisposable
{
    private const string Key = "gemini-test-key";
    private readonly string _root = Directory.CreateTempSubdirectory("muesli-gemini-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task ADedicatedModelGetsAVerbatimRequestThatGoogleDoesNotStore()
    {
        var service = new FakeGemini(_ => """{"status":"completed","steps":[{"type":"model_output","content":[{"type":"text","text":" hello there \n"}]}]}""");
        using var session = new GeminiHostedDictationSession(Key, "", new GeminiTranscriptionClient(new HttpClient(service)));

        var result = await session.FinishAsync(StereoRecording(), CancellationToken.None);

        Assert.Equal("hello there", result.Text);
        Assert.Equal(GeminiTranscriptionClient.DefaultModel, result.Model);
        var request = Assert.Single(service.Requests);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/interactions", request.Uri);
        Assert.Equal(Key, request.ApiKey);
        Assert.DoesNotContain(Key, request.Uri + request.Body);
        var body = JsonNode.Parse(request.Body)!;
        Assert.False((bool)body["store"]!);
        Assert.Equal("verbatim", (string?)body["generation_config"]!["transcription_config"]!["mode"]!["type"]);
        using var sent = new WaveFileReader(new MemoryStream(Convert.FromBase64String((string)body["input"]![0]!["data"]!)));
        Assert.Equal(new WaveFormat(16_000, 16, 1), sent.WaveFormat);
        Assert.Equal(1, sent.TotalTime.TotalSeconds, precision: 1);
    }

    [Fact]
    public async Task AGeneralModelIsAskedForTheTranscriptOnlyAndItsThoughtsAreIgnored()
    {
        var service = new FakeGemini(_ => """{"candidates":[{"finishReason":"STOP","content":{"parts":[{"thought":true,"text":"hmm"},{"text":"spoken words"}]}}]}""");

        var text = await new GeminiTranscriptionClient(new HttpClient(service)).TranscribeAsync([1, 2, 3], Key, "models/gemini-helium", CancellationToken.None);

        Assert.Equal("spoken words", text);
        var request = Assert.Single(service.Requests);
        Assert.EndsWith("/models/gemini-helium:generateContent", request.Uri);
        Assert.Contains("verbatim", request.Body);
    }

    [Fact]
    public async Task ALongRecordingIsUploadedAndThenDeleted()
    {
        var deleted = false;
        var service = new FakeGemini(request =>
        {
            deleted |= request.Method == HttpMethod.Delete;
            return request.Uri.Contains("/upload/")
                ? """{"file":{"name":"files/abc123","uri":"https://generativelanguage.googleapis.com/v1beta/files/abc123"}}"""
                : """{"outputs":[{"type":"text","text":"long words"}]}""";
        });

        var text = await new GeminiTranscriptionClient(new HttpClient(service)).TranscribeAsync(
            new byte[GeminiTranscriptionClient.InlineAudioLimitBytes + 1], Key, null, CancellationToken.None);

        Assert.True(deleted);
        Assert.Equal("long words", text);
        Assert.Contains("files/abc123", service.Requests[1].Body);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/files/abc123", service.Requests[2].Uri);
    }

    [Theory]
    [InlineData("""{"candidates":[{"finishReason":"SAFETY"}]}""", "refused")]
    [InlineData("""{"promptFeedback":{"blockReason":"OTHER"}}""", "refused")]
    [InlineData("""{"candidates":[{"finishReason":"MAX_TOKENS","content":{"parts":[{"text":"half"}]}}]}""", "output-limit-reached")]
    [InlineData("""{"status":"incomplete","steps":[{"type":"model_output","content":[{"type":"text","text":"half"}]}]}""", "incomplete")]
    [InlineData("""{"candidates":[]}""", "empty-transcript")]
    [InlineData("""not json""", "malformed-response")]
    [InlineData("""[]""", "malformed-response")]
    public void ATranscriptThatIsNotCompleteIsAFailure(string payload, string category) =>
        Assert.Equal(category, Assert.Throws<HostedDictationException>(() => GeminiTranscriptionClient.ReadTranscript(payload)).Category);

    [Fact]
    public async Task FailuresNeverRevealTheKeyAndTimeoutsStaySeparateFromCancellation()
    {
        var refused = new GeminiTranscriptionClient(new HttpClient(
            new FakeGemini(_ => """{"error":{"message":"API key\n not valid"}}""", HttpStatusCode.BadRequest)));
        var error = await Assert.ThrowsAsync<HostedDictationException>(() => refused.TranscribeAsync([1], Key, null, CancellationToken.None));
        Assert.Equal("http-400", error.Category);
        Assert.Contains("API key not valid", error.Message);
        Assert.DoesNotContain(Key, error.ToString());

        var silent = new GeminiTranscriptionClient(new HttpClient(new FakeGemini(_ => "{}") { NeverAnswers = true }));
        Assert.Equal("timeout", (await Assert.ThrowsAsync<HostedDictationException>(
            () => silent.TranscribeAsync([1], Key, null, CancellationToken.None, TimeSpan.FromMilliseconds(30)))).Category);
        using var cancel = new CancellationTokenSource();
        var pending = silent.TranscribeAsync([1], Key, null, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public void GeminiIsOnlyUsedWhenChosenAndConfigured()
    {
        var chosen = new MuesliSettings { DictationProvider = "gemini", ResolvedGeminiApiKey = Key };
        Assert.IsType<GeminiHostedDictationSession>(HostedDictationSessions.Create(chosen));
        Assert.Null(HostedDictationSessions.Create(new MuesliSettings { ResolvedGeminiApiKey = Key }));
        Assert.Contains("Gemini API key", HostedDictationActivationPolicy.BlockingMessage("gemini", "sk", "sk", "a/b"));
        Assert.Contains("sent to Google Gemini", DictationProviders.Disclosure("gemini"));
    }

    private string StereoRecording()
    {
        var path = Path.Combine(_root, "dictation.wav");
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2));
        writer.WriteSamples(new float[96_000], 0, 96_000);
        return path;
    }

    private sealed record SentRequest(HttpMethod Method, string Uri, string ApiKey, string Body);

    private sealed class FakeGemini(Func<SentRequest, string> answer, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = [];
        public bool NeverAnswers { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var sent = new SentRequest(
                request.Method,
                request.RequestUri!.AbsoluteUri,
                string.Join(",", request.Headers.GetValues(GeminiTextClient.ApiKeyHeader)),
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            Requests.Add(sent);
            if (request.Method == HttpMethod.Delete) await Task.Delay(100, cancellationToken);
            if (NeverAnswers) await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(answer(sent), Encoding.UTF8, "application/json") };
        }
    }
}
