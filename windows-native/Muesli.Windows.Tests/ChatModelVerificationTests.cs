using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Chat;
using Muesli.Windows.Services.Persistence;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.Tests;

// Which model chat may choose, what the user is told about it, and what is repeated of a call. The model servers
// are an in-memory handler: nothing here opens a connection, reads a credential or knows a real one.
public sealed class ChatModelVerificationTests : IDisposable
{
    private const string Secret = "sk-PRIVATEKEY0123456789";
    private const string Cloud = "gpt-oss:120b-cloud";

    private MuesliSettings _settings = new()
    {
        MeetingSummaryProvider = "openai", OpenAIModel = "gpt-5.4-mini", DictationModelId = "parakeet-v3", ResolvedOpenAIApiKey = Secret, ResolvedOpenRouterApiKey = Secret,
        ResolvedAnthropicApiKey = Secret, ResolvedCustomLlmApiKey = Secret, OllamaModel = "qwen3:8b", LmStudioModel = "local-one", CustomLlmModel = "custom-one"
    };
    private int _saves;
    private readonly List<ChatSettingReview> _asked = [];
    private Func<bool> _answer = () => true;
    private Func<MuesliSettings, string, CancellationToken, Task<ChatModelCheck>>? _inspect = (_, _, _) => Task.FromResult(new ChatModelCheck());

    private ChatSettingsCatalog Catalog() => new(() => _settings, settings => { _saves++; _settings = settings; }, new ChatSettingsHost
    {
        Confirm = (review, _) =>
        {
            _asked.Add(review);
            return Task.FromResult(_answer());
        },
        InspectModel = _inspect, IsProviderReady = (_, _) => true, HasEnvironmentKey = _ => false, IsModelReady = _ => true
    });

    private JsonObject Set(string key, string value) => (JsonObject)JsonNode.Parse(Catalog().Execute(new(ChatSettingsAction.Set, key, value)))!;
    private static string Str(JsonNode? node) => node!.GetValue<string>();

    private string Review(string key, string value)
    {
        _asked.Clear();
        _answer = () => false;
        Assert.Equal("denied", Str(Set(key, value)["outcome"]));
        var review = Assert.Single(_asked);
        Assert.DoesNotContain("local", review.Title, StringComparison.OrdinalIgnoreCase);
        return review.Message;
    }

    private void AssertUnavailable(JsonObject result, string outcome = "unavailable")
    {
        Assert.Equal(outcome, Str(result["outcome"]));
        Assert.Null(result["saved"]);
        Assert.Empty(_asked);
        Assert.Equal(0, _saves);
    }

    // ── Where the text goes ─────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("gpt-oss:120b-cloud", true)]
    [InlineData("glm-4.6:cloud", true)]
    [InlineData(" Someone/Model:671B-CLOUD ", true)]
    [InlineData("qwen3:8b", false)]
    [InlineData("nimbus-cloud", false)]
    [InlineData("cloud/model:8b", false)]
    [InlineData("model:mycloud", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OllamaCloudModelsAreRecognizedByTheirTag(string? model, bool cloud) => Assert.Equal(cloud, SummaryProviderDisclosure.IsOllamaCloudModel(model));

    [Theory]
    [InlineData("http://localhost:11434", "qwen3:8b", false)]
    [InlineData("http://localhost:11434", Cloud, true)]
    [InlineData("http://192.168.7.7:11434", "qwen3:8b", true)]
    [InlineData("http://192.168.7.7:11434", Cloud, true)]
    public void EveryDisclosureAboutOllamaAgreesWithItself(string endpoint, string model, bool leaves)
    {
        Assert.Equal(leaves, SummaryProviderDisclosure.LeavesMachine("ollama", endpoint, ollamaModel: model));
        var settings = _settings with { MeetingSummaryProvider = "ollama", OllamaEndpoint = endpoint, OllamaModel = model };
        foreach (var text in new[]
                 {
                     SummaryProviderDisclosure.DisclosureFor("ollama", endpoint, ollamaModel: model),
                     // The chat model picker, whether Ollama is chosen or only offered.
                     ChatProviders.Choices(settings).Single(choice => choice.Id == "ollama").Disclosure,
                     ChatProviders.Choices(settings with { MeetingSummaryProvider = "openai" }).Single(choice => choice.Id == "ollama").Disclosure
                 })
        {
            Assert.Equal(leaves, text.Contains("It leaves this machine", StringComparison.Ordinal));
            Assert.Equal(!leaves, text.Contains("Nothing leaves your computer", StringComparison.Ordinal));
            Assert.Equal(model == Cloud, text.Contains("Ollama's cloud servers", StringComparison.Ordinal));
        }
        Assert.All(SummaryProviderDisclosure.Available.Where(info => info.Id is "ollama" or "lmstudio" or "custom"), info => Assert.DoesNotContain("local", info.DisplayName, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SettingsAndOnboardingPassTheModelToTheDisclosure()
    {
        static string Source(params string[] path) => File.ReadAllText(TestRepositoryLayout.Combine(["windows-native", "Muesli.Windows.WinUI", .. path])).ReplaceLineEndings("\n");
        var settings = Source("ViewModels", "SettingsPageViewModel.cs");
        Assert.Contains("CustomLlmEndpoint,\n            OllamaModel);", settings);
        // Typing another model changes the text at once.
        Assert.Contains("[NotifyPropertyChangedFor(nameof(SummaryDisclosure))]\n    [ObservableProperty] public partial string OllamaModel", settings);
        Assert.Contains("_draft.Current.OllamaModel);", Source("ViewModels", "OnboardingViewModel.cs"));
        Assert.Contains("unless the model is an Ollama cloud model", Source("Pages", "SettingsPage.xaml"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACloudModelOnThisPcIsNeverCalledLocal(bool active)
    {
        // Switching to the provider, then changing the model of the provider in use, or of one that is not.
        _settings = _settings with { OllamaEndpoint = "http://someone:PRIVATE@localhost:11434", OllamaModel = Cloud };
        if (active)
        {
            var provider = Review("summary_provider", "ollama");
            Assert.Contains($"OpenAI API → Ollama, model {Cloud}", provider);
            AssertCloud(provider);
            _settings = _settings with { MeetingSummaryProvider = "ollama" };
        }
        _settings = _settings with { OllamaModel = "qwen3:8b" };
        var model = Review("summary_ollama_model", Cloud);
        AssertCloud(model);
        Assert.Equal(!active, model.Contains("used only if you switch to Ollama", StringComparison.Ordinal));
        Assert.Equal(active, model.Contains("share this model", StringComparison.Ordinal));

        static void AssertCloud(string message)
        {
            Assert.Contains("passes it on to Ollama's cloud servers", message);
            Assert.Contains("It leaves this machine", message);
            Assert.Contains("Server: localhost:11434.", message);
            Assert.DoesNotContain("Nothing leaves", message);
            Assert.DoesNotContain("PRIVATE", message);
        }
    }

    [Fact]
    public void ALocalModelARemoteServerAndADisguisedCloudModelAreToldApart()
    {
        var local = Review("summary_ollama_model", "llama3.1:8b");
        Assert.Contains("Nothing leaves your computer", local);
        Assert.DoesNotContain("It leaves this machine", local);

        _settings = _settings with { MeetingSummaryProvider = "ollama", OllamaModel = Cloud };
        Assert.Contains("Nothing leaves your computer", Review("summary_ollama_model", "llama3.1:8b"));

        _settings = _settings with { OllamaEndpoint = "http://192.168.7.7:11434" };
        var remote = Review("summary_ollama_model", "llama3.1:8b");
        Assert.Contains("remote Ollama server you configured. It leaves this machine. Server: 192.168.7.7:11434.", remote);
        Assert.DoesNotContain("Nothing leaves", remote);

        // Ollama lets anybody give a cloud model another name, and says so when it is asked.
        _settings = _settings with { OllamaEndpoint = "http://localhost:11434" };
        _inspect = (_, _, _) => Task.FromResult(new ChatModelCheck(Cloud: true));
        var renamed = Review("summary_ollama_model", "my-helper:latest");
        Assert.Contains("Ollama's cloud servers", renamed);
        Assert.DoesNotContain("Nothing leaves", renamed);
    }

    // ── Which model may be chosen ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("speech-labs/fake-text-only")]
    [InlineData("openai/gpt-4o")]
    [InlineData("whisper-labs/transcribe")]
    [InlineData("OPENAI/WHISPER-1")]
    public void ANameAloneNeverMakesAnOpenRouterSpeechModel(string model)
    {
        var edit = Set("openrouter_dictation_model", model);
        AssertUnavailable(edit, "not_changed");
        Assert.Contains("Settings > Dictation", Str(edit["error"]));

        // The same model, saved by hand, is no way around it.
        _settings = _settings with { OpenRouterDictationModel = model };
        var before = _settings;
        var change = Set("dictation_provider", "openrouter");
        AssertUnavailable(change);
        Assert.Contains("Settings > Dictation", Str(change["error"]));
        Assert.DoesNotContain(model, change.ToJsonString());
        Assert.Same(before, _settings);
    }

    [Fact]
    public void AKnownOpenRouterSpeechModelIsChosenAndThenUsed()
    {
        foreach (var model in OpenRouterTranscriptionClient.KnownModels)
        {
            _settings = _settings with { DictationProvider = "local", OpenRouterDictationModel = "" };
            Assert.Equal("changed", Str(Set("openrouter_dictation_model", model)["outcome"]));
            Assert.Equal("changed", Str(Set("dictation_provider", "openrouter")["outcome"]));
            Assert.Equal(("openrouter", model), (_settings.DictationProvider, _settings.OpenRouterDictationModel));
        }
        _settings = _settings with { DictationProvider = "local", OpenAIDictationModel = "gpt-4o" };
        Assert.Equal("unavailable", Str(Set("dictation_provider", "openai")["outcome"]));
    }

    public static TheoryData<string, string> Hosted => new()
    {
        { "openai", "summary_openai_model" }, { "openrouter", "summary_openrouter_model" }, { "anthropic", "summary_anthropic_model" }, { "chatgpt", "summary_chatgpt_model" },
        { "claude_code", "summary_claude_code_model" }
    };

    private static MuesliSettings WithModel(MuesliSettings settings, string model) =>
        settings with { OpenAIModel = model, OpenRouterModel = model, AnthropicModel = model, ChatGptModel = model, ClaudeCodeModel = model };

    [Theory]
    [MemberData(nameof(Hosted))]
    public void AHostedProviderIsOnlyUsedWithAModelThisBuildKnows(string provider, string key)
    {
        _settings = WithModel(_settings, "openai/text-embedding-x") with { MeetingSummaryProvider = "local" };
        // Switching and editing agree, both before anybody is asked.
        var change = Set("summary_provider", provider);
        AssertUnavailable(change);
        Assert.Contains("Settings > Meetings", Str(change["error"]));
        AssertUnavailable(Set(key, "qa-made-up"), "not_changed");
        // What the user saved is reported, and asking for it again is no change.
        Assert.Equal("unchanged", Str(Set(key, "openai/text-embedding-x")["outcome"]));

        // Choosing a known one makes the switch possible and leaves the other providers alone.
        var get = JsonNode.Parse(Catalog().Execute(new(ChatSettingsAction.Get, key)))!;
        var known = Str(((JsonArray)get["options"]!)[^1]);
        var others = _settings;
        Assert.Equal("changed", Str(Set(key, known)["outcome"]));
        Assert.Equal("changed", Str(Set("summary_provider", provider)["outcome"]));
        Assert.Equal(provider, _settings.MeetingSummaryProvider);
        Assert.Equal(4, new[]
        {
            others.OpenAIModel == _settings.OpenAIModel, others.OpenRouterModel == _settings.OpenRouterModel, others.AnthropicModel == _settings.AnthropicModel,
            others.ChatGptModel == _settings.ChatGptModel, others.ClaudeCodeModel == _settings.ClaudeCodeModel
        }.Count(same => same));
    }

    [Theory]
    [MemberData(nameof(Hosted))]
    public void TheModelsAppsOwnDefaultsAreKnown(string provider, string key)
    {
        _settings = new MuesliSettings { MeetingSummaryProvider = "local" };
        Assert.Contains(MeetingSummaryModels.Model(_settings with { MeetingSummaryProvider = provider }), MeetingSummaryModels.KnownModels(provider)!);
        Assert.Equal("changed", Str(Set("summary_provider", provider)["outcome"]));
        Assert.NotEmpty(key);
    }

    [Fact]
    public void AProviderAlreadyInUseIsNotCalledBrokenForItsModel()
    {
        _settings = _settings with { OpenAIModel = "gpt-private-preview" };
        var get = JsonNode.Parse(Catalog().Execute(new(ChatSettingsAction.Get, "summary_provider")))!;
        Assert.Equal("openai", Str(get["effective"]));
    }

    public static TheoryData<string, string, string> OwnServers => new()
    {
        { "ollama", "summary_ollama_model", "qa-never-installed:9b" }, { "lmstudio", "summary_lmstudio_model", "qa-never/loaded" }, { "custom", "summary_custom_model", "qa-never-served" }
    };

    [Theory]
    [MemberData(nameof(OwnServers))]
    public void AModelTheServerDoesNotHaveIsRefusedBeforeAskingOnEditAndOnSwitch(string provider, string key, string model)
    {
        var looked = new List<(string Provider, string Model)>();
        _inspect = (settings, asked, _) =>
        {
            looked.Add((asked, MeetingSummaryModels.Model(settings with { MeetingSummaryProvider = asked })));
            return Task.FromResult(new ChatModelCheck(ChatModelDiscovery.NotInstalled));
        };
        var edit = Set(key, model);
        AssertUnavailable(edit);
        Assert.Contains(ChatModelDiscovery.NotInstalled, Str(edit["error"]));

        _settings = _settings with { OllamaModel = model, LmStudioModel = model, CustomLlmModel = model };
        AssertUnavailable(Set("summary_provider", provider));
        Assert.Equal([(provider, model), (provider, model)], looked);

        // Without a way to look, or when looking fails, nothing is taken on trust.
        _settings = _settings with { OllamaModel = "a:1b", LmStudioModel = "a", CustomLlmModel = "a" };
        _inspect = null;
        AssertUnavailable(Set(key, model));
        AssertUnavailable(Set("summary_provider", provider));
        _inspect = (_, _, _) => throw new InvalidOperationException("http://PRIVATE:1");
        var failed = Set(key, model);
        AssertUnavailable(failed);
        Assert.DoesNotContain("PRIVATE", failed.ToJsonString());

        _inspect = (_, _, _) => Task.FromResult(new ChatModelCheck());
        Assert.Equal("changed", Str(Set(key, model)["outcome"]));
        Assert.Equal("changed", Str(Set("summary_provider", provider)["outcome"]));
    }

    [Theory]
    [InlineData("summary_ollama_model", "llama3.1:8b", "gone")]
    [InlineData("summary_ollama_model", "llama3.1:8b", "cloud")]
    [InlineData("summary_ollama_model", "llama3.1:8b", "failed")]
    [InlineData("summary_provider", "ollama", "gone")]
    [InlineData("summary_provider", "ollama", "cloud")]
    [InlineData("summary_provider", "lmstudio", "gone")]
    public void TheModelIsLookedUpAgainBeforeTheApprovedChangeIsSaved(string key, string value, string meanwhile)
    {
        var looks = 0;
        _inspect = (_, _, _) => ++looks == 1 ? Task.FromResult(new ChatModelCheck()) : meanwhile switch
        {
            "gone" => Task.FromResult(new ChatModelCheck(ChatModelDiscovery.NotInstalled)),
            // The user approved a question that said nothing leaves this PC.
            "cloud" => Task.FromResult(new ChatModelCheck(Cloud: true)),
            _ => throw new InvalidOperationException()
        };
        var before = _settings;
        Assert.Equal("stale", Str(Set(key, value)["outcome"]));
        Assert.Equal((2, 1, 0), (looks, _asked.Count, _saves));
        Assert.Same(before, _settings);
    }

    [Fact]
    public async Task SettingsChangedDuringTheSecondLookMakeTheApprovalStale()
    {
        var second = new TaskCompletionSource<ChatModelCheck>();
        var looks = 0;
        _inspect = (_, _, _) => ++looks == 1 ? Task.FromResult(new ChatModelCheck()) : second.Task;
        var running = Catalog().ExecuteAsync(new(ChatSettingsAction.Set, "summary_provider", "ollama"));
        Assert.False(running.IsCompleted);
        _settings = _settings with { OllamaEndpoint = "http://192.168.7.7:11434" };
        second.SetResult(new ChatModelCheck());
        Assert.Equal("stale", Str(JsonNode.Parse(await running)!["outcome"]));
        Assert.Equal((0, "openai"), (_saves, _settings.MeetingSummaryProvider));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task StoppingDuringEitherLookChangesNothing(int stopAt)
    {
        using var stop = new CancellationTokenSource();
        var looks = 0;
        _inspect = async (_, _, token) =>
        {
            if (++looks == stopAt)
            {
                stop.Cancel();
                await Task.Delay(Timeout.Infinite, token);
            }
            return new ChatModelCheck();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Catalog().ExecuteAsync(new(ChatSettingsAction.Set, "summary_provider", "ollama"), stop.Token));
        Assert.Equal((stopAt - 1, 0, "openai"), (_asked.Count, _saves, _settings.MeetingSummaryProvider));
    }

    // ── Asking the server on this PC ────────────────────────────────────────────────────────────

    private sealed class Server(Func<string, (HttpStatusCode Status, string Body)> reply) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.True(request.RequestUri!.IsLoopback);
            var body = request.Content is null ? "" : " " + await request.Content.ReadAsStringAsync(cancellationToken);
            Assert.Empty(request.Headers);
            Requests.Add($"{request.Method} {request.RequestUri}{body}");
            var (status, text) = reply(request.RequestUri.AbsolutePath);
            return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
    }

    private async Task<(ChatModelCheck Check, List<string> Requests)> InspectAsync(string provider, Func<string, string?> reply, HttpStatusCode status = HttpStatusCode.OK)
    {
        var server = new Server(path => reply(path) is { } text ? (status, text) : (HttpStatusCode.NotFound, "{}"));
        using var http = new HttpClient(server);
        return (await ChatModelDiscovery.InspectAsync(_settings, provider, http, TimeSpan.FromSeconds(30), default), server.Requests);
    }

    private static string? Ollama(string path, string tags, string show) => path switch { "/api/tags" => tags, "/api/show" => show, _ => null };

    [Theory]
    [InlineData("qwen3:8b", """{"models":[{"name":"other:1b"},{"name":"qwen3:8b"}]}""", """{"capabilities":["completion","tools"]}""", null, false)]
    [InlineData("qwen3", """{"models":[{"model":"Qwen3:latest"}]}""", """{"capabilities":["completion"]}""", null, false)]
    [InlineData("hf.co/someone/model", """{"models":[{"name":"hf.co/someone/model:latest"}]}""", """{"capabilities":["completion"]}""", null, false)]
    [InlineData("alias:1", """{"models":[{"name":"alias:1"}]}""", """{"capabilities":["completion"],"remote_host":"https://ollama.com:443"}""", null, true)]
    [InlineData("qa-never-installed:9b", """{"models":[{"name":"qwen3:8b"}]}""", "{}", ChatModelDiscovery.NotInstalled, false)]
    [InlineData("qwen3:8b", """{"models":[{"name":"qwen3:80b"},{"name":"qwen3"}]}""", "{}", ChatModelDiscovery.NotInstalled, false)]
    [InlineData("embedder", """{"models":[{"name":"embedder:latest"}]}""", """{"capabilities":["embedding"]}""", ChatModelDiscovery.NotForChat, false)]
    [InlineData("old", """{"models":[{"name":"old:latest"}]}""", """{"modelfile":"x"}""", ChatModelDiscovery.Unclear, false)]
    [InlineData("old", """{"models":"none"}""", "{}", ChatModelDiscovery.NoAnswer, false)]
    [InlineData("old", "<html>", "{}", ChatModelDiscovery.NoAnswer, false)]
    public async Task OllamaIsAskedWhatItHasAndWhatTheModelCanDo(string model, string tags, string show, string? problem, bool cloud)
    {
        _settings = _settings with { OllamaModel = model, OllamaEndpoint = "http://someone:PRIVATE@localhost:11434" };
        var (check, requests) = await InspectAsync("ollama", path => Ollama(path, tags, show));
        Assert.Equal(new ChatModelCheck(problem, cloud), check);
        // Only the model's own id is ever sent, and only for a model that is there.
        Assert.Equal("GET http://localhost:11434/api/tags", requests[0]);
        if (requests.Count > 1) Assert.Equal($"POST http://localhost:11434/api/show {{\"model\":\"{model}\",\"verbose\":false}}", requests[1]);
        Assert.Equal(problem is null or ChatModelDiscovery.NotForChat or ChatModelDiscovery.Unclear ? 2 : 1, requests.Count);
    }

    [Theory]
    [InlineData(Cloud, """{"name":"gpt-oss:120b-cloud"}""", null)]
    [InlineData("alias:1", """{"name":"alias:1","remote_model":"gpt-oss:120b","remote_host":"https://ollama.com:443"}""", null)]
    [InlineData(Cloud, """{"name":"gpt-oss:120b-cloud","capabilities":["embedding"]}""", ChatModelDiscovery.NotForChat)]
    public async Task ACloudModelIsCheckedWithoutMakingOllamaContactItsCloud(string model, string entry, string? problem)
    {
        _settings = _settings with { OllamaModel = model };
        var (check, requests) = await InspectAsync("ollama", path => Ollama(path, $$"""{"models":[{{entry}}]}""", "{}"));
        Assert.Equal((problem, problem is null), (check.Problem, check.Cloud));
        Assert.Equal("GET http://localhost:11434/api/tags", Assert.Single(requests));
        Assert.Equal(ChatModelDiscovery.NotInstalled, (await InspectAsync("ollama", path => Ollama(path, """{"models":[]}""", "{}"))).Check.Problem);
    }

    [Theory]
    [InlineData("lmstudio", """{"models":[{"key":"local-one","type":"llm"}]}""", null)]
    [InlineData("lmstudio", """{"models":[{"key":"base","type":"llm","loaded_instances":[{"id":"local-one"}]}]}""", null)]
    [InlineData("lmstudio", """{"models":[{"key":"local-one","type":"embedding"}]}""", ChatModelDiscovery.NotForChat)]
    [InlineData("lmstudio", """{"models":[{"key":"local-one"}]}""", ChatModelDiscovery.Unclear)]
    [InlineData("lmstudio", """{"models":[{"key":"another","type":"llm"}]}""", ChatModelDiscovery.NotInstalled)]
    [InlineData("custom", """{"data":[{"id":"custom-one","capabilities":{"completion_chat":true}}]}""", null)]
    [InlineData("custom", """{"models":[{"name":"custom-one","capabilities":["completion"]}],"data":[{"id":"custom-one"}]}""", null)]
    [InlineData("custom", """{"data":[{"id":"custom-one","capabilities":{"completion_chat":false}}]}""", ChatModelDiscovery.NotForChat)]
    [InlineData("custom", """{"data":[{"id":"custom-one"}]}""", ChatModelDiscovery.Unclear)]
    [InlineData("custom", """{"data":[]}""", ChatModelDiscovery.NotInstalled)]
    public async Task OtherServersAreAskedForTheirListAndNeverSentTheKey(string provider, string list, string? problem)
    {
        _settings = _settings with { CustomLlmEndpoint = "http://someone:PRIVATE@127.0.0.1:8080/v1/chat/completions?key=PRIVATE" };
        var (check, requests) = await InspectAsync(provider, _ => list);
        Assert.Equal(new ChatModelCheck(problem), check);
        Assert.Equal(provider == "custom" ? "GET http://127.0.0.1:8080/v1/models" : "GET http://localhost:1234/api/v1/models", Assert.Single(requests));
    }

    [Theory]
    [InlineData("ollama")]
    [InlineData("lmstudio")]
    [InlineData("custom")]
    public async Task AnotherMachineIsNeverContactedAndAPoorAnswerIsNoAnswer(string provider)
    {
        foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Redirect, HttpStatusCode.InternalServerError })
            Assert.Equal(ChatModelDiscovery.NoAnswer, (await InspectAsync(provider, _ => """{"models":[],"data":[]}""", status)).Check.Problem);
        Assert.Equal(ChatModelDiscovery.NoAnswer, (await InspectAsync(provider, _ => "{\"models\":\"" + new string('x', MeetingNativeToolTransport.MaximumResponseBytes) + "\"}")).Check.Problem);

        _settings = _settings with { OllamaEndpoint = "http://192.168.7.7:1", LmStudioEndpoint = "https://PRIVATE.example", CustomLlmEndpoint = "https://PRIVATE.example/v1/chat/completions" };
        var (check, requests) = await InspectAsync(provider, _ => "{}");
        Assert.Equal(ChatModelDiscovery.Remote, check.Problem);
        Assert.Empty(requests);
        _settings = _settings with { OllamaEndpoint = "PRIVATE", LmStudioEndpoint = "PRIVATE", CustomLlmEndpoint = "PRIVATE" };
        (check, requests) = await InspectAsync(provider, _ => "{}");
        Assert.Equal((ChatModelDiscovery.NoAnswer, 0), (check.Problem, requests.Count));
    }

    private sealed class Silent : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public async Task AServerThatDoesNotAnswerIsNotWaitedForAndStoppingStopsTheLook()
    {
        using var http = new HttpClient(new Silent());
        Assert.Equal(ChatModelDiscovery.NoAnswer, (await ChatModelDiscovery.InspectAsync(_settings, "ollama", http, TimeSpan.FromMilliseconds(20), default)).Problem);
        using var stop = new CancellationTokenSource();
        var running = ChatModelDiscovery.InspectAsync(_settings, "ollama", http, TimeSpan.FromMinutes(5), stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    // ── What is repeated of a call ──────────────────────────────────────────────────────────────

    private readonly MuesliPersistenceStore _persistence = MuesliPersistenceStore.OpenInMemory();

    public void Dispose() => _persistence.Dispose();

    private sealed class Provider(bool native, params (string Action, string Key, string? Value)[] calls) : IMeetingTextGenerator
    {
        private const string Final = """{"status":"conversation","markdown":"Done."}""";
        private int _next;
        public List<string> Prompts { get; } = [];
        public List<JsonArray> Items { get; } = [];
        public List<string> Notes { get; } = [];
        public int? ChatContextTokens { get; init; }
        string IMeetingTextGenerator.Provider => native ? "chatgpt" : "ollama";
        public string Model => "test";
        public bool SupportsNativeTools => native;

        private string? Next()
        {
            if (_next >= calls.Length) return null;
            var (action, key, value) = calls[_next++];
            var call = new JsonObject { ["action"] = action, ["key"] = key, ["value"] = value };
            if (!native) call["tool"] = ChatSettingsCall.Name;
            return call.ToJsonString();
        }

        public Task<string> GenerateAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken)
        {
            if (request.System.StartsWith("Write a short working note", StringComparison.Ordinal))
            {
                Notes.Add(request.User);
                return Task.FromResult("Looked at settings.");
            }
            Prompts.Add(request.System + request.User);
            return Task.FromResult(Next() ?? Final);
        }

        public Task<MeetingNativeToolResponse> GenerateNativeAsync(MeetingNativeToolRequest request, CancellationToken cancellationToken)
        {
            Items.Add((JsonArray)request.InputItems.DeepClone());
            if (!request.AllowTools || Next() is not { } arguments) return Task.FromResult(new MeetingNativeToolResponse([], [], Final));
            var id = $"call-{_next}";
            var output = new JsonObject { ["type"] = "function_call", ["name"] = ChatSettingsCall.Name, ["call_id"] = id, ["arguments"] = arguments };
            return Task.FromResult(new MeetingNativeToolResponse([output], [new MeetingNativeToolCall(id, ChatSettingsCall.Name, arguments)], ""));
        }
    }

    private async Task<List<string>> AskAsync(Provider provider, bool steerable = false)
    {
        var shown = new List<string>();
        var store = new MeetingChatStore(_persistence.Database);
        var engine = new MeetingChatEngine(store, new MeetingChatServices { Settings = Catalog().ExecuteAsync });
        var session = store.CreateSession(MeetingChatScopePolicy.Empty, "Chat", allowsRequestedMeetingDiscovery: true);
        var turn = store.BeginTurn(session.Id, "Change my settings", MeetingChatScopePolicy.Empty, "test", "test", Guid.NewGuid(), skillRecentMeetingScope: MeetingChatScope.All);
        await engine.AnswerAsync(turn, provider, isDraft: false, new MeetingChatProgress
        {
            ToolStarted = (title, detail, _) => shown.Add($"{title}: {detail}"), Phase = phase => Assert.DoesNotContain("PRIVATE", phase), ToolOutput = text => Assert.DoesNotContain("PRIVATE", text)
        }, steerable ? new ChatTurnControl(turn.AttemptId!.Value) : null);
        return shown;
    }

    /// <summary>A key, a person and a path, in every place a model can put them.</summary>
    private static readonly (string Action, string Key, string? Value)[] Sensitive =
    [
        ("list", "find " + Secret, null), ("list", "PRIVATE Lovelace", null), ("get", Secret, null), ("get", @"C:\PRIVATE\notes", null), ("set", "PRIVATE Lovelace", Secret), ("set", "user_name", "PRIVATE Lovelace"),
        ("set", "summary_ollama_model", Secret), ("set", "mute_meeting_detection_PRIVATE", "true"), ("get", "theme", null), ("list", "all", null)
    ];

    private static readonly string[] Safe =
    [
        "Find settings: settings search", "Find settings: settings search", "Inspect setting: unrecognized setting", "Inspect setting: unrecognized setting", "Change setting: unrecognized setting", "Change setting: user_name",
        "Change setting: summary_ollama_model", "Change setting: muted_meeting_apps", "Inspect setting: theme", "Find settings: settings search"
    ];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NothingAModelTypedIsShownOrRepeatedByTheApp(bool native)
    {
        var provider = new Provider(native, Sensitive) { ChatContextTokens = 131_072 };
        Assert.Equal(Safe, await AskAsync(provider));

        if (!native)
        {
            // Here the whole history is the app's own text.
            Assert.Equal(Sensitive.Length + 1, provider.Prompts.Count);
            Assert.All(provider.Prompts, prompt => Assert.DoesNotContain("PRIVATE", prompt));
            Assert.Contains("\"arguments\":\"settings search\"", provider.Prompts[^1]);
            Assert.Contains("\"arguments\":\"theme\"", provider.Prompts[^1]);
            return;
        }
        // A provider gets its own calls back, each with its result, but not what it searched for or wrote into them.
        Assert.Equal(Sensitive.Length + 1, provider.Items.Count);
        Assert.All(provider.Items, items => Assert.DoesNotContain("PRIVATE", items.ToJsonString()));
        var calls = provider.Items[^1].Where(item => MeetingNativeToolTransport.Str(item!["type"]) == "function_call").ToList();
        var repeated = calls.Select(call => JsonNode.Parse(Str(call!["arguments"]))!).ToList();
        const string withheld = ChatSettingsReplay.Withheld;
        Assert.Equal(Sensitive.Select(call => call.Action), repeated.Select(call => Str(call["action"])));
        Assert.Equal([withheld, withheld, withheld, withheld, withheld, "user_name", "summary_ollama_model", "muted_meeting_apps", "theme", "all"], repeated.Select(call => Str(call["key"])));
        Assert.Equal(Sensitive.Select(call => call.Value is null ? null : withheld), repeated.Select(call => call["value"]?.GetValue<string>()));
        Assert.Equal(calls.Select(call => Str(call!["call_id"])),
            provider.Items[^1].Where(item => MeetingNativeToolTransport.Str(item!["type"]) == "function_call_output").Select(item => Str(item!["call_id"])));
    }

    [Fact]
    public async Task AWorkingNoteAboutAProvidersOwnCallsDoesNotRepeatThem()
    {
        var provider = new Provider(true, [.. Sensitive, .. ChatSettingsCatalog.Ids.Take(2).Select(id => ("get", id, (string?)null))]) { ChatContextTokens = 16_384 };
        await AskAsync(provider, steerable: true);
        Assert.NotEmpty(provider.Notes);
        Assert.Contains(provider.Notes, note => note.Contains("muesli_settings Find settings: settings search", StringComparison.Ordinal));
        Assert.All(provider.Notes, note => Assert.DoesNotContain("PRIVATE", note));
    }

    [Theory]
    [InlineData("not json " + Secret)]
    [InlineData("""{"action":"list","key":"sk-PRIVATEKEY0123456789"}""")]
    [InlineData("""{"action":"list","key":"theme","value":null,"sk-PRIVATEKEY0123456789":1}""")]
    public void AMalformedCallIsNotQuoted(string arguments) => Assert.Equal("invalid request", ChatSettingsCall.Describe(arguments));
}
