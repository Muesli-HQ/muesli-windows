using System.Net;
using System.Net.Http;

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
        Assert.Equal(expected, SummaryModelPreset.For(provider)[0].Id);
        Assert.Equal(expected, MeetingSummaryModels.Model(new MuesliSettings { MeetingSummaryProvider = provider, OpenAIModel = "" }));
    }

    [Fact]
    public void ChoosingAModelChangesOnlyThatProviderAndSavedModelsStayInTheMenu()
    {
        var settings = new MuesliSettings { MeetingSummaryProvider = "chatgpt", ChatGptSummaryModel = "gpt-6-luna", OpenAIModel = "gpt-5.4-mini" };
        Assert.Equal("gpt-6-luna", MeetingSummaryModels.Model(settings));
        var chosen = MeetingSummaryModels.WithModel(settings, "chatgpt", "gpt-6.1-terra");
        Assert.Equal("gpt-6.1-terra", MeetingSummaryModels.Model(chosen));
        Assert.Equal("gpt-5.4-mini", chosen.OpenAIModel);

        var menu = SummaryModelPreset.MenuPresets("openai", "gpt-5.4-mini");
        Assert.Equal(SummaryModelPreset.OpenAIModels.Count + 1, menu.Count);
        Assert.Equal(new SummaryModelPreset("gpt-5.4-mini", "Custom: gpt-5.4-mini"), menu[^1]);
        Assert.Equal(SummaryModelPreset.OpenAIModels.Count, SummaryModelPreset.MenuPresets("openai", "gpt-6.2-sol").Count);
        Assert.Equal("llama3", Assert.Single(SummaryModelPreset.MenuPresets("ollama", "llama3")).Label);

        foreach (var provider in SummaryProviderDisclosure.AvailableIds.Where(id => id != SummaryProviderDisclosure.Local))
            Assert.Equal("picked-model", MeetingSummaryModels.Model(MeetingSummaryModels.WithModel(settings with { MeetingSummaryProvider = provider }, provider, "picked-model")));
    }

    private static MeetingChatProviderIssue Issue(MuesliSettings settings, bool signedIn = false, string? key = null, string? claude = null) =>
        MeetingChatProviderStatus.For(settings, signedIn, _ => key, _ => claude).Issue;

    [Fact]
    public void ChatSaysExactlyWhatEachProviderStillNeeds()
    {
        MuesliSettings With(string provider) => new() { MeetingSummaryProvider = provider };
        Assert.Equal(MeetingChatProviderIssue.NotConnected, Issue(With("local")));
        Assert.Equal(MeetingChatProviderIssue.SignInRequired, Issue(With("chatgpt")));
        Assert.Equal(MeetingChatProviderIssue.None, Issue(With("chatgpt"), signedIn: true));
        Assert.Equal(MeetingChatProviderIssue.AppNotFound, Issue(With("claude_code")));
        Assert.Equal(MeetingChatProviderIssue.None, Issue(With("claude_code"), claude: "claude.exe"));
        foreach (var provider in new[] { "openai", "anthropic", "gemini" })
        {
            Assert.Equal(MeetingChatProviderIssue.MissingApiKey, Issue(With(provider)));
            Assert.Equal(MeetingChatProviderIssue.None, Issue(With(provider), key: "from-environment"));
        }
        Assert.Equal(MeetingChatProviderIssue.None, Issue(With("gemini") with { ResolvedGeminiApiKey = "stored" }));
        Assert.Equal(MeetingChatProviderIssue.MissingModel, Issue(With("lmstudio") with { LmStudioModel = "" }));
        Assert.Equal(MeetingChatProviderIssue.None, Issue(With("ollama") with { OllamaModel = "llama3" }));
        Assert.All(SummaryProviderDisclosure.AvailableIds.Select(id => MeetingChatProviderStatus.For(With(id), false, _ => null, _ => null)),
            status => Assert.Equal(status.IsReady, status.Message.Length == 0));
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _ticks = 1;
        public void Advance(int milliseconds) => _ticks += milliseconds * TimeSpan.TicksPerMillisecond;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
    }

    [Fact]
    public async Task StreamedAnswersShowOnlyTheReadableMarkdown()
    {
        var shown = new List<string>();
        var time = new ManualTime();
        var stream = new MeetingChatAnswerStream(text => { shown.Add(text); return Task.CompletedTask; }, time);
        await stream.AppendAsync("""{"status":"answered","mark""");
        time.Advance(100);
        await stream.AppendAsync("down\":\"Ship ");
        await stream.AppendAsync("Fri");
        time.Advance(100);
        await stream.AppendAsync("day \\u00e9\\n- on");
        await stream.AppendAsync("e\"}");
        await stream.FlushAsync();
        Assert.Equal(["Ship ", "Ship Friday \u00e9\n- on", "Ship Friday \u00e9\n- one"], shown);
    }

    [Theory]
    [InlineData("""{"tool":"search_dictations","query":"x"}""", null)]
    [InlineData("""{"markdown":"half \u""", "half ")]
    [InlineData("""{"markdown":"face \ud83d""", "face ")]
    [InlineData("""{"markdown":"a\"b""", "a\"b")]
    [InlineData("plain text", null)]
    public void PartialAnswersNeverShowBrokenCharactersOrToolCalls(string raw, string? expected) =>
        Assert.Equal(expected, MeetingChatAnswerStream.Markdown(raw));

    [Fact]
    public void ScopeDatesMustBeOrderedAndNotInTheFuture()
    {
        var now = new DateTimeOffset(2026, 10, 31, 15, 0, 0, TimeSpan.FromHours(5.5));
        var today = new DateTimeOffset(2026, 10, 31, 0, 0, 0, now.Offset);
        bool Valid(DateTimeOffset? start, DateTimeOffset? end) =>
            MeetingChatScopePresentation.HasValidDates(MeetingChatScope.All with { StartDate = start, EndDateExclusive = end }, now);
        Assert.True(Valid(null, null));
        Assert.True(Valid(today, today.AddDays(1)));
        Assert.True(Valid(today.AddDays(-3), null));
        Assert.False(Valid(today.AddDays(1), null));
        Assert.False(Valid(null, today.AddDays(2)));
        Assert.False(Valid(today, today));

        MeetingChatSourceChoice Meeting(DateTimeOffset at) => new("m", "Meeting", at, null);
        Assert.Equal((today, today), MeetingChatScopePresentation.DateBounds([], now));
        Assert.Equal((today.AddDays(-9), today), MeetingChatScopePresentation.DateBounds([Meeting(now.AddDays(-9)), Meeting(now.AddDays(4))], now));
    }

    [Fact]
    public void ScopeLabelsNameWhatIsSearched()
    {
        string Label(MeetingChatScope scope) => MeetingChatScopePresentation.ScopeLabel(scope, id => id == "f" ? "Clients" : null, [new("m1", "Launch", default, null)]);
        Assert.Equal("Saved history", Label(MeetingChatScope.SavedHistory));
        Assert.Equal("All saved meetings", Label(MeetingChatScope.All));
        Assert.Equal("Clients · This folder only", Label(new(MeetingChatSelection.Folder("f"))));
        Assert.Equal("Choose meetings", Label(new(MeetingChatSelection.Meetings([]))));
        Assert.Equal("Launch", Label(new(MeetingChatSelection.Meetings(["m1"]))));
        Assert.Equal("2 selected meetings", Label(new(MeetingChatSelection.Meetings(["m1", "m2"]))));
    }
}
