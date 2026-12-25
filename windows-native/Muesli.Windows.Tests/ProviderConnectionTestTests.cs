using System.Net;
using System.Net.Sockets;
using System.Text;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class ProviderConnectionTestTests
{
    private static readonly MuesliSettings Settings = new()
    {
        ResolvedOpenAIApiKey = "key-openai", ResolvedAnthropicApiKey = "key-anthropic", ResolvedGeminiApiKey = "key-gemini",
        ResolvedOpenRouterApiKey = "key-openrouter", OpenAIModel = "gpt-test", AnthropicModel = "claude-test", GeminiModel = "gemini-test",
        OpenRouterModel = "vendor/test"
    };

    [Theory]
    [InlineData("openai", 200, "{}", ProviderConnectionStatus.Works, "Connected to OpenAI.")]
    [InlineData("openai", 401, "{}", ProviderConnectionStatus.WrongKey, "did not accept the key")]
    [InlineData("openai", 404, "{}", ProviderConnectionStatus.ModelNotFound, "gpt-test")]
    [InlineData("openai", 503, "{}", ProviderConnectionStatus.Other, "not available right now")]
    [InlineData("openai", 429, "{}", ProviderConnectionStatus.Other, "usage limit")]
    [InlineData("anthropic", 200, "{}", ProviderConnectionStatus.Works, "Connected to Anthropic.")]
    [InlineData("anthropic", 401, "{}", ProviderConnectionStatus.WrongKey, "did not accept the key")]
    [InlineData("gemini", 200, "{}", ProviderConnectionStatus.Works, "Connected to Gemini.")]
    [InlineData("gemini", 400, """{"error":{"status":"INVALID_ARGUMENT","message":"API key not valid.","details":[{"reason":"API_KEY_INVALID"}]}}""",
        ProviderConnectionStatus.WrongKey, "did not accept the key")]
    [InlineData("openrouter", 200, """{"choices":[{"message":{"content":"OK"}}]}""", ProviderConnectionStatus.Works, "Connected to OpenRouter.")]
    [InlineData("openrouter", 400, """{"error":{"code":400,"message":"vendor/test is not a valid model ID"}}""", ProviderConnectionStatus.ModelNotFound, "vendor/test")]
    [InlineData("openrouter", 402, "{}", ProviderConnectionStatus.Other, "out of credit")]
    public async Task TheServersAnswerBecomesAPlainResult(string provider, int status, string body, ProviderConnectionStatus expected, string wording)
    {
        await using var server = new FakeServer(status, body);
        var result = await ProviderConnectionTest.RunAsync(provider, Settings, default, server.Client());
        Assert.Equal(expected, result.Status);
        Assert.Contains(wording, result.Message);
        Assert.Contains($"key-{provider}", Assert.Single(server.Requests));
    }

    [Fact]
    public async Task AModelThatIsNotLoadedInLmStudioIsReported()
    {
        await using var server = new FakeServer(200, """{"data":[{"id":"other-model"}]}""");
        var settings = Settings with { LmStudioEndpoint = server.Address, LmStudioModel = "wanted-model" };
        var missing = await ProviderConnectionTest.RunAsync("lmstudio", settings, default);
        Assert.Equal(ProviderConnectionStatus.ModelNotFound, missing.Status);
        Assert.Contains("wanted-model", missing.Message);
        Assert.True((await ProviderConnectionTest.RunAsync("lmstudio", settings with { LmStudioModel = "other-model" }, default)).Works);
    }

    [Fact]
    public async Task NoServerNoKeyAndLocalHaveTheirOwnResults()
    {
        var server = new FakeServer(200, "{}");
        var client = server.Client();
        await server.DisposeAsync();
        Assert.Equal(ProviderConnectionStatus.NoNetwork, (await ProviderConnectionTest.RunAsync("openai", Settings, default, client)).Status);
        Assert.Equal(ProviderConnectionStatus.WrongKey, (await ProviderConnectionTest.RunAsync("anthropic", new MuesliSettings(), default, client)).Status);
        Assert.True((await ProviderConnectionTest.RunAsync("local", Settings, default, client)).Works);
    }

    private sealed class FakeServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _serving;

        public FakeServer(int status, string body)
        {
            _listener.Start();
            _serving = ServeAsync(status, body);
        }

        public List<string> Requests { get; } = [];
        public string Address => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        public HttpClient Client() => new(new ToThisServer(new Uri(Address)));

        private async Task ServeAsync(int status, string body)
        {
            try
            {
                while (true)
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var stream = client.GetStream();
                    var buffer = new byte[16_384];
                    Requests.Add(Encoding.UTF8.GetString(buffer, 0, await stream.ReadAsync(buffer, _stop.Token)));
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(
                        $"HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}"), _stop.Token);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await _serving;
            _listener.Dispose();
        }
    }

    private sealed class ToThisServer(Uri server) : DelegatingHandler(new HttpClientHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = new Uri(server, request.RequestUri!.PathAndQuery);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
