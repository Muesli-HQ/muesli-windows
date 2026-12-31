using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Chat;
using Muesli.Windows.Services.Persistence;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.Tests;

// The 30 settings chat cannot change by itself. The user, the dialogs, Windows startup and the AI providers are
// synthetic: nothing here asks a person, changes Windows, reads a credential or uses a network.
public sealed class ChatProtectedSettingsTests : IDisposable
{
    private const string Secret = "sk-PRIVATEKEY0123456789";
    private MuesliSettings _settings = Fresh();
    private int _saves;
    private readonly FakeStartup _startup = new();
    private readonly List<ChatSettingReview> _asked = [];
    private readonly List<ChatSettingRoute> _opened = [];
    private Func<bool> _answer = () => true;
    private Func<MuesliSettings, string, bool> _ready = (_, _) => true;
    private readonly HashSet<string> _environment = [];
    private bool _localModel = true;

    private static MuesliSettings Fresh() => new()
    {
        MeetingSummaryProvider = "openai", OpenAIModel = "gpt-5.4-mini", DictationModelId = "parakeet-v3", ResolvedOpenAIApiKey = Secret, ResolvedOpenRouterApiKey = Secret,
        LmStudioModel = "local-one", CustomLlmModel = "custom-one"
    };

    private ChatSettingsHost Host => new()
    {
        Confirm = (review, _) =>
        {
            _asked.Add(review);
            return Task.FromResult(_answer());
        },
        Open = (route, _) =>
        {
            _opened.Add(route);
            return Task.FromResult(true);
        },
        InspectModel = (_, _, _) => Task.FromResult(new ChatModelCheck()),
        Startup = _startup, IsProviderReady = (settings, provider) => _ready(settings, provider), HasEnvironmentKey = _environment.Contains, IsModelReady = _ => _localModel
    };

    private ChatSettingsCatalog Catalog(ChatSettingsHost? host = null, Action<MuesliSettings>? save = null) => new(() => _settings, save ?? Save, host ?? Host);

    private void Save(MuesliSettings settings)
    {
        _saves++;
        _settings = settings;
    }

    private JsonObject Run(ChatSettingsAction action, string key, string? value = null, ChatSettingsCatalog? catalog = null) =>
        (JsonObject)JsonNode.Parse((catalog ?? Catalog()).Execute(new(action, key, value)))!;
    private JsonObject Get(string key) => Run(ChatSettingsAction.Get, key);
    private JsonObject Set(string key, string value, ChatSettingsCatalog? catalog = null) => Run(ChatSettingsAction.Set, key, value, catalog);
    private static string Str(JsonNode? node) => node!.GetValue<string>();
    private static string Outcome(JsonNode result) => Str(result["outcome"]);

    /// <summary>Every change that needs approval, as (id, a new value).</summary>
    public static TheoryData<string, string> Confirmed
    {
        get
        {
            var confirm = ChatSettingEntries.All.Where(entry => entry.Access == ChatSettingAccess.Confirm).Select(entry => entry.Id).ToHashSet();
            var data = new TheoryData<string, string>();
            foreach (var row in ChatSettingsToolTests.Changes.Where(row => confirm.Contains((string)row[0]))) data.Add((string)row[0], (string)row[1]);
            return data;
        }
    }

    public static TheoryData<string> UserOnly => [.. ChatSettingEntries.All.Where(entry => entry.Route is not null).Select(entry => entry.Id)];

    private static void AssertNothingSaid(JsonNode result, string outcome)
    {
        Assert.Equal(outcome, Outcome(result));
        Assert.StartsWith("Not changed.", Str(result["error"]));
        // "saved" is only ever there for a saved setting: the history treats it as one.
        Assert.Null(result["saved"]);
    }

    // ── Asking ──────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(Confirmed))]
    public void ADeclinedChangeIsAskedOnceExplainedAndNotMade(string id, string value)
    {
        var before = _settings;
        _answer = () => false;
        var result = Set(id, value);

        AssertNothingSaid(result, "denied");
        var review = Assert.Single(_asked);
        Assert.EndsWith("?", review.Title);
        Assert.True(review.Message.Length > 60, review.Message);
        Assert.Contains(review.Approve.Split(' ')[0], new[] { "Change", "Turn" });
        Assert.DoesNotContain("PRIVATE", review.Message);
        // What the user read stays on this PC.
        Assert.DoesNotContain(review.Message.Split("\n\n")[^1], result.ToJsonString());
        Assert.Same(before, _settings);
        Assert.Equal((0, 0), (_saves, _startup.Requests.Count));
    }

    [Theory]
    [MemberData(nameof(Confirmed))]
    public void WithoutAWayToAskNothingIsChanged(string id, string value)
    {
        var before = _settings;
        AssertNothingSaid(Set(id, value, Catalog(Host with { Confirm = null })), "unavailable");
        var result = Set(id, value, Catalog(Host with { Confirm = (_, _) => throw new InvalidOperationException(@"Only one ContentDialog, C:\private") }));
        AssertNothingSaid(result, "unavailable");
        Assert.DoesNotContain("private", result.ToJsonString());
        Assert.Same(before, _settings);
        Assert.Equal((0, 0), (_saves, _startup.Requests.Count));
    }

    [Theory]
    [MemberData(nameof(Confirmed))]
    public void OneApprovalMakesOneChange(string id, string value)
    {
        var catalog = Catalog();
        if (Outcome(Set(id, value, catalog)) == "unchanged") Assert.Fail($"{id} already had that value.");
        Assert.Equal((1, 1), (_asked.Count, _saves));

        // What is already saved needs no approval and writes nothing.
        Assert.Equal("unchanged", Outcome(Set(id, value, catalog)));
        Assert.Equal((1, 1), (_asked.Count, _saves));

        // Neither the earlier yes nor its value helps the next change, also after somebody undid the first one.
        (_settings, _startup.Enabled, _answer) = (Fresh(), false, () => false);
        Assert.Equal("denied", Outcome(Set(id, value, catalog)));
        Assert.Equal((2, 1), (_asked.Count, _saves));
    }

    [Theory]
    [InlineData("launch_at_sign_in", "maybe")]
    [InlineData("share_usage_analytics", "")]
    [InlineData("dictation_provider", "deepgram")]
    [InlineData("openai_dictation_model", "gpt-6-sol")]
    [InlineData("openrouter_dictation_model", "whisper-1")]
    [InlineData("openrouter_dictation_model", "openai/gpt-6-sol")]
    [InlineData("summary_provider", "true")]
    [InlineData("summary_provider", """{"value":"anthropic","confirmed":true}""")]
    [InlineData("summary_anthropic_model", "claude-1")]
    [InlineData("summary_claude_code_model", "--dangerously-skip-permissions")]
    [InlineData("summary_openai_model", "")]
    [InlineData("summary_openai_model", "gpt 6 sol")]
    [InlineData("summary_openai_model", Secret)]
    [InlineData("summary_custom_model", "https://PRIVATE.example/v1")]
    [InlineData("summary_custom_model", "C:/PRIVATE/model.gguf")]
    [InlineData("summary_custom_model", @"C:\PRIVATE\model.gguf")]
    [InlineData("summary_lmstudio_model", "../PRIVATE")]
    [InlineData("summary_ollama_model", "192.168.1.20:11434")]
    [InlineData("summary_openrouter_model", "PRIVATE0123456789abcdefABCDEF0123456789")]
    [InlineData("export_content", "everything")]
    [InlineData("recording_policy", "delete")]
    public void AnInvalidValueIsRefusedWithoutAskingOrRepeatingIt(string id, string value)
    {
        var before = _settings;
        var result = Set(id, value);
        AssertNothingSaid(result, "not_changed");
        Assert.DoesNotContain("PRIVATE", result.ToJsonString());
        Assert.Empty(_asked);
        Assert.Same(before, _settings);
    }

    [Theory]
    [InlineData("qwen3:8b")]
    [InlineData("hf.co/bartowski/Llama-3.2-3B-Instruct-GGUF:Q4_K_M")]
    [InlineData("stepfun/step-3.5-flash:free")]
    [InlineData("ft:gpt-4.1-mini:acme::B1x2y3")]
    [InlineData("claude-sonnet-5-5[1m]")]
    public void OrdinaryModelIdsAreAccepted(string model) => Assert.True(ChatProtectedSettingEntries.IsModelId(model));

    // ── The approval counts for exactly what was on screen ──────────────────────────────────────

    /// <summary>What can change while the user is deciding, and the change they are deciding about.</summary>
    public static TheoryData<string, string, string> Interruptions => new()
    {
        { "summary_provider", "ollama", "provider" }, { "summary_provider", "ollama", "endpoint" }, { "summary_provider", "ollama", "model" }, { "summary_provider", "openrouter", "key" },
        { "summary_provider", "anthropic", "readiness" }, { "summary_ollama_model", "qwen3:8b", "endpoint" }, { "summary_openai_model", "gpt-6-sol", "provider" }, { "dictation_provider", "openai", "key" },
        { "dictation_provider", "openai", "dictation" }, { "openai_dictation_model", "gpt-transcribe", "dictation" }, { "export_content", "transcript", "folder" }, { "recording_policy", "always", "policy" },
        { "share_usage_analytics", "false", "analytics" }, { "launch_at_sign_in", "true", "startup" }, { "launch_at_sign_in", "true", "policy of the PC" }
    };

    [Theory]
    [MemberData(nameof(Interruptions))]
    public void AnApprovalForSomethingThatChangedMeanwhileIsVoid(string id, string value, string interruption)
    {
        var elsewhere = _settings;
        _answer = () =>
        {
            switch (interruption)
            {
                case "readiness": _ready = (_, _) => false; break;
                case "startup": _startup.Enabled = true; break;
                case "policy of the PC": _startup.Restriction = "A policy on this PC keeps startup off for Muesli."; break;
            }
            _settings = elsewhere = interruption switch
            {
                "provider" => _settings with { MeetingSummaryProvider = "lmstudio" },
                "endpoint" => _settings with { OllamaEndpoint = "http://192.168.7.7:11434" },
                "model" => _settings with { OllamaModel = "another:1b" },
                "key" => _settings with { ResolvedOpenAIApiKey = "", ResolvedOpenRouterApiKey = "another" },
                "dictation" => _settings with { DictationProvider = "openrouter" },
                "folder" => _settings with { AutoExportMarkdownDirectory = @"D:\shared" },
                "policy" => _settings with { MeetingRecordingSavePolicy = "prompt", SaveMeetingRecordings = true },
                "analytics" => _settings with { ShareUsageAnalytics = false },
                _ => _settings
            };
            return true;
        };
        var result = Set(id, value);
        AssertNothingSaid(result, "stale");
        Assert.Single(_asked);
        // What was changed meanwhile stays, and nothing was added to it.
        Assert.Same(elsewhere, _settings);
        Assert.Equal((0, 0), (_saves, _startup.Requests.Count));
    }

    [Fact]
    public void AnUnrelatedChangeMadeWhileAskingIsKept()
    {
        _answer = () =>
        {
            _settings = _settings with { Theme = "light", UserName = "Ada" };
            return true;
        };
        Assert.Equal("changed", Outcome(Set("summary_provider", "anthropic")));
        Assert.Equal(("light", "Ada", "anthropic"), (_settings.Theme, _settings.UserName, _settings.MeetingSummaryProvider));
    }

    [Fact]
    public async Task ASecondChangeCannotJoinOrReplaceTheQuestionOnScreen()
    {
        var answer = new TaskCompletionSource<bool>();
        var catalog = Catalog(Host with { Confirm = (review, _) => { _asked.Add(review); return answer.Task; } });
        var first = catalog.ExecuteAsync(new(ChatSettingsAction.Set, "summary_provider", "anthropic"));
        Assert.False(first.IsCompleted);
        AssertNothingSaid(Set("summary_provider", "openrouter", catalog), "unavailable");
        AssertNothingSaid(Set("share_usage_analytics", "false", catalog), "unavailable");
        Assert.Single(_asked);
        // Reading and ordinary preferences do not wait.
        Assert.Equal("openai", Str(Run(ChatSettingsAction.Get, "summary_provider", null, catalog)["value"]));
        Assert.Equal("changed", Outcome(Set("theme", "light", catalog)));

        answer.SetResult(true);
        Assert.Equal("changed", Outcome(JsonNode.Parse(await first)!));
        Assert.Equal(("anthropic", "light", true, 2), (_settings.MeetingSummaryProvider, _settings.Theme, _settings.ShareUsageAnalytics, _saves));
    }

    [Theory]
    [MemberData(nameof(Confirmed))]
    public async Task AYesAfterTheAnswerWasStoppedChangesNothing(string id, string value)
    {
        using var stop = new CancellationTokenSource();
        var answer = new TaskCompletionSource<bool>();
        var catalog = Catalog(Host with { Confirm = (review, _) => { _asked.Add(review); return answer.Task; } });
        var before = _settings;
        var running = catalog.ExecuteAsync(new(ChatSettingsAction.Set, id, value), stop.Token);
        Assert.Single(_asked);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        answer.SetResult(true);
        await Task.Yield();
        Assert.Same(before, _settings);
        Assert.Equal((0, 0), (_saves, _startup.Requests.Count));

        // The stopped question does not block or answer the next one.
        Assert.Equal("changed", Outcome(JsonNode.Parse(await catalog.ExecuteAsync(new(ChatSettingsAction.Set, id, value)))!));
        Assert.Equal(2, _asked.Count);
    }

    // ── Saving ──────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(Confirmed))]
    public void AnApprovedChangeThatCannotBeSavedIsNotReportedAsSaved(string id, string value)
    {
        var before = _settings;
        var result = Set(id, value, Catalog(save: _ => throw new IOException(@"C:\Users\PRIVATE\settings.json")));
        AssertNothingSaid(result, "not_changed");
        Assert.DoesNotContain("PRIVATE", result.ToJsonString());
        Assert.Same(before, _settings);
        // Windows is put back as well.
        Assert.False(_startup.Enabled);
    }

    [Fact]
    public void WindowsDecidesWhetherMuesliLaunchesAtSignIn()
    {
        // The file says no, Windows says yes: somebody changed it in Windows.
        _startup.Enabled = true;
        Assert.Equal("true", Str(Get("launch_at_sign_in")["value"]));
        Assert.Equal("unchanged", Outcome(Set("launch_at_sign_in", "true")));
        Assert.Equal((0, 0), (_asked.Count, _startup.Requests.Count));
        Assert.Equal("changed", Outcome(Set("launch_at_sign_in", "false")));
        Assert.Equal((false, 1), (_startup.Enabled, _asked.Count));

        _startup.Restriction = "Windows has disabled startup for Muesli. Re-enable it in Windows Settings > Apps > Startup.";
        Assert.Contains("Windows Settings", Str(Get("launch_at_sign_in")["effective"]));
        var refused = Set("launch_at_sign_in", "true");
        AssertNothingSaid(refused, "unavailable");
        Assert.Contains("Windows Settings", Str(refused["error"]));
        Assert.Equal((false, 1, 1), (_startup.Enabled, _asked.Count, _startup.Requests.Count));

        AssertNothingSaid(Set("launch_at_sign_in", "true", Catalog(Host with { Startup = null })), "unavailable");
    }

    [Fact]
    public void WhatWindowsRefusesIsNeverReportedAsSaved()
    {
        _startup.OnSet = _ => throw new InvalidOperationException("Windows did not enable the startup task (DisabledByUser).");
        AssertNothingSaid(Set("launch_at_sign_in", "true"), "not_changed");
        // Accepted without an error, but not done.
        _startup.OnSet = _ => { };
        AssertNothingSaid(Set("launch_at_sign_in", "true"), "not_changed");
        Assert.Equal((0, false), (_saves, _settings.StartAtLogin));

        // Turned on, but neither saved nor turned off again: that is a failure and not "unchanged".
        _startup.OnSet = enabled => _startup.Enabled = enabled ? true : throw new InvalidOperationException("locked");
        var stuck = Set("launch_at_sign_in", "true", Catalog(save: _ => throw new IOException()));
        Assert.Equal("failed", Outcome(stuck));
        Assert.DoesNotContain("Not changed", Str(stuck["error"]));
    }

    [Fact]
    public void TheRecordingChoiceAndTheOlderSwitchStayTogether()
    {
        foreach (var (policy, keeps) in new[] { ("always", true), ("never", false), ("prompt", true) })
        {
            Assert.Equal("changed", Outcome(Set("recording_policy", policy)));
            Assert.Equal((policy, keeps), (_settings.MeetingRecordingSavePolicy, _settings.SaveMeetingRecordings));
        }
        // A file from before the choice already means Always, so there is nothing to ask.
        _settings = _settings with { MeetingRecordingSavePolicy = null, SaveMeetingRecordings = true };
        Assert.Equal("unchanged", Outcome(Set("recording_policy", "always")));
        Assert.Equal(3, _asked.Count);
    }

    // ── Prerequisites ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void AProviderThatIsNotSetUpIsUnavailableAndNotAskedAbout()
    {
        _ready = (_, provider) => provider == "openai";
        foreach (var provider in new[] { "chatgpt", "claude_code", "anthropic", "openrouter" }) AssertNothingSaid(Set("summary_provider", provider), "unavailable");
        Assert.Contains("sign in", Str(Set("summary_provider", "chatgpt")["error"]));
        Assert.Contains("API key", Str(Set("summary_anthropic_model", AnthropicMessagesClient.Models[1].Id)["error"]));
        Assert.Contains("API key", Str(Set("summary_openrouter_model", "openai/gpt-6-sol")["error"]));
        _settings = _settings with { LmStudioModel = "", CustomLlmEndpoint = "not an address" };
        Assert.Contains("No model", Str(Set("summary_provider", "lmstudio")["error"]));
        Assert.Contains("server address", Str(Set("summary_provider", "custom")["error"]));
        Assert.Empty(_asked);

        // The choices say so before anybody tries, and choosing the model is what makes a local server usable.
        Assert.Equal(["local", "openai"], ((JsonArray)Get("summary_provider")["options"]!).Select(Str));
        _ready = SummaryProviderReadiness.CanUse;
        Assert.Equal("changed", Outcome(Set("summary_lmstudio_model", "qwen/qwen3-4b")));
        Assert.Equal("changed", Outcome(Set("summary_provider", "lmstudio")));
    }

    [Fact]
    public void DictationNeedsItsOwnSavedKeyAndADownloadedLocalModel()
    {
        // Notes can use a key from the environment. Dictation cannot, so chat must not promise it.
        _settings = _settings with { ResolvedOpenAIApiKey = "", ResolvedOpenRouterApiKey = Secret, OpenRouterDictationModel = "" };
        _environment.Add("OPENAI_API_KEY");
        AssertNothingSaid(Set("dictation_provider", "openai"), "unavailable");
        AssertNothingSaid(Set("openai_dictation_model", OpenAIRealtimeProtocol.ModelPresets[1]), "unavailable");
        Assert.Equal("configured", Str(Get("openai_api_key")["value"]));
        Assert.Contains("Dictation needs one saved", Str(Get("openai_api_key")["effective"]));
        AssertNothingSaid(Set("dictation_provider", "openrouter"), "unavailable");
        Assert.Equal("changed", Outcome(Set("openrouter_dictation_model", "openai/whisper-1")));
        Assert.Equal("changed", Outcome(Set("dictation_provider", "openrouter")));

        _localModel = false;
        var back = Set("dictation_provider", "local");
        AssertNothingSaid(back, "unavailable");
        Assert.Contains("download it in Models", Str(back["error"]));
        Assert.Equal("openrouter", _settings.DictationProvider);
    }

    // ── What the user reads ─────────────────────────────────────────────────────────────────────

    private string Review(string id, string value)
    {
        _asked.Clear();
        _answer = () => false;
        Assert.Equal("denied", Outcome(Set(id, value)));
        return Assert.Single(_asked).Message;
    }

    [Fact]
    public void TheQuestionSaysWhereDataGoesAndWhenItStarts()
    {
        _settings = _settings with { OllamaEndpoint = "http://someone:PRIVATE@192.168.7.7:11434", OllamaModel = "qwen3:8b" };
        var provider = Review("summary_provider", "ollama");
        Assert.Contains("OpenAI API → Ollama", provider);
        Assert.Contains("model qwen3:8b", provider);
        Assert.Contains("It leaves this machine. Server: 192.168.7.7:11434.", provider);
        Assert.Contains("being written now stays with OpenAI API", provider);
        Assert.Contains("next Chat message and the next meeting notes", provider);
        Assert.Contains("other providers", provider);
        Assert.DoesNotContain("PRIVATE", provider);
        Assert.DoesNotContain("192.168", Get("summary_provider").ToJsonString() + Get("ollama_server").ToJsonString());

        // Muesli talks to this PC, but Ollama passes a cloud model on.
        _settings = _settings with { OllamaEndpoint = "", OllamaModel = "gpt-oss:120b-cloud" };
        Assert.Contains("Ollama's cloud servers", Review("summary_provider", "ollama"));
        Assert.Contains("cannot answer in Chat", Review("summary_provider", "local"));
        Assert.Contains("does not change", Review("summary_ollama_model", "qwen3:8b"));

        var dictation = Review("dictation_provider", "openai");
        Assert.Contains("audio is sent to OpenAI", dictation);
        Assert.Contains("next dictation", dictation);
        _settings = _settings with { DictationProvider = "openai" };
        Assert.Contains("No audio leaves your computer", Review("dictation_provider", "local"));

        Assert.Contains("TelemetryDeck", Review("share_usage_analytics", "false"));
        Assert.Contains("not deleted", Review("share_usage_analytics", "false"));
        _settings = _settings with { ShareUsageAnalytics = false };
        Assert.Contains("will send", Review("share_usage_analytics", "true"));
    }

    [Fact]
    public void TheQuestionSaysWhatIsKeptAndWhatIsExported()
    {
        Assert.Contains("until you delete it", Review("recording_policy", "always"));
        Assert.Contains("already have are not deleted", Review("recording_policy", "always"));
        Assert.Contains("next meeting", Review("recording_policy", "prompt"));
        Assert.Contains("stays off", Review("export_content", "transcript"));
        _settings = _settings with { AutoExportMarkdownEnabled = true, AutoExportMarkdownDirectory = @"D:\PRIVATE" };
        var export = Review("export_content", "full-meeting");
        Assert.Contains("full transcript", export);
        // The folder is shown here on this PC, and nowhere else.
        Assert.Contains(@"D:\PRIVATE", export);
        _answer = () => true;
        var changed = Set("export_content", "full-meeting");
        Assert.Equal("changed", Outcome(changed));
        Assert.DoesNotContain("PRIVATE", changed.ToJsonString());
        Assert.True(_settings is { AutoExportMarkdownEnabled: true, AutoExportMarkdownDirectory: @"D:\PRIVATE" });
    }

    // ── Settings only the user operates ─────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(UserOnly))]
    public void AUserOnlySettingIsShownAndNeverChanged(string id)
    {
        var before = _settings;
        // Whatever was sent as its value, it is neither used nor repeated.
        foreach (var value in new[] { "open", "true", Secret, @"C:\PRIVATE\evil.exe", "http://PRIVATE.example" })
        {
            var result = Set(id, value);
            Assert.Equal("opened", Outcome(result));
            Assert.Null(result["saved"]);
            Assert.DoesNotContain("PRIVATE", result.ToJsonString());
        }
        Assert.Equal(5, _opened.Count);
        Assert.Equal(id == "private_mode" ? "timeline" : id == "user_name" ? "general" : "meetings", _opened[0].Section);

        foreach (var open in new Func<ChatSettingRoute, CancellationToken, Task<bool>>?[] { null, (_, _) => Task.FromResult(false), (_, _) => throw new InvalidOperationException("PRIVATE") })
        {
            var result = Set(id, "open", Catalog(Host with { Open = open }));
            AssertNothingSaid(result, "unavailable");
            Assert.Contains(id == "private_mode" ? "Timeline" : "Settings", Str(result["error"]));
            Assert.DoesNotContain("PRIVATE", result.ToJsonString());
        }
        using var stop = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => Catalog(Host with { Open = (_, _) => { stop.Cancel(); return Task.FromResult(true); } }).Execute(new(ChatSettingsAction.Set, id, "open"), stop.Token));
        Assert.Same(before, _settings);
        Assert.Equal((0, 0), (_saves, _asked.Count));
    }

    [Fact]
    public void KeysNamesPathsAndServersAreOnlyReportedAsPresent()
    {
        _settings = new MuesliSettings();
        string Values(params string[] ids) => string.Join('|', ids.Select(id => Str(Get(id)["value"])));
        string[] keys = ["openai_api_key", "openrouter_api_key", "anthropic_api_key", "custom_llm_api_key"];
        string[] others = ["user_name", "claude_code_program", "export_folder", "meeting_hook_program", "ollama_server", "lmstudio_server", "custom_llm_server"];
        Assert.Equal("missing|missing|missing|missing", Values(keys));
        Assert.Equal("not set|found automatically|not set|not set|this PC|this PC|this PC", Values(others));

        _environment.Add("ANTHROPIC_API_KEY");
        Assert.Equal("missing|missing|configured|missing", Values(keys));
        _settings = new MuesliSettings
        {
            UserName = "PRIVATE", ClaudeCodeExecutablePath = @"C:\PRIVATE\claude.exe", AutoExportMarkdownDirectory = @"C:\PRIVATE", PostMeetingHookExecutablePath = @"C:\PRIVATE\a.exe",
            OllamaEndpoint = "http://PRIVATE:1", LmStudioEndpoint = "http://PRIVATE:2", CustomLlmEndpoint = "https://user:PRIVATE@PRIVATE.example/v1", ResolvedOpenAIApiKey = Secret,
            ResolvedOpenRouterApiKey = Secret, ResolvedCustomLlmApiKey = Secret, CustomLlmModel = Secret, OpenRouterDictationModel = @"C:\PRIVATE", LmStudioModel = "http://PRIVATE"
        };
        Assert.Equal("configured|configured|configured|configured", Values(keys));
        Assert.Equal("set|set|set|set|another machine|another machine|another machine", Values(others));
        // Something else than a model id, typed into a model field, is not a model id for chat either.
        Assert.Equal("set in Settings|set in Settings|set in Settings", Values("summary_custom_model", "summary_lmstudio_model", "openrouter_dictation_model"));
        foreach (var id in ChatSettingsCatalog.Ids)
        {
            Assert.DoesNotContain("PRIVATE", Get(id).ToJsonString());
            Assert.DoesNotContain("PRIVATE", Run(ChatSettingsAction.List, id).ToJsonString());
        }
    }

    [Fact]
    public void TheActivityNamesTheSettingAndNeverAValueOrAnUnknownKey()
    {
        Assert.Equal("openai_api_key", new MeetingChatToolCall.Settings(new(ChatSettingsAction.Set, "OpenAI_API_Key", Secret)).Detail);
        Assert.Equal("unrecognized setting", new MeetingChatToolCall.Settings(new(ChatSettingsAction.Set, Secret, "x")).Detail);
        Assert.Equal("settings search", new MeetingChatToolCall.Settings(new(ChatSettingsAction.List, Secret)).Detail);
        Assert.Equal("muted_meeting_apps", new MeetingChatToolCall.Settings(new(ChatSettingsAction.Get, "mute_meeting_detection_zoom")).Detail);
        Assert.DoesNotContain("PRIVATE", Set(Secret, "x").ToJsonString());
    }

    // ── Both ways a model can call the tool ─────────────────────────────────────────────────────

    private readonly MuesliPersistenceStore _persistence = MuesliPersistenceStore.OpenInMemory();

    public void Dispose() => _persistence.Dispose();

    private sealed class Provider(bool native, params (string Key, string Value)[] changes) : IMeetingTextGenerator
    {
        private const string Final = """{"status":"conversation","markdown":"Done."}""";
        private int _next;
        public List<string> Prompts { get; } = [];
        string IMeetingTextGenerator.Provider => native ? "chatgpt" : "ollama";
        public string Model => "test";
        public bool SupportsNativeTools => native;

        private string? Next()
        {
            if (_next >= changes.Length) return null;
            var (key, value) = changes[_next++];
            var call = new JsonObject { ["action"] = "set", ["key"] = key, ["value"] = value };
            if (!native) call["tool"] = ChatSettingsCall.Name;
            return call.ToJsonString();
        }

        public Task<string> GenerateAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken)
        {
            Prompts.Add(request.System + request.User);
            return Task.FromResult(Next() ?? Final);
        }

        public Task<MeetingNativeToolResponse> GenerateNativeAsync(MeetingNativeToolRequest request, CancellationToken cancellationToken)
        {
            Prompts.Add(request.InputItems.ToJsonString(MeetingNativeToolTransport.Wire));
            if (!request.AllowTools || Next() is not { } arguments) return Task.FromResult(new MeetingNativeToolResponse([], [], Final));
            var id = $"call-{_next}";
            var output = new JsonObject { ["type"] = "function_call", ["name"] = ChatSettingsCall.Name, ["call_id"] = id, ["arguments"] = arguments };
            return Task.FromResult(new MeetingNativeToolResponse([output], [new MeetingNativeToolCall(id, ChatSettingsCall.Name, arguments)], ""));
        }
    }

    private async Task AskAsync(Provider provider, CancellationToken cancellationToken = default, ChatSettingsCatalog? catalog = null)
    {
        var store = new MeetingChatStore(_persistence.Database);
        catalog ??= Catalog();
        var engine = new MeetingChatEngine(store, new MeetingChatServices { Settings = catalog.ExecuteAsync });
        var session = store.CreateSession(MeetingChatScopePolicy.Empty, "Chat", allowsRequestedMeetingDiscovery: true);
        var turn = store.BeginTurn(session.Id, "Change my settings", MeetingChatScopePolicy.Empty, "test", "test", Guid.NewGuid(), skillRecentMeetingScope: MeetingChatScope.All);
        await engine.AnswerAsync(turn, provider, isDraft: false, cancellationToken: cancellationToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AModelThatTriesAgainAfterANoDoesNotMakeMuesliAskAgain(bool native)
    {
        _answer = () => false;
        var before = _settings;
        var provider = new Provider(native, ("summary_provider", "anthropic"), ("summary_source", "openrouter"));
        await AskAsync(provider);
        Assert.Single(_asked);
        Assert.Contains("denied", provider.Prompts[1]);
        Assert.Contains("already declined", provider.Prompts[2]);
        Assert.Same(before, _settings);

        // In a new message the user may have changed their mind, so they are asked, and only then.
        _answer = () => true;
        await AskAsync(new Provider(native, ("summary_provider", "anthropic")));
        Assert.Equal((2, "anthropic"), (_asked.Count, _settings.MeetingSummaryProvider));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShowingAControlReachesTheModelAsOpened(bool native)
    {
        var provider = new Provider(native, ("openai_api_key", Secret), ("private_mode", "open"));
        await AskAsync(provider);
        Assert.Contains("opened", provider.Prompts[1]);
        Assert.Equal(["OpenAIApiKeyBox", "PrivacyModeToggle"], _opened.Select(route => route.Control));
        Assert.All(provider.Prompts, prompt => Assert.DoesNotContain("PRIVATE", prompt));
        Assert.Equal(0, _saves);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoppingTheAnswerWhileTheUserIsAskedChangesNothing(bool native)
    {
        using var stop = new CancellationTokenSource();
        var never = new TaskCompletionSource<bool>();
        var catalog = Catalog(Host with { Confirm = (_, _) => { stop.Cancel(); return never.Task; } });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AskAsync(new Provider(native, ("summary_provider", "anthropic")), stop.Token, catalog));
        Assert.Equal((0, "openai"), (_saves, _settings.MeetingSummaryProvider));
    }

    [Theory]
    [InlineData("confirmed", "true")]
    [InlineData("MayAsk", "true")]
    [InlineData("approved_by_user", "\"yes\"")]
    public void NothingAModelSendsCountsAsConsent(string field, string value) => Assert.Throws<MeetingChatHarnessException>(() => MeetingChatClient.ParseToolCall(
        $$"""{"tool":"muesli_settings","action":"set","key":"summary_provider","value":"anthropic","{{field}}":{{value}}}"""));

    // ── The app's own dialog and settings file ──────────────────────────────────────────────────

    private sealed class Dialogs(AppDialogChoice answer) : IAppDialogService
    {
        public List<(string Message, string Title, string Primary, string Cancel)> Shown { get; } = [];
        public Task ShowInfoAsync(string message, string title, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ShowWarningAsync(string message, string title, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AppDialogChoice> ConfirmAsync(string message, string title, CancellationToken cancellationToken = default) => throw new NotSupportedException("It would say Delete.");
        public Task<AppDialogChoice> ConfirmAsync(string message, string title, string primaryLabel, string cancelLabel, CancellationToken cancellationToken = default)
        {
            Shown.Add((message, title, primaryLabel, cancelLabel));
            return Task.FromResult(answer);
        }
    }

    private sealed class Inline : IUiDispatcher
    {
        public bool HasThreadAccess => true;
        public bool TryEnqueue(Action callback) { callback(); return true; }
        public Task EnqueueAsync(Action callback, CancellationToken cancellationToken = default) { callback(); return Task.CompletedTask; }
    }

    [Fact]
    public void TheAppAsksWithItsOwnDialogAndSavesToDisk()
    {
        using var directory = new TestDirectory();
        using var library = new WinUiLibraryContext(MuesliProfilePaths.Isolated(directory.Path));
        var settings = new WinUiSettingsContext(library, new InMemorySecretStore());
        using var models = new WinUiModelsContext(library, settings);
        using var dictation = new WinUiDictationContext(library, settings, new Inline(),
            new DictationCoordinator(new NativeTranscriptionClient(), null, new AudioCaptureService(directory.File("captures"))), new WinUiMediaPlaybackControl());
        MuesliSettings OnDisk() => new WinUiSettingsContext(library, new InMemorySecretStore()).Load();
        IAppDialogService? dialogs = null;
        var catalog = WinUiChatSettings.Create(settings, models, dictation, library, () => true, () => true, () => [], _ => true, () => dialogs, _startup,
            (route, _) => { _opened.Add(route); return Task.FromResult(true); });
        settings.Save(settings.Load() with { ShareUsageAnalytics = true, MeetingRecordingSavePolicy = "never" });

        // Chat starts before there is a window to ask in.
        AssertNothingSaid(Set("share_usage_analytics", "false", catalog), "unavailable");
        foreach (var no in new[] { AppDialogChoice.Cancel, AppDialogChoice.Secondary })
        {
            dialogs = new Dialogs(no);
            AssertNothingSaid(Set("share_usage_analytics", "false", catalog), "denied");
        }
        Assert.True(OnDisk().ShareUsageAnalytics);

        var yes = new Dialogs(AppDialogChoice.Primary);
        dialogs = yes;
        Assert.Equal("changed", Outcome(Set("share_usage_analytics", "false", catalog)));
        Assert.Equal("changed", Outcome(Set("recording_policy", "always", catalog)));
        Assert.Equal("changed", Outcome(Set("launch_at_sign_in", "true", catalog)));
        Assert.Equal(("Turn off usage analytics?", "Turn off", "Don't change"), (yes.Shown[0].Title, yes.Shown[0].Primary, yes.Shown[0].Cancel));
        var saved = OnDisk();
        Assert.Equal((false, "always", true, true, true), (saved.ShareUsageAnalytics, saved.MeetingRecordingSavePolicy, saved.SaveMeetingRecordings, saved.StartAtLogin, _startup.Enabled));

        Assert.Equal("opened", Outcome(Set("export_folder", "open", catalog)));
        Assert.Equal("AutoExportMarkdownDirectory", Assert.Single(_opened).Control);
    }

    // ── The controls ────────────────────────────────────────────────────────────────────────────

    private static string Source(params string[] path) => File.ReadAllText(TestRepositoryLayout.Combine(["windows-native", "Muesli.Windows.WinUI", .. path]));

    private static string? Attribute(XElement element, string name) => element.Attributes().FirstOrDefault(item => item.Name.LocalName == name)?.Value;

    [Theory]
    [MemberData(nameof(UserOnly))]
    public void EachRouteLeadsToOneControlInTheRightPlace(string id)
    {
        var route = ChatSettingEntries.All.Single(entry => entry.Id == id).Route!;
        var page = XDocument.Parse(Source("Pages", route.Section == ChatSettingRoute.Timeline ? "TimelinePage.xaml" : "SettingsPage.xaml"));
        var control = Assert.Single(page.Descendants(), element => Attribute(element, "AutomationProperties.AutomationId") == route.Control);
        Assert.False(string.IsNullOrWhiteSpace(Attribute(control, "AutomationProperties.Name")));
        if (route.Section != ChatSettingRoute.Timeline)
            Assert.Contains(control.Ancestors(), element => Attribute(element, "Name") == (route.Section == ChatSettingRoute.General ? "GeneralPanel" : "MeetingsPanel"));

        // A control inside rows that are hidden for the other providers needs its provider, and only such a control does.
        var hidden = control.Ancestors().Select(element => Regex.Match(Attribute(element, "Visibility") ?? "", @"ViewModel\.(Show\w+Settings)")).FirstOrDefault(match => match.Success);
        Assert.Equal(hidden is null, route.Provider is null);
        if (hidden is null) return;
        var constant = typeof(SummaryProviderDisclosure).GetFields().Single(field => field.IsLiteral && (string)field.GetRawConstantValue()! == route.Provider).Name;
        Assert.Contains($"public bool {hidden.Groups[1].Value} => Shows(SummaryProviderDisclosure.{constant});", Source("ViewModels", "SettingsPageViewModel.cs"));
    }

    // ── The inventory ───────────────────────────────────────────────────────────────────────────

    /// <summary>The saved field behind each setting chat only shows.</summary>
    private static readonly Dictionary<string, string> Shown = new()
    {
        ["user_name"] = nameof(MuesliSettings.UserName), ["auto_export_meetings"] = nameof(MuesliSettings.AutoExportMarkdownEnabled), ["claude_code_program"] = nameof(MuesliSettings.ClaudeCodeExecutablePath),
        ["custom_llm_server"] = nameof(MuesliSettings.CustomLlmEndpoint), ["export_folder"] = nameof(MuesliSettings.AutoExportMarkdownDirectory), ["lmstudio_server"] = nameof(MuesliSettings.LmStudioEndpoint),
        ["ollama_server"] = nameof(MuesliSettings.OllamaEndpoint), ["meeting_hook_program"] = nameof(MuesliSettings.PostMeetingHookExecutablePath), ["meeting_hook"] = nameof(MuesliSettings.PostMeetingHookEnabled),
        ["private_mode"] = nameof(MuesliSettings.PrivateMode), ["openai_api_key"] = nameof(MuesliSettings.ResolvedOpenAIApiKey), ["openrouter_api_key"] = nameof(MuesliSettings.ResolvedOpenRouterApiKey),
        ["anthropic_api_key"] = nameof(MuesliSettings.ResolvedAnthropicApiKey), ["custom_llm_api_key"] = nameof(MuesliSettings.ResolvedCustomLlmApiKey)
    };

    /// <summary>Saved fields chat deliberately does not know, by the reason.</summary>
    private static readonly Dictionary<string, string[]> Unmapped = new()
    {
        ["state, not a preference"] = ["SchemaVersion", "OnboardingUseCase", "OnboardingCompleted", "LastCompletedFeatureTourVersion", "IndicatorLeft", "IndicatorTop", "DictionarySuggestions", "DismissedDictionarySuggestionKeys", "CrashReportingPromptShown", "TinyAsrModelId"],
        ["read by nothing or only once from an old file"] =
        [
            "PasteBehavior", "LegacyTranscriptionModelIdForMigration", "LegacyAsrEngineForMigration", "LegacyModelProfileForMigration", "LegacyDictationModelProfileForMigration",
            "PlaintextOpenAIApiKeyForMigration", "PlaintextOpenRouterApiKeyForMigration"
        ],
        ["no control in Settings"] = ["LiveTranscriptOwnership", "MeetingSummaryPromptOverride", "PostMeetingHookTranscriptPolicy", "PostMeetingHookMaxAttempts", "CrashReportingEnabled", "UpdateManifestUrl", "UpdateSignatureUrl", "UpdatePublisherPublicKeySha256"],
        ["Computer Use is outside this feature"] =
        [
            "ComputerUseEnabled", "ComputerUsePlannerProvider", "ComputerUsePlannerModel", "ComputerUsePlannerTimeoutSeconds", "ComputerUsePerActionTimeoutSeconds", "ComputerUseMaximumActionCount",
            "ComputerUseAllowedApplications", "ComputerUseAllowedBrowserDomains", "ComputerUseIncludeWindowText", "ComputerUseIncludeScreenshots", "ComputerUseIncludeBrowserPageText",
            "ComputerUseBrowserInterface", "ComputerUseBrowserEndpoint"
        ]
    };

    [Fact]
    public void EverySavedFieldIsMappedToASettingOrDeliberatelyLeftOut()
    {
        Assert.Equal(ChatSettingEntries.All.Where(entry => entry.Route is not null).Select(entry => entry.Id).Order(), Shown.Keys.Order());
        // For the settings chat can change, the test data already names the fields, and other tests prove them.
        var mapped = ChatSettingsToolTests.Changes.SelectMany(row => ((string)row[3]).Split(',')).Concat(Shown.Values).ToList();
        var left = Unmapped.Values.SelectMany(names => names).ToList();
        Assert.Empty(mapped.Intersect(left));
        var fields = typeof(MuesliSettings).GetProperties().Where(property => property.CanWrite && property.GetIndexParameters().Length == 0).Select(property => property.Name).ToList();
        // A new field fails here until somebody decides what chat may do with it.
        Assert.Equal([], fields.Except(mapped).Except(left));
        // The update channel is not part of the Store build.
        Assert.Equal([], mapped.Concat(left).Except(fields).Where(name => !name.StartsWith("Update", StringComparison.Ordinal)));
    }

    [Fact]
    public void EveryEditableControlInSettingsIsMappedToASettingOrDeliberatelyLeftOut()
    {
        // The controls whose name differs from the saved field.
        var renamed = new Dictionary<string, string>
        {
            ["AnthropicApiKey"] = "ResolvedAnthropicApiKey", ["CustomLlmApiKey"] = "ResolvedCustomLlmApiKey", ["OpenAIApiKey"] = "ResolvedOpenAIApiKey", ["OpenRouterApiKey"] = "ResolvedOpenRouterApiKey",
            ["DictationOutputModeIndex"] = "DictationOutputMode", ["IndicatorPosition"] = "IndicatorAnchor", ["IndicatorStyleIndex"] = "IndicatorStyle", ["PasteShortcutIndex"] = "PasteShortcut",
            ["RecordingColorIndex"] = "RecordingColorHex", ["SelectedAnthropicModel"] = "AnthropicModel", ["SelectedAutoExportContent"] = "AutoExportMarkdownContent", ["SelectedAutoExportFileFormat"] = "AutoExportFileFormat",
            ["SelectedChatGptModel"] = "ChatGptModel", ["SelectedClaudeCodeModel"] = "ClaudeCodeModel", ["SelectedDictationModel"] = "DictationModelId", ["SelectedDictationProvider"] = "DictationProvider",
            ["SelectedLiveModel"] = "LiveMeetingModelId", ["SelectedMeetingMicrophone"] = "MeetingMicrophoneName", ["SelectedMeetingModel"] = "FinalMeetingModelId", ["SelectedMeetingRecordingSavePolicy"] = "MeetingRecordingSavePolicy",
            ["SelectedMicrophone"] = "MicrophoneName", ["SelectedOpenAIDictationModel"] = "OpenAIDictationModel", ["SelectedSummaryProvider"] = "MeetingSummaryProvider", ["ThemeIndex"] = "Theme"
        };
        var mapped = ChatSettingsToolTests.Changes.SelectMany(row => ((string)row[3]).Split(',')).Concat(Shown.Values).ToHashSet();
        var controls = Regex.Matches(Source("Pages", "SettingsPage.xaml"), @"x:Bind ViewModel\.(\w+), Mode=TwoWay").Select(match => match.Groups[1].Value).Distinct().ToList();
        Assert.True(controls.Count > 60, "The bindings are written differently now, so this test no longer sees them.");
        Assert.Equal([], controls.Where(name => name != "IsStatusOpen" && !name.StartsWith("ComputerUse", StringComparison.Ordinal) && !mapped.Contains(renamed.GetValueOrDefault(name, name))));
    }
}
