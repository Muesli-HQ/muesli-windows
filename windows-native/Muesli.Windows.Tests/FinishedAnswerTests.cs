using System.Net;
using System.Text;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class FinishedAnswerTests
{
    private const string Delta = "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Dear team, we will\"}\n";

    [Theory]
    [InlineData("", "incomplete-response")]
    [InlineData("data: {\"type\":\"response.incomplete\",\"response\":{\"status\":\"incomplete\",\"incomplete_details\":{\"reason\":\"max_output_tokens\"}}}\n", "output-limit-reached")]
    [InlineData("data: {\"type\":\"response.incomplete\",\"response\":{\"status\":\"incomplete\",\"incomplete_details\":{\"reason\":\"content_filter\"}}}\n", "refused")]
    [InlineData("data: {\"type\":\"response.failed\",\"response\":{\"status\":\"failed\",\"error\":{\"message\":\"x\"}}}\n", "provider-error")]
    public async Task ACutOffChatGptStreamIsNeverAnAnswer(string ending, string reason)
    {
        var error = await Assert.ThrowsAsync<SummaryProviderException>(() => ChatGptResponsesClient.ReadEventStreamAsync(new StringReader(Delta + ending)));
        Assert.Equal(reason, error.SafeReason);
    }

    [Fact]
    public async Task OnlyTheFinalAnswerIsUsedWhenChatGptAlsoSendsCommentary()
    {
        const string stream = """
            data: {"type":"response.output_text.delta","delta":"I'll make this more formal."}
            data: {"type":"response.output_text.delta","delta":"Dear team,"}
            data: {"type":"response.completed","response":{"status":"completed","output":[{"type":"message","phase":"commentary","content":[{"type":"output_text","text":"I'll make this more formal."}]},{"type":"message","phase":"final_answer","content":[{"type":"output_text","text":"Dear team,"}]}]}}

            """;
        Assert.Equal("Dear team,", await ChatGptResponsesClient.ReadEventStreamAsync(new StringReader(stream)));
    }

    [Fact]
    public async Task AStalledChatGptAnswerEndsAtItsTimeLimit()
    {
        var error = await Assert.ThrowsAsync<SummaryProviderException>(() => ChatGptResponsesClient.RespondAsync(
            new HttpClient(new Stalling()), new ChatGptCredential("token", "account"), "gpt-test", "S", "U", "1.0", default,
            answerLimit: TimeSpan.FromMilliseconds(100)).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal("timeout", error.SafeReason);
    }

    [Theory]
    [InlineData("openai", """{"status":"incomplete","incomplete_details":{"reason":"max_output_tokens"},"output":[{"type":"message","content":[{"type":"output_text","text":"Half"}]}]}""", "output-limit-reached")]
    [InlineData("openai", """{"status":"completed","output":[{"type":"message","content":[{"type":"refusal","refusal":"No"}]}]}""", "refused")]
    [InlineData("openrouter", """{"choices":[{"finish_reason":"length","message":{"content":"Half"}}]}""", "output-limit-reached")]
    [InlineData("openrouter", """{"choices":[{"finish_reason":"content_filter","message":{"content":"Half"}}]}""", "refused")]
    [InlineData("openrouter", """{"choices":[{"finish_reason":"error","message":{"content":"Half"}}]}""", "provider-error")]
    [InlineData("lmstudio", """{"choices":[{"finish_reason":"length","message":{"content":"Half"}}]}""", "output-limit-reached")]
    [InlineData("ollama", """{"done":true,"done_reason":"length","message":{"content":"Half"}}""", "output-limit-reached")]
    [InlineData("ollama", """{"done":false,"message":{"content":"Half"}}""", "incomplete-response")]
    [InlineData("anthropic", """{"stop_reason":"max_tokens","content":[{"type":"text","text":"Half"}]}""", "output-limit-reached")]
    [InlineData("anthropic", """{"stop_reason":"refusal","content":[{"type":"text","text":"Half"}]}""", "refused")]
    [InlineData("gemini", """{"candidates":[{"finishReason":"MAX_TOKENS","content":{"parts":[{"text":"Half"}]}}]}""", "output-limit-reached")]
    [InlineData("gemini", """{"candidates":[{"finishReason":"SAFETY","content":{"parts":[{"text":"Half"}]}}]}""", "refused")]
    public async Task AnUnfinishedAnswerIsNeverSavedAsNotes(string provider, string reply, string reason)
    {
        var settings = new MuesliSettings
        {
            MeetingSummaryProvider = provider, ResolvedOpenAIApiKey = "k", ResolvedOpenRouterApiKey = "k", ResolvedAnthropicApiKey = "k", ResolvedGeminiApiKey = "k",
            OllamaModel = "m", LmStudioModel = "m"
        };
        var result = await MeetingSummaryService.CreateSummaryResultAsync("[00:00:01] You: Ship on Friday.", "Planning", settings,
            httpClient: new HttpClient(new Replying(reply)));
        Assert.Equal(reason, result.SafeFailureReason);
        Assert.DoesNotContain("Half", result.Summary);
    }

    private sealed class Replying(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private sealed class Stalling : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Silent()) });

        private sealed class Silent : MemoryStream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 0;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }
    }
}
