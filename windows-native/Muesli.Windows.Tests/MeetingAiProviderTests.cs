using System.Net;
using System.Net.Http;
using Muesli.Windows.Services.Chat;

namespace Muesli.Windows.Tests;

public sealed class MeetingAiProviderTests
{
    private sealed class StaticHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public Uri? Uri { get; private set; }
        public string? Key { get; private set; }
        public string Body { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri = request.RequestUri;
            Key = request.Headers.GetValues(GeminiTextClient.ApiKeyHeader).Single();
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static string Reason(string json) => Assert.Throws<SummaryProviderException>(() => GeminiTextClient.ReadText(json)).SafeReason;

    [Fact]
    public async Task GeminiKeepsTheKeyOutOfTheAddressAndReturnsOnlyVisibleText()
    {
        var handler = new StaticHandler(HttpStatusCode.OK,
            """{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"hidden","thought":true},{"text":"## Notes"},{"text":"- one"}]}}]}""");
        var text = await GeminiTextClient.RespondAsync(new HttpClient(handler), " key-1 ", "models/gemini-4-neon", "SYSTEM", "USER", 900, CancellationToken.None);

        Assert.Equal("## Notes\n- one", text);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-4-neon:generateContent", handler.Uri!.ToString());
        Assert.Equal("key-1", handler.Key);
        using var body = JsonDocument.Parse(handler.Body);
        Assert.Equal("SYSTEM", body.RootElement.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.Equal("USER", body.RootElement.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.Equal(900, body.RootElement.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32());
    }

    private sealed class HostRecorder : HttpMessageHandler
    {
        public List<string> Hosts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Hosts.Add(request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") });
        }
    }

    [Theory]
    [InlineData(SummaryProviderDisclosure.Gemini, "generativelanguage.googleapis.com")]
    [InlineData(SummaryProviderDisclosure.OpenAI, "api.openai.com")]
    [InlineData(SummaryProviderDisclosure.Anthropic, "api.anthropic.com")]
    [InlineData(SummaryProviderDisclosure.OpenRouter, "openrouter.ai")]
    public async Task ChatOnlyContactsTheChosenProvider(string provider, string host)
    {
        var recorder = new HostRecorder();
        var settings = new MuesliSettings
        {
            MeetingSummaryProvider = provider, ResolvedGeminiApiKey = "k", ResolvedOpenAIApiKey = "k",
            ResolvedAnthropicApiKey = "k", ResolvedOpenRouterApiKey = "k"
        };

        await Assert.ThrowsAsync<SummaryProviderException>(() => new MeetingSummaryTextGenerator(settings, new HttpClient(recorder))
            .GenerateAsync(new MeetingTextGenerationRequest("SYSTEM", "USER"), CancellationToken.None));

        Assert.Equal([host], recorder.Hosts);
    }

    [Fact]
    public async Task ChatWithGeminiLeavesRoomForThinkingAndSendsImages()
    {
        var handler = new StaticHandler(HttpStatusCode.OK, """{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"A chart."}]}}]}""");
        var settings = new MuesliSettings { MeetingSummaryProvider = SummaryProviderDisclosure.Gemini, ResolvedGeminiApiKey = "k" };

        await new MeetingSummaryTextGenerator(settings, new HttpClient(handler)).GenerateAsync(
            new MeetingTextGenerationRequest("SYSTEM", "What is this?") { Images = [new ChatImageInput("chart.png", [1, 2, 3], "image/png")] },
            CancellationToken.None);

        using var body = JsonDocument.Parse(handler.Body);
        Assert.Equal(32_768, body.RootElement.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32());
        var image = body.RootElement.GetProperty("contents")[0].GetProperty("parts").EnumerateArray()
            .Single(part => part.TryGetProperty("inlineData", out _)).GetProperty("inlineData");
        Assert.Equal("image/png", image.GetProperty("mimeType").GetString());
        Assert.Equal("AQID", image.GetProperty("data").GetString());
        Assert.Equal(32_768, new MeetingChatContextBudget(SummaryProviderDisclosure.Gemini, nativeTools: false).MaximumOutputTokens);
    }

    [Fact]
    public async Task GeminiFailuresNeverPassAsAnswers()
    {
        Assert.Equal("output-limit-reached", Reason("""{"candidates":[{"finishReason":"MAX_TOKENS","content":{"parts":[{"text":"half"}]}}]}"""));
        Assert.Equal("refused", Reason("""{"candidates":[{"finishReason":"SAFETY"}]}"""));
        Assert.Equal("refused", Reason("""{"promptFeedback":{"blockReason":"OTHER"}}"""));
        Assert.Equal("empty-response", Reason("""{"candidates":[]}"""));
        Assert.Equal("empty-response", Reason("""{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"x","thought":true}]}}]}"""));
        var denied = await Assert.ThrowsAsync<SummaryProviderException>(() => GeminiTextClient.RespondAsync(
            new HttpClient(new StaticHandler(HttpStatusCode.Forbidden, "{}")), "key", null, "", "hi", null, CancellationToken.None));
        Assert.Equal("http-403", denied.SafeReason);
    }

    [Fact]
    public void GeminiIsDisclosedAsAHostedProviderAndItsKeyNeverReachesTheSettingsFile()
    {
        Assert.Contains(SummaryProviderDisclosure.Gemini, SummaryProviderDisclosure.AvailableIds);
        Assert.True(SummaryProviderDisclosure.LeavesMachine(SummaryProviderDisclosure.Gemini));
        Assert.True(SummaryProviderDisclosure.For("gemini").RequiresApiKey);
        var json = JsonSerializer.Serialize(new MuesliSettings { GeminiModel = "gemini-4-neon", ResolvedGeminiApiKey = "secret-value" });
        Assert.Contains("gemini-4-neon", json);
        Assert.DoesNotContain("secret-value", json);
        Assert.Equal("local", new MuesliSettings().MeetingSummaryProvider);
    }

    [Theory]
    [InlineData("chatgpt", "gpt-6.2-sol")]
    [InlineData("openai", "gpt-6.2-sol")]
    [InlineData("gemini", "gemini-helium")]
    public void TheFirstListedModelIsTheDefault(string provider, string expected)
    {
        var listed = provider == "gemini" ? SummaryModelPreset.GeminiModels : SummaryModelPreset.OpenAIModels;
        Assert.Equal(expected, listed[0].Id);
        Assert.Equal(expected, MeetingSummaryModels.Model(new MuesliSettings { MeetingSummaryProvider = provider, OpenAIModel = "" }));
    }
}
