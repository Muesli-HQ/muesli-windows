using System.Text.Json;
using System.Text.Json.Nodes;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Chat;
using Muesli.Windows.Services.Persistence;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.Tests;

// What chat may read and change through muesli_settings. The PC (microphones, models, GPU, keyboard) is
// synthetic, and the AI providers are scripted: nothing here downloads, records, registers a key or uses a network.
public sealed class ChatSettingsToolTests : IDisposable
{
    private const string Whisper = "whisper-small-multilingual";
    private const string Desk = "Desk Mic (USB)";
    private const string TemplateBody = "PRIVATE-TEMPLATE-BODY";

    private static readonly string[] Original =
    [
        "theme", "open_dashboard_on_launch", "sound_effects", "floating_indicator", "indicator_style", "indicator_hotkey_hint", "live_waveform_on_hover", "recording_mode",
        "double_tap_dictation", "activation_delay_ms", "paste_shortcut", "dictation_output", "remove_filler_words", "pause_media_while_dictating", "mute_audio_while_dictating", "meeting_detection"
    ];

    private static readonly string[] Added =
    [
        "accent_color", "indicator_position", "dictation_microphone", "meeting_microphone", "dictionary_suggestions", "transcript_cleanup", "dictation_model", "meeting_model",
        "live_transcript", "meeting_template", "export_format", "muted_meeting_apps", "meeting_hook_timeout", "dictation_hotkey", "push_to_talk", "meeting_shortcut", "meeting_hotkey",
        "cleanup_on_device_model", "model_language", "transcription_acceleration", "summary_thinking"
    ];

    private static readonly string[] Approved =
    [
        "launch_at_sign_in", "share_usage_analytics", "dictation_provider", "openai_dictation_model", "openrouter_dictation_model", "summary_provider", "summary_anthropic_model",
        "summary_chatgpt_model", "summary_claude_code_model", "summary_custom_model", "summary_lmstudio_model", "summary_ollama_model", "summary_openai_model", "summary_openrouter_model",
        "export_content", "recording_policy"
    ];

    private static readonly string[] UserOnly =
    [
        "user_name", "auto_export_meetings", "claude_code_program", "custom_llm_server", "export_folder", "lmstudio_server", "ollama_server", "meeting_hook_program", "meeting_hook", "private_mode"
    ];

    private static readonly string[] Keys = ["openai_api_key", "openrouter_api_key", "anthropic_api_key", "custom_llm_api_key"];

    private static MuesliSettings Fresh() => new()
    {
        ResolvedOpenAIApiKey = "test-key", ResolvedOpenRouterApiKey = "test-key",
        Hotkey = "Ctrl+Shift+D", MeetingSummaryProvider = "openai", OpenAIModel = "gpt-5.4-mini", ExecutionProvider = "auto", MeetingMicrophoneName = "", LiveMeetingModelId = null,
        DictationModelId = "parakeet-v3", FinalMeetingModelId = "parakeet-v3", Theme = "light"
    };

    private MuesliSettings _settings = Fresh();
    private int _saves;
    private List<string> _microphones = [MicrophoneChoices.SystemDefault, Desk, "Headset"];
    private readonly HashSet<string> _readyModels = ["parakeet-v3", Whisper];
    private readonly HashSet<string> _takenShortcuts = [];
    private bool _liveReady = true;
    private bool _cleanupReady = true;
    private string? _cudaProblem;
    private bool _dictating;
    private List<PersistedMeetingTemplate> _templates = [new() { Id = "template_abc", Name = "Board review", Prompt = TemplateBody }, new() { Id = "template_empty", Name = "Draft" }];
    private Func<bool> _applyDictation = () => true;
    private Func<bool> _applyMeeting = () => true;
    private readonly FakeStartup _startup = new();

    // The user approves whatever is asked here. ChatProtectedSettingsTests covers the asking.
    private ChatSettingsHost Host => new()
    {
        Confirm = (_, _) => Task.FromResult(true),
        Startup = _startup,
        IsProviderReady = (_, _) => true,
        InspectModel = (_, _, _) => Task.FromResult(new ChatModelCheck()),
        HasEnvironmentKey = _ => false,
        Microphones = () => _microphones,
        IsModelReady = model => _readyModels.Contains(model.Id),
        IsLiveModelReady = _ => _liveReady,
        IsCleanupModelReady = _ => _cleanupReady,
        IsCleanupModelInstalled = _ => _cleanupReady,
        IsCleanupEngineAvailable = () => true,
        Templates = () => _templates,
        Acceleration = () => new ChatAcceleration("auto", "CPU", _cudaProblem, saved => saved != "auto"),
        IsShortcutFree = shortcut => !_takenShortcuts.Contains(shortcut),
        IsDictating = () => _dictating,
        ApplyDictationShortcut = () => _applyDictation(),
        ApplyMeetingShortcut = () => _applyMeeting()
    };

    private ChatSettingsCatalog Catalog(ChatSettingsHost? host = null) => new(() => _settings, Save, host ?? Host);

    private void Save(MuesliSettings settings)
    {
        _saves++;
        _settings = settings;
    }

    private JsonObject Run(ChatSettingsAction action, string key, string? value = null, ChatSettingsCatalog? catalog = null) =>
        (JsonObject)JsonNode.Parse((catalog ?? Catalog()).Execute(new(action, key, value)))!;

    private JsonObject Get(string key) => Run(ChatSettingsAction.Get, key);
    private JsonObject Set(string key, string value) => Run(ChatSettingsAction.Set, key, value);
    private static string Str(JsonNode? node) => node!.GetValue<string>();
    private static List<string> Strings(JsonNode? node) => [.. ((JsonArray)node!).Select(Str)];
    private List<string> Found(string search) => Listed(Run(ChatSettingsAction.List, search));
    private static List<string> Listed(JsonNode list) => list["ids"] is { } ids ? [.. Str(ids).Split(' ')] : [.. ((JsonArray)list["settings"]!).Select(item => Str(item!["id"]))];

    /// <summary>A PC with every model downloaded, several microphones and a handful of the user's own templates: the longest lists of choices.</summary>
    private void FillThePc()
    {
        _readyModels.UnionWith(TranscriptionModelCatalog.Models.Select(model => model.Id));
        _microphones = [MicrophoneChoices.SystemDefault, Desk, "Headset", "Microphone Array (Realtek(R) Audio)", "Microphone (HD Pro Webcam C920)", "Headset Microphone (Jabra Evolve2 65)"];
        _templates = [.. _templates, .. Enumerable.Range(1, 6).Select(index => new PersistedMeetingTemplate { Id = $"template_{new Guid(index, 0, 0, new byte[8]):N}", Name = $"Customer call {index}", Prompt = TemplateBody })];
    }

    /// <summary>The names of the saved fields that differ, so a side effect on any other setting fails a test.</summary>
    private static List<string> Differences(MuesliSettings before, MuesliSettings after)
    {
        var first = JsonSerializer.SerializeToNode(before)!.AsObject();
        var second = JsonSerializer.SerializeToNode(after)!.AsObject();
        return [.. first.Where(field => !JsonNode.DeepEquals(field.Value, second[field.Key])).Select(field => field.Key).Order(StringComparer.Ordinal)];
    }

    private void AssertRefused(string key, string value, string? reason = null)
    {
        var (before, saves) = (_settings, _saves);
        var result = Set(key, value);
        Assert.StartsWith("Not changed.", Str(result["error"]));
        Assert.Equal("not_changed", Str(result["outcome"]));
        Assert.Null(result["saved"]);
        if (reason is not null) Assert.Contains(reason, Str(result["error"]));
        Assert.Same(before, _settings);
        Assert.Equal(saves, _saves);
    }

    // ── The list ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ChatHasExactlyTheThirtySevenDirectAndTheThirtyProtectedSettings()
    {
        Assert.Equal((16, 21, 16, 10, 4), (Original.Length, Added.Length, Approved.Length, UserOnly.Length, Keys.Length));
        Assert.Equal(Original, ChatSettingsCatalog.Ids.Take(16));
        Assert.Equal(Added.Order(), ChatSettingsCatalog.Ids.Skip(16).Take(21).Order());
        Assert.Equal(67, ChatSettingsCatalog.Ids.Distinct().Count());
        Assert.Equal(ChatSettingsCatalog.Ids, Found("all"));
        Assert.Equal([.. Original.Concat(Added).Concat(Approved).Order()], Changes.Select(change => (string)change[0]).Order());
        foreach (var (access, ids) in new[]
                 {
                     (ChatSettingAccess.Direct, Original.Concat(Added)), (ChatSettingAccess.Confirm, Approved), (ChatSettingAccess.Native, UserOnly), (ChatSettingAccess.Status, Keys)
                 })
            Assert.Equal(ids.Order(), ChatSettingEntries.All.Where(entry => entry.Access == access).Select(entry => entry.Id).Order());
    }

    /// <summary>Every setting: a value chat may set, and the only saved fields that may change.</summary>
    public static TheoryData<string, string, string, string> Changes => new()
    {
        { "theme", "dark", "dark", "Theme" },
        { "open_dashboard_on_launch", "false", "false", "OpenDashboardOnLaunch" },
        { "sound_effects", "false", "false", "SoundEnabled" },
        { "floating_indicator", "false", "false", "ShowFloatingIndicator" },
        { "indicator_style", "Minimal", "minimal", "IndicatorStyle" },
        { "indicator_hotkey_hint", "false", "false", "ShowHotkeyOnFloatingIndicator" },
        { "live_waveform_on_hover", "false", "false", "ShowLiveWaveformOnHover" },
        { "recording_mode", "toggle", "toggle", "DictationRecordingMode" },
        { "double_tap_dictation", "true", "true", "EnableDoubleTapDictation" },
        { "activation_delay_ms", "375", "375", "HotkeyTriggerThresholdMs" },
        { "paste_shortcut", PasteShortcuts.All[1], PasteShortcuts.All[1], "PasteShortcut" },
        { "dictation_output", "voice_note", "voice_note", "DictationOutputMode" },
        { "remove_filler_words", "false", "false", "RemoveFillerWords" },
        { "pause_media_while_dictating", "true", "true", "PauseMediaDuringDictation" },
        { "mute_audio_while_dictating", "true", "true", "MuteSystemAudioDuringDictation" },
        { "meeting_detection", "false", "false", "AutoMeetingDetectionEnabled" },
        { "accent_color", "Blue", "blue", "RecordingColorHex" },
        { "indicator_position", "top left", "Top Left", "IndicatorAnchor" },
        { "dictation_microphone", "desk mic (usb)", Desk, "MicrophoneName" },
        { "meeting_microphone", "Headset", "Headset", "MeetingMicrophoneName" },
        { "dictionary_suggestions", "false", "false", "EnableDictionaryCorrectionPrompts" },
        { "transcript_cleanup", "true", "true", "EnableLocalCleanup" },
        { "dictation_model", Whisper, Whisper, "DictationModelId" },
        { "meeting_model", Whisper, Whisper, "FinalMeetingModelId" },
        { "live_transcript", StreamingModelCatalog.Nemotron35Id, StreamingModelCatalog.Nemotron35Id, "LiveMeetingModelId" },
        { "meeting_template", "Board review", "template_abc", "MeetingSummaryTemplate" },
        { "export_format", "pdf", "pdf", "AutoExportFileFormat,AutoExportPdfEnabled" },
        { "muted_meeting_apps", "Zoom=true", "zoom", "MutedMeetingDetectionApps" },
        { "meeting_hook_timeout", "600", "600", "PostMeetingHookTimeoutSeconds" },
        { "dictation_hotkey", "ctrl+alt+space", "Ctrl+Alt+Space", "Hotkey" },
        { "push_to_talk", "false", "false", "EnablePushToTalk" },
        { "meeting_shortcut", "true", "true", "MeetingRecordingHotkeyEnabled" },
        { "meeting_hotkey", "Ctrl+Alt+M", "Ctrl+Alt+M", "MeetingRecordingHotkey" },
        { "cleanup_on_device_model", "S1-mini by Superwhisper", CleanupModelCatalog.S1MiniId, "CleanupModelId" },
        { "model_language", Whisper + "=French", Whisper + "=fr", "ModelLanguages" },
        { "transcription_acceleration", "CUDA", "cuda", "ExecutionProvider" },
        { "summary_thinking", "high", "high", "MeetingSummaryReasoningEffort" },
        { "launch_at_sign_in", "true", "true", "StartAtLogin" },
        { "share_usage_analytics", "false", "false", "ShareUsageAnalytics" },
        { "dictation_provider", "OpenAI", "openai", "DictationProvider" },
        { "openai_dictation_model", OpenAIRealtimeProtocol.ModelPresets[1], OpenAIRealtimeProtocol.ModelPresets[1], "OpenAIDictationModel" },
        { "openrouter_dictation_model", "openai/whisper-1", "openai/whisper-1", "OpenRouterDictationModel" },
        { "summary_provider", "Claude Code", "claude_code", "MeetingSummaryProvider" },
        { "summary_anthropic_model", AnthropicMessagesClient.Models[1].Label, AnthropicMessagesClient.Models[1].Id, "AnthropicModel" },
        { "summary_chatgpt_model", ChatGptResponsesClient.Models[1].Label, ChatGptResponsesClient.Models[1].Id, "ChatGptModel" },
        { "summary_claude_code_model", "opus", "opus", "ClaudeCodeModel" },
        { "summary_custom_model", "mistral-small", "mistral-small", "CustomLlmModel" },
        { "summary_lmstudio_model", "qwen/qwen3-4b", "qwen/qwen3-4b", "LmStudioModel" },
        { "summary_ollama_model", "qwen3:8b", "qwen3:8b", "OllamaModel" },
        { "summary_openai_model", "gpt-6-sol", "gpt-6-sol", "OpenAIModel" },
        { "summary_openrouter_model", "openai/gpt-6-sol", "openai/gpt-6-sol", "OpenRouterModel" },
        { "export_content", "Notes and transcript", "full-meeting", "AutoExportMarkdownContent" },
        { "recording_policy", "Ask every time", "prompt", "MeetingRecordingSavePolicy,SaveMeetingRecordings" }
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public void EverySettingIsFoundInspectedChangedOnceAndSurvivesAReload(string id, string value, string expected, string fields)
    {
        var before = StartFromAnotherValue(id, value, fields);

        Assert.Equal(id, Found(id)[0]);
        var got = Get(id);
        foreach (var field in new[] { "id", "label", "value", "effective", "applies", "page" }) Assert.False(string.IsNullOrWhiteSpace(Str(got[field])), field);
        Assert.False(got["pending_restart"]!.GetValue<bool>());
        Assert.True(got["options"] is JsonArray { Count: > 1 } || got["range"] is JsonObject || got["format"] is not null, id);
        Assert.Same(before, _settings);

        var set = Set(id, value);
        Assert.Null(set["error"]);
        Assert.Equal("changed", Str(set["outcome"]));
        Assert.True(set["saved"]!.GetValue<bool>());
        Assert.Contains(expected, Str(set["value"]));
        Assert.Equal(1, _saves);
        Assert.Equal(fields.Split(','), Differences(before, _settings));

        // A repeated call, such as a retried one, writes nothing.
        Assert.Equal("unchanged", Str(Set(id, value)["outcome"]));
        Assert.Equal(1, _saves);

        using var directory = new TestDirectory();
        new SettingsStore(directory.File("settings.json"), new InMemorySecretStore()).Save(_settings);
        _settings = new SettingsStore(directory.File("settings.json"), new InMemorySecretStore()).Load();
        Assert.Contains(expected, Str(Get(id)["value"]));
    }

    /// <summary>Settings where the change is a real one, whatever the app's defaults are.</summary>
    private MuesliSettings StartFromAnotherValue(string id, string value, string fields)
    {
        _settings = Set(id, value)["outcome"] is { } probe && Str(probe) == "unchanged" ? JsonSerializer.Deserialize<MuesliSettings>(Flip(_settings, fields))! : Fresh();
        _startup.Enabled = _settings.StartAtLogin;
        _saves = 0;
        return _settings;
    }

    /// <summary>The same settings with a yes/no field the other way round.</summary>
    private static string Flip(MuesliSettings settings, string field)
    {
        var json = JsonSerializer.SerializeToNode(settings)!.AsObject();
        json[field] = !json[field]!.GetValue<bool>();
        return json.ToJsonString();
    }

    [Theory]
    [InlineData("dark mode", "theme")]
    [InlineData("activation delay", "activation_delay_ms")]
    [InlineData("change my microphone", "dictation_microphone")]
    [InlineData("meeting microphones", "meeting_microphone")]
    [InlineData("live captions", "live_transcript")]
    [InlineData("gpu", "transcription_acceleration")]
    [InlineData("nvidia", "transcription_acceleration")]
    [InlineData("reasoning", "summary_thinking")]
    [InlineData("thinking level", "summary_thinking")]
    [InlineData("French", "model_language")]
    [InlineData("mute Zoom notifications", "muted_meeting_apps")]
    [InlineData("pdf", "export_format")]
    [InlineData("template", "meeting_template")]
    [InlineData("script timeout", "meeting_hook_timeout")]
    [InlineData("accent colour", "accent_color")]
    [InlineData("cleanup model", "cleanup_on_device_model")]
    [InlineData("vocabulary", "dictionary_suggestions")]
    [InlineData("vocabulary suggestions", "dictionary_suggestions")]
    [InlineData("dictionary", "dictionary_suggestions")]
    [InlineData("suggest dictionary words from corrections", "dictionary_suggestions")]
    [InlineData("show transcript on hover", "live_waveform_on_hover")]
    [InlineData("meeting transcript hover", "live_waveform_on_hover")]
    [InlineData("live waveform", "live_waveform_on_hover")]
    [InlineData("start Muesli at login", "launch_at_sign_in")]
    [InlineData("telemetry", "share_usage_analytics")]
    [InlineData("AI provider", "summary_provider")]
    [InlineData("switch to Anthropic", "summary_provider")]
    [InlineData("ollama model", "summary_ollama_model")]
    [InlineData("keep recordings", "recording_policy")]
    [InlineData("export folder", "export_folder")]
    [InlineData("privacy mode", "private_mode")]
    [InlineData("OpenRouter key", "openrouter_api_key")]
    public void OrdinaryWordsFindTheSetting(string search, string id) => Assert.Contains(id, Found(search).Take(4));

    [Fact]
    public void ASearchIsBoundedAndSaysWhenThereIsMore()
    {
        var result = Run(ChatSettingsAction.List, "dictation");
        Assert.Equal(8, ((JsonArray)result["settings"]!).Count);
        Assert.True(result["matches"]!.GetValue<int>() > 8);
        Assert.Contains("more specific", Str(result["note"]));
        Assert.True(result.ToJsonString().Length < 3_000);
        Assert.Contains("No setting", Str(Run(ChatSettingsAction.List, "zzz")["note"]));
        foreach (var id in ChatSettingsCatalog.Ids) Assert.True(Get(id).ToJsonString().Length < 6_000, id);
    }

    [Theory]
    [InlineData("appearance", "theme")]
    [InlineData("dictation_activation_delay_ms", "activation_delay_ms")]
    [InlineData("show_floating_indicator", "floating_indicator")]
    [InlineData("dictation_activation", "recording_mode")]
    [InlineData("Mute_Audio", "mute_audio_while_dictating")]
    [InlineData("mute_meeting_detection_slack", "muted_meeting_apps")]
    [InlineData("launch_at_login", "launch_at_sign_in")]
    [InlineData("summary_source", "summary_provider")]
    [InlineData("custom_llm_url", "custom_llm_server")]
    [InlineData("live_waveform_on_hover", "live_waveform_on_hover")]
    [InlineData("show_transcript_on_hover", "live_waveform_on_hover")]
    [InlineData("Show transcript on hover", "live_waveform_on_hover")]
    [InlineData("dictionary_suggestions", "dictionary_suggestions")]
    [InlineData("vocabulary_suggestions", "dictionary_suggestions")]
    [InlineData("Vocabulary suggestions", "dictionary_suggestions")]
    public void MacNamesReachTheWindowsSetting(string alias, string id) => Assert.Equal(id, Str(Get(alias)["id"]));

    [Fact]
    public void TheMacMuteSwitchMutesThatAppOnly()
    {
        Assert.Equal("changed", Str(Set("mute_meeting_detection_slack", "true")["outcome"]));
        Assert.Equal(["slack"], _settings.MutedMeetingDetectionApps);
        AssertRefused("mute_meeting_detection_facetime", "true");
    }

    // ── Refusals ────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("meetingSummaryProvider")]
    [InlineData("meeting_summary_provider")]
    [InlineData("chatgpt_model")]
    [InlineData("openAIApiKey")]
    [InlineData("ollama_endpoint")]
    [InlineData("audio_retention")]
    // The Mac's switch means the opposite, so it is not taken for the Windows one.
    [InlineData("disable_anonymous_analytics")]
    [InlineData("computer_use")]
    [InlineData("ComputerUseEnabled")]
    [InlineData("CrashReportingEnabled")]
    [InlineData("MeetingSummaryPromptOverride")]
    [InlineData("MicrophoneName")]
    public void ASettingChatDoesNotKnowCanBeNeitherReadNorChanged(string id)
    {
        var before = _settings;
        foreach (var action in new[] { ChatSettingsAction.Get, ChatSettingsAction.Set })
        {
            var result = Run(action, id, action == ChatSettingsAction.Set ? "true" : null);
            Assert.Equal(["error"], result.Select(field => field.Key));
        }
        Assert.Same(before, _settings);
        Assert.Equal(0, _saves);
    }

    [Theory]
    [InlineData("theme", "ultra dark")]
    [InlineData("sound_effects", "maybe")]
    [InlineData("sound_effects", "")]
    [InlineData("activation_delay_ms", "49")]
    [InlineData("activation_delay_ms", "2001")]
    [InlineData("activation_delay_ms", "3.5")]
    [InlineData("meeting_hook_timeout", "0")]
    [InlineData("meeting_hook_timeout", "601")]
    [InlineData("meeting_hook_timeout", "-5")]
    [InlineData("meeting_hook_timeout", "99999999999")]
    [InlineData("accent_color", "#ff00ff")]
    [InlineData("indicator_position", "Custom")]
    [InlineData("indicator_position", "Center")]
    [InlineData("dictation_microphone", "Unplugged mic")]
    [InlineData("dictation_microphone", "")]
    [InlineData("meeting_microphone", "Desk")]
    [InlineData("dictation_model", "whisper-tiny-en")]
    [InlineData("dictation_model", "gpt-4o-transcribe")]
    [InlineData("meeting_model", StreamingModelCatalog.Nemotron35Id)]
    [InlineData("live_transcript", "parakeet-v3")]
    [InlineData("meeting_template", "Nope")]
    [InlineData("meeting_template", "Draft")]
    [InlineData("export_format", "docx")]
    [InlineData("muted_meeting_apps", "zoom")]
    [InlineData("muted_meeting_apps", "facetime=true")]
    [InlineData("muted_meeting_apps", "zoom=maybe")]
    [InlineData("cleanup_on_device_model", "")]
    [InlineData("model_language", "fr")]
    [InlineData("model_language", Whisper + "=xx")]
    [InlineData("model_language", "parakeet-v2-en-int8=fr")]
    [InlineData("model_language", "nope=fr")]
    [InlineData("transcription_acceleration", "directml")]
    [InlineData("summary_thinking", "max")]
    [InlineData("dictation_hotkey", "")]
    [InlineData("dictation_hotkey", "Escape")]
    [InlineData("dictation_hotkey", "D")]
    [InlineData("dictation_hotkey", "Shift+D")]
    [InlineData("dictation_hotkey", "Ctrl+C")]
    [InlineData("dictation_hotkey", "Alt+F4")]
    [InlineData("dictation_hotkey", "Ctrl+Shift")]
    [InlineData("dictation_hotkey", "Fn+Hyper")]
    [InlineData("meeting_hotkey", "F8")]
    [InlineData("meeting_hotkey", "Right Ctrl")]
    [InlineData("meeting_hotkey", "Ctrl+Shift+D")]
    public void AnUnsupportedValueChangesNothing(string id, string value) => AssertRefused(id, value);

    [Fact]
    public void ARefusalOffersTheChoicesThatWork()
    {
        var result = Set("dictation_model", "whisper-tiny-en");
        Assert.Contains("download it in Models", Str(result["error"]));
        Assert.Equal(["parakeet-v3", Whisper], Strings(result["options"]).Order());
        var missing = Assert.Single((JsonArray)Get("dictation_model")["unavailable"]!)!;
        Assert.Contains("Models", Str(missing["reason"]));
        // The TinyASR languages are one entry, and one that is not downloaded is still recognized.
        var others = TranscriptionModelCatalog.Models.Where(model => model.Kind != NativeAsrModelKind.TinyAsr && model.Id is not ("parakeet-v3" or Whisper));
        Assert.Equal([.. others.Select(model => model.DisplayName), "TinyASR (downloaded by language)"], Strings(missing["choices"]));
        Assert.Contains("download it in Models", Str(Set("dictation_model", "TinyASR Japanese")["error"]));
    }

    [Fact]
    public void AModelNameIsOnlyAddedWhenItSaysMoreThanTheId()
    {
        FillThePc();
        var labels = (JsonObject)Get("dictation_model")["labels"]!;
        Assert.Equal("Whisper Tiny English", Str(labels["whisper-tiny-en"]));
        Assert.Null(labels["parakeet-v3"]);
        Assert.Null(labels["tinyasr-ja"]);
        // A name that was left out still works.
        Assert.Equal("changed", Str(Set("dictation_model", "TinyASR Japanese")["outcome"]));
        Assert.Equal("changed", Str(Set("dictation_model", "tinyasr-zh-hant")["outcome"]));
    }

    [Fact]
    public void ATinyAsrLanguageIsChosenAsAModelUnlessTheModelHasIt()
    {
        FillThePc();
        Assert.Equal("changed", Str(Set("model_language", "tinyasr-en-ru-uk=uk")["outcome"]));
        foreach (var value in new[] { "tinyasr-en=ja", "tinyasr-en-ru-uk=Japanese" })
            Assert.Contains("tinyasr-ja", Str(Set("model_language", value)["error"]));
        Assert.Contains("tinyasr-en for English", Str(Set("model_language", "tinyasr-en-ru-uk=en")["error"]));
    }

    // ── Choices are checked again when they are used ────────────────────────────────────────────

    [Fact]
    public void AChoiceThatDisappearedSinceItWasListedIsRefused()
    {
        var catalog = Catalog();
        foreach (var id in new[] { "dictation_microphone", "meeting_microphone" }) Assert.Contains(Desk, Strings(Run(ChatSettingsAction.Get, id, null, catalog)["options"]));
        Assert.Contains(Whisper, Strings(Run(ChatSettingsAction.Get, "meeting_model", null, catalog)["options"]));
        _microphones = ["Headset"];
        _readyModels.Remove(Whisper);
        (_liveReady, _cleanupReady, _cudaProblem) = (false, false, "No NVIDIA GPU.");

        foreach (var (id, value) in new[]
                 {
                     ("dictation_microphone", Desk), ("meeting_microphone", Desk), ("dictation_model", Whisper), ("meeting_model", Whisper),
                     ("live_transcript", StreamingModelCatalog.Nemotron35Id), ("cleanup_on_device_model", CleanupModelCatalog.S1MiniId), ("transcription_acceleration", "cuda")
                 })
            Assert.Contains("Not changed", Str(Run(ChatSettingsAction.Set, id, value, catalog)["error"]));
        Assert.Equal(0, _saves);
    }

    [Fact]
    public void TwoMicrophonesWithOneNameNeedTheUserToChoose()
    {
        _microphones = [Desk, Desk, "Headset"];
        AssertRefused("dictation_microphone", Desk, "Ask the user");
        Assert.Equal(["Automatic", "Headset"], Strings(Get("dictation_microphone")["options"]));
    }

    [Fact]
    public void TheTwoMicrophonesAreIndependent()
    {
        _settings = _settings with { MeetingMicrophoneName = "Headset" };
        Set("dictation_microphone", Desk);
        Assert.Equal((Desk, "Headset"), (_settings.MicrophoneName, _settings.MeetingMicrophoneName));
        Set("meeting_microphone", "Automatic");
        // Blank, not null: null would follow the dictation microphone again.
        Assert.Equal((Desk, ""), (_settings.MicrophoneName, _settings.MeetingMicrophoneName));
        _microphones = [];
        Assert.Contains("not connected", Str(Get("dictation_microphone")["effective"]));
    }

    [Fact]
    public void ReasoningEffortFollowsTheModelInUseWhenItIsSet()
    {
        Assert.Contains("none", Strings(Get("summary_thinking")["options"]));
        _settings = _settings with { OpenAIModel = "gpt-6-astra" };
        AssertRefused("summary_thinking", "none");
        Assert.Equal("changed", Str(Set("summary_thinking", "max")["outcome"]));
        _settings = _settings with { MeetingSummaryProvider = "ollama", OllamaModel = "gpt-6-astra" };
        AssertRefused("summary_thinking", "high", "no reasoning levels");
        Assert.Equal("ollama", _settings.MeetingSummaryProvider);
        // A saved level the model does not have is reported with what is really sent.
        _settings = _settings with { MeetingSummaryProvider = "openai", OpenAIModel = "gpt-5.4" };
        Assert.Equal(("max", "none"), (Str(Get("summary_thinking")["value"]), Str(Get("summary_thinking")["effective"])));
    }

    [Fact]
    public void TemplatesWithOneNameCannotBeChosenByGuessing()
    {
        var builtIn = MeetingSummaryService.BuiltInTemplateNames[1];
        var host = Host with
        {
            Templates = () =>
            [
                new() { Id = "one", Name = "Weekly", Prompt = "a" }, new() { Id = "two", Name = "weekly", Prompt = "b" }, new() { Id = "three", Name = builtIn, Prompt = "c" }
            ]
        };
        foreach (var value in new[] { "Weekly", "one", "two", "three", builtIn })
            Assert.Contains("Not changed", Str(Run(ChatSettingsAction.Set, "meeting_template", value, Catalog(host))["error"]));
        Assert.Equal(0, _saves);
    }

    // ── Other settings are kept ─────────────────────────────────────────────────────────────────

    [Fact]
    public void OneAppOrOneModelChangesWithoutTouchingTheOthers()
    {
        _settings = _settings with
        {
            MutedMeetingDetectionApps = ["slack", "future-app", "Zoom"],
            ModelLanguages = new Dictionary<string, string> { ["whisper-large-turbo-multilingual"] = "de" }
        };
        Set("muted_meeting_apps", "zoom=false");
        Assert.Equal(["slack", "future-app"], _settings.MutedMeetingDetectionApps);
        Assert.Equal("unchanged", Str(Set("muted_meeting_apps", "zoom=false")["outcome"]));
        Set("model_language", Whisper + "=ja");
        Assert.Equal(("de", "ja"), (_settings.ModelLanguages["whisper-large-turbo-multilingual"], _settings.ModelLanguages[Whisper]));
    }

    [Fact]
    public void APresetPositionKeepsTheDraggedPlaceForLater()
    {
        _settings = _settings with { IndicatorAnchor = "Custom", IndicatorLeft = 12, IndicatorTop = 34 };
        Set("indicator_position", "Bottom Center");
        Assert.Equal((12d, 34d), (_settings.IndicatorLeft, _settings.IndicatorTop));
        Assert.Equal("Custom", Str(Set("indicator_position", "custom")["value"]));
    }

    [Fact]
    public void NothingIsSwitchedOnAsASideEffect()
    {
        _settings = _settings with { DictationProvider = "openai", EnableLocalCleanup = false, AutoExportMarkdownEnabled = false, PostMeetingHookEnabled = false, MeetingRecordingHotkeyEnabled = false };
        Assert.Contains("is off", Str(Set("export_format", "pdf")["effective"]));
        Assert.Contains("is off", Str(Set("meeting_hook_timeout", "45")["effective"]));
        Assert.Contains("is off", Str(Set("cleanup_on_device_model", CleanupModelCatalog.S1MiniId)["effective"]));
        Assert.Contains("is off", Str(Set("meeting_hotkey", "Ctrl+Alt+M")["effective"]));
        Assert.Contains("fallback", Str(Set("dictation_model", Whisper)["effective"]));
        Assert.False(_settings.AutoExportMarkdownEnabled || _settings.PostMeetingHookEnabled || _settings.EnableLocalCleanup || _settings.MeetingRecordingHotkeyEnabled);
        Assert.Equal("openai", _settings.DictationProvider);
    }

    [Fact]
    public void TheResultSaysWhatReallyHappens()
    {
        var gpu = Set("transcription_acceleration", "cpu");
        Assert.True(gpu["pending_restart"]!.GetValue<bool>());
        Assert.Equal("cpu", Str(gpu["value"]));
        Assert.Contains("started with auto. Loaded runtime: CPU", Str(gpu["effective"]));

        _settings = _settings with { DictationProvider = "openai", PrivateMode = true, EnableDictionaryCorrectionPrompts = true };
        Assert.Contains("OpenAI", Str(Set("transcript_cleanup", "true")["effective"]));
        Assert.Contains("privacy mode", Str(Get("dictionary_suggestions")["effective"]));
        _cleanupReady = false;
        Assert.Contains("not downloaded", Str(Get("transcript_cleanup")["effective"]));
        _settings = _settings with { MeetingSummaryTemplate = "Deleted one" };
        Assert.Equal("missing", Str(Get("meeting_template")["value"]));
    }

    [Theory]
    [InlineData("meeting_model")]
    [InlineData("live_transcript")]
    public void BothMeetingModelsSayWhichOneWritesTheTranscript(string id)
    {
        var streaming = StreamingModelCatalog.Get(StreamingModelCatalog.Nemotron35Id)!.DisplayName;
        var meeting = TranscriptionModelCatalog.Get("parakeet-v3").DisplayName;
        const string writes = " writes captions and the final transcript.";
        string Effective()
        {
            var result = Get(id);
            Assert.Equal("the next meeting", Str(result["applies"]));
            return Str(result["effective"]);
        }

        // Off is not "no captions": the meeting model writes them as it goes.
        Assert.Equal(meeting + writes, Effective());

        // A streaming model owns the saved transcript too, and the meeting model only repairs it.
        _settings = _settings with { LiveMeetingModelId = StreamingModelCatalog.Nemotron35Id };
        Assert.Equal($"{streaming}{writes} {meeting} fills gaps.", Effective());

        // Without its download the meeting still starts, on the meeting model alone.
        _liveReady = false;
        Assert.Equal($"{streaming} is not downloaded (the user can do that in Models), so {meeting}{writes}", Effective());

        // No mode starts a meeting without the meeting model.
        const string blocked = "Meetings cannot start: meeting_model is not downloaded. The user can download it in Models.";
        _readyModels.Remove("parakeet-v3");
        Assert.Equal($"{blocked} {streaming} is not downloaded either.", Effective());
        _liveReady = true;
        Assert.Equal(blocked, Effective());
        _settings = _settings with { LiveMeetingModelId = null };
        Assert.Equal(blocked, Effective());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task TheMeetingModelsFitASmallLocalModelInEveryMode(bool streamingReady, bool meetingReady)
    {
        // The meeting model is changed in the first run and the streaming one is switched off in the second.
        foreach (var (id, value) in new[] { ("meeting_model", Whisper), ("live_transcript", "off") })
        {
            _settings = Fresh() with { LiveMeetingModelId = StreamingModelCatalog.Nemotron35Id };
            _liveReady = streamingReady;
            if (!meetingReady) _readyModels.Remove("parakeet-v3");
            _saves = 0;
            var provider = new Provider(false, ("list", id.Replace('_', ' '), null), ("get", id, null), ("set", id, value));
            await AskAsync(provider, steerable: true);
            Assert.Equal((4, 1), (provider.Prompts.Count, _saves));
            Assert.All(provider.Prompts, prompt => Assert.DoesNotContain("budget_exhausted", prompt));
            Assert.Empty(provider.Notes);
            var set = JsonNode.Parse(provider.Results(3)[^1])!;
            Assert.Equal(("changed", Str(Get(id)["effective"])), (Str(set["outcome"]), Str(set["effective"])));
        }
    }

    // ── Shortcuts ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void EnablingDictationRechecksTheSavedShortcut()
    {
        _settings = _settings with { EnablePushToTalk = false };
        Assert.Null(Set("dictation_hotkey", "Ctrl+Alt+K")["error"]);
        _takenShortcuts.Add("Ctrl+Alt+K");
        AssertRefused("push_to_talk", "true", "Another app");
        _takenShortcuts.Clear();
        _settings = _settings with { MeetingRecordingHotkeyEnabled = true, MeetingRecordingHotkey = _settings.Hotkey };
        AssertRefused("push_to_talk", "true", "meeting shortcut");
        Assert.False(_settings.EnablePushToTalk);
    }

    [Theory]
    [InlineData(TranscriptionModelStatus.Verifying, "busy")]
    [InlineData(TranscriptionModelStatus.RuntimeUnavailable, "runtime")]
    public void VerifiedFilesCanBecomeUnavailableBeforeSelection(TranscriptionModelStatus status, string reason)
    {
        var current = TranscriptionModelStatus.Ready;
        var catalog = Catalog(Host with { ModelStatus = _ => current });
        Assert.Contains(Whisper, Strings(Run(ChatSettingsAction.Get, "meeting_model", null, catalog)["options"]));
        current = status;
        foreach (var key in new[] { "dictation_model", "meeting_model" })
        {
            Assert.DoesNotContain(Whisper, Strings(Run(ChatSettingsAction.Get, key, null, catalog)["options"]));
            Assert.Contains(reason, Str(Run(ChatSettingsAction.Set, key, Whisper, catalog)["error"]));
        }
        Assert.Equal(0, _saves);
    }

    [Fact]
    public void ClashingShortcutsAreRefusedBeforeAnythingIsSaved()
    {
        _applyDictation = _applyMeeting = () => throw new InvalidOperationException("must not register");
        _takenShortcuts.Add("Ctrl+Alt+K");
        AssertRefused("dictation_hotkey", "Ctrl+Alt+K", "Another app");
        AssertRefused("meeting_hotkey", "alt+ctrl+k", "Another app");
        _settings = _settings with { MeetingRecordingHotkeyEnabled = true, MeetingRecordingHotkey = "Ctrl+Shift+R" };
        AssertRefused("dictation_hotkey", "shift+ctrl+r", "meeting shortcut");
        _settings = _settings with { MeetingRecordingHotkeyEnabled = false, MeetingRecordingHotkey = _settings.Hotkey };
        AssertRefused("meeting_shortcut", "true", "dictation shortcut");
        _dictating = true;
        AssertRefused("dictation_hotkey", "Ctrl+Alt+Space", "in progress");
    }

    [Fact]
    public void PressToToggleAndASingleKeyAreNotCombined()
    {
        _settings = _settings with { DictationRecordingMode = "toggle" };
        AssertRefused("dictation_hotkey", "F8", "Press to toggle");
        _settings = _settings with { DictationRecordingMode = "push_to_talk" };
        Assert.Equal("F8", Str(Set("dictation_hotkey", "f8")["value"]));
        AssertRefused("recording_mode", "toggle", "modifier + key");
        Assert.Equal("Right Ctrl", Str(Set("dictation_hotkey", "right ctrl")["value"]));
    }

    [Theory]
    [InlineData("dictation_hotkey", "Ctrl+Alt+Space")]
    [InlineData("meeting_hotkey", "Ctrl+Alt+M")]
    [InlineData("meeting_shortcut", "true")]
    public void AShortcutWindowsRefusesIsPutBack(string id, string value)
    {
        var before = _settings;
        var tries = 0;
        // Refused once, then the previous one registers again. One of them fails by throwing.
        _applyDictation = () => ++tries > 1 ? true : throw new InvalidOperationException(@"hook failed in C:\private\path");
        _applyMeeting = () => ++tries > 1;
        var result = Set(id, value);
        Assert.Contains("Not changed", Str(result["error"]));
        Assert.Contains("back in use", Str(result["error"]));
        Assert.DoesNotContain("private", result.ToJsonString());
        Assert.Equal(2, tries);
        Assert.Empty(Differences(before, _settings));
    }

    [Fact]
    public void ARestoreThatFailsIsNotReportedAsUnchanged()
    {
        _applyDictation = () => false;
        var writes = 0;
        var catalog = new ChatSettingsCatalog(() => _settings, changed => _settings = ++writes == 1 ? changed : throw new IOException("disk full"), Host);
        var result = Run(ChatSettingsAction.Set, "dictation_hotkey", "Ctrl+Alt+Space", catalog);
        Assert.Equal("failed", Str(result["outcome"]));
        Assert.DoesNotContain("Not changed", Str(result["error"]));
        Assert.Equal("Ctrl+Alt+Space", _settings.Hotkey);
    }

    // ── Saving ──────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(Changes))]
    public void AFailedSaveIsReportedAndLeavesTheOldValue(string id, string value, string expected, string fields)
    {
        _ = (expected, fields);
        var before = _settings;
        var catalog = new ChatSettingsCatalog(() => _settings, _ => throw new IOException(@"C:\Users\someone\settings.json is locked"), Host);
        var result = Run(ChatSettingsAction.Set, id, value, catalog);
        Assert.Same(before, _settings);
        // A default that already has the value has nothing to save.
        if (result["error"] is null) Assert.Equal("unchanged", Str(result["outcome"]));
        else Assert.Contains("could not be saved", Str(result["error"]));
        Assert.DoesNotContain("someone", result.ToJsonString());
    }

    [Fact]
    public void AFailedSaveOfAnEquivalentValueIsStillAFailure()
    {
        // "standard" and the full name are one template, so only the failed write shows nothing happened.
        _settings = _settings with { MeetingSummaryTemplate = "standard" };
        var catalog = new ChatSettingsCatalog(() => _settings, _ => throw new IOException(), Host);
        Assert.Contains("could not be saved", Str(Run(ChatSettingsAction.Set, "meeting_template", "Standard Meeting Notes", catalog)["error"]));
    }

    [Fact]
    public void APageThatFailsAfterTheSaveDoesNotTurnItIntoAFailure()
    {
        var catalog = new ChatSettingsCatalog(() => _settings, changed => { Save(changed); throw new InvalidCastException("page"); }, Host);
        var result = Run(ChatSettingsAction.Set, "accent_color", "green", catalog);
        Assert.Equal("changed", Str(result["outcome"]));
        Assert.Contains("did not update", Str(result["warning"]));
        Assert.Equal("10b981", _settings.RecordingColorHex);
    }

    [Fact]
    public void ADeviceThatCannotBeCheckedIsAnErrorNotACrash()
    {
        var catalog = Catalog(Host with { Microphones = () => throw new System.Runtime.InteropServices.COMException("device {0.0.1.00000000}") });
        Assert.DoesNotContain("0.0.1", Run(ChatSettingsAction.Get, "dictation_microphone", null, catalog).ToJsonString());
        Assert.Contains("Not changed", Str(Run(ChatSettingsAction.Set, "dictation_microphone", Desk, catalog)["error"]));
        Assert.Equal(0, _saves);
    }

    [Fact]
    public void ARequestCancelledWhileItIsCheckedNeverSaves()
    {
        using var stop = new CancellationTokenSource();
        var catalog = Catalog(Host with { Microphones = () => { stop.Cancel(); return _microphones; } });
        Assert.Throws<OperationCanceledException>(() => catalog.Execute(new(ChatSettingsAction.Set, "dictation_microphone", Desk), stop.Token));
        Assert.Throws<OperationCanceledException>(() => catalog.Execute(new(ChatSettingsAction.Set, "theme", "dark"), stop.Token));
        Assert.Equal(0, _saves);
    }

    // ── What a model is told ────────────────────────────────────────────────────────────────────

    [Fact]
    public void SecretsPathsAndPrivateTextAreNeverReturned()
    {
        _settings = _settings with
        {
            UserName = "PRIVATE-NAME", ResolvedOpenAIApiKey = "PRIVATE-KEY", ResolvedOpenRouterApiKey = "PRIVATE-KEY", ResolvedAnthropicApiKey = "PRIVATE-KEY", ResolvedCustomLlmApiKey = "PRIVATE-KEY",
            PostMeetingHookEnabled = true, PostMeetingHookExecutablePath = @"C:\PRIVATE-PATH\hook.exe", AutoExportMarkdownEnabled = true, AutoExportMarkdownDirectory = @"C:\PRIVATE-PATH",
            ClaudeCodeExecutablePath = @"C:\PRIVATE-PATH\claude.exe", OllamaEndpoint = "http://PRIVATE-HOST:1", MeetingSummaryPromptOverride = "PRIVATE-PROMPT",
            MeetingSummaryTemplate = "Board review", MicrophoneName = Desk, MeetingMicrophoneName = Desk
        };
        var searches = ChatSettingsCatalog.Ids.Concat(["all", "microphone", "template", "model", "meeting"]).Select(key => Run(ChatSettingsAction.List, key).ToJsonString()).ToList();
        // A search does not hand over device or template names that were not asked for.
        Assert.All(searches, text => { Assert.DoesNotContain("Desk Mic", text); Assert.DoesNotContain("Board review", text); });
        var all = searches.Concat(ChatSettingsCatalog.Ids.Select(id => Get(id).ToJsonString())).Concat(ChatSettingsCatalog.Ids.Select(id => Set(id, "nonsense").ToJsonString())).ToList();
        Assert.All(all, text => { Assert.DoesNotContain("PRIVATE", text); Assert.DoesNotContain(@":\", text); });
        Assert.Contains("Desk Mic", Get("dictation_microphone").ToJsonString());
    }

    // ── The app's own services ──────────────────────────────────────────────────────────────────

    private sealed class Inline : IUiDispatcher
    {
        public bool HasThreadAccess => true;
        public bool TryEnqueue(Action callback) { callback(); return true; }
        public Task EnqueueAsync(Action callback, CancellationToken cancellationToken = default) { callback(); return Task.CompletedTask; }
    }

    [Fact]
    public void TheAppAdapterSavesThroughTheRealContexts()
    {
        using var directory = new TestDirectory();
        using var library = new WinUiLibraryContext(MuesliProfilePaths.Isolated(directory.Path));
        library.SaveMeetingTemplates([new PersistedMeetingTemplate { Id = "template_live", Name = "Retro", Prompt = TemplateBody }]);
        var settings = new WinUiSettingsContext(library, new InMemorySecretStore());
        using var models = new WinUiModelsContext(library, settings);
        using var dictation = new WinUiDictationContext(library, settings, new Inline(),
            new DictationCoordinator(new NativeTranscriptionClient(), null, new AudioCaptureService(directory.File("captures"))), new WinUiMediaPlaybackControl());
        var raised = new List<string>();
        models.ModelChanged += (_, id) => raised.Add(id);
        var published = 0;
        settings.Changed += (_, _) => published++;
        var allowed = true;
        var catalog = WinUiChatSettings.Create(settings, models, dictation, library, () => allowed, () => allowed, () => [Desk], _ => true);
        JsonObject Change(string id, string value) => Run(ChatSettingsAction.Set, id, value, catalog);

        settings.Save(settings.Load() with { ExecutionProvider = "cpu" });
        published = 0;
        Assert.Equal("changed", Str(Change("transcription_acceleration", "auto")["outcome"]));
        Assert.Equal((1, "execution-provider"), (published, Assert.Single(raised)));
        Assert.Equal("changed", Str(Change("dictation_microphone", Desk)["outcome"]));
        Assert.Equal("template_live", Str(Change("meeting_template", "Retro")["value"]));
        Assert.Equal("changed", Str(Change("meeting_shortcut", "true")["outcome"]));
        Assert.Equal("changed", Str(Change("push_to_talk", "false")["outcome"]));
        allowed = false;
        Assert.Contains("Not changed", Str(Change("meeting_hotkey", "Ctrl+Alt+Shift+F23")["error"]));

        var reloaded = new WinUiSettingsContext(library, new InMemorySecretStore()).Load();
        Assert.Equal(("auto", Desk, "Retro", true, false), (reloaded.ExecutionProvider, reloaded.MicrophoneName, reloaded.MeetingSummaryTemplate, reloaded.MeetingRecordingHotkeyEnabled, reloaded.EnablePushToTalk));
        Assert.Equal(MeetingRecordingShortcut.DefaultGesture, reloaded.MeetingRecordingHotkey);
    }

    [Fact]
    public void TheDictationShortcutIsNotReplacedWhileItIsHeldBeforeRecordingStarts()
    {
        using var directory = new TestDirectory();
        using var library = new WinUiLibraryContext(MuesliProfilePaths.Isolated(directory.Path));
        var settings = new WinUiSettingsContext(library, new InMemorySecretStore());
        settings.Save(settings.Load() with { Hotkey = "Ctrl+Shift+D", EnablePushToTalk = true });
        using var models = new WinUiModelsContext(library, settings);
        var opened = 0;
        var gesture = new DictationHotkeyStateMachine();
        using var dictation = new WinUiDictationContext(library, settings, new Inline(),
            new DictationCoordinator(new NativeTranscriptionClient(), null, new AudioCaptureService(directory.File("captures")) { SyntheticSource = () => { opened++; throw new InvalidOperationException("must not record"); } }),
            new WinUiMediaPlaybackControl(), hotkeyState: gesture);
        // No shortcut is ever free here, so even without the guard no real key is registered.
        var catalog = WinUiChatSettings.Create(settings, models, dictation, library, () => true, () => true, () => [Desk], _ => false);
        var saves = 0;
        settings.Changed += (_, _) => saves++;
        void Refused(string reason)
        {
            var result = Run(ChatSettingsAction.Set, "dictation_hotkey", "Ctrl+Alt+Space", catalog);
            Assert.Equal("not_changed", Str(result["outcome"]));
            Assert.Contains(reason, Str(result["error"]));
            Assert.Equal(("Ctrl+Shift+D", 0, false), (settings.Load().Hotkey, saves, dictation.IsHotkeyRegistered));
        }

        gesture.KeyDown(doubleTapEnabled: false);
        Assert.Equal((DictationHotkeyState.Armed, false, false), (gesture.State, dictation.IsRecording, dictation.IsBusy));
        Refused("held down");
        gesture.PrepareDelayElapsed();
        Assert.Equal(DictationHotkeyState.Preparing, gesture.State);
        Refused("held down");

        // The old shortcut still hears the release, so the activation delay has nothing left to start.
        Assert.Equal(DictationHotkeyAction.Cancel, gesture.KeyUp(doubleTapEnabled: false));
        Assert.Equal(DictationHotkeyAction.None, gesture.StartDelayElapsed());
        Assert.Equal((false, false, 0), (dictation.IsRecording, dictation.CanCancelWithEscape, opened));
        // Only the busy keys stand in the way now.
        Refused("Another app");
    }

    // ── Both ways a model can call the tool ─────────────────────────────────────────────────────

    private readonly MuesliPersistenceStore _persistence = MuesliPersistenceStore.OpenInMemory();

    public void Dispose() => _persistence.Dispose();

    /// <summary>A scripted provider: function calls when <paramref name="native"/>, otherwise JSON in text.</summary>
    private sealed class Provider(bool native, params (string Action, string Key, string? Value)[] calls) : IMeetingTextGenerator
    {
        private const string Final = """{"status":"conversation","markdown":"Done."}""";
        private int _next;
        public List<string> Prompts { get; } = [];
        public List<string> Notes { get; } = [];
        public bool RepeatId { get; init; }
        public int? ChatContextTokens { get; init; }

        /// <summary>A request for another tool, sent first by the JSON provider.</summary>
        public string? Opening { get; set; }

        /// <summary>The tool results one request really carried, oldest first. The script goes on whatever it is sent, so tests have to look.</summary>
        public List<string> Results(int request)
        {
            const string log = "QUOTED TOOL HISTORY (JSON):\n";
            var items = (JsonArray)JsonNode.Parse(native ? Prompts[request] : Prompts[request][(Prompts[request].LastIndexOf(log, StringComparison.Ordinal) + log.Length)..])!;
            return [.. items.Select(item => MeetingNativeToolTransport.Str(item![native ? "output" : "result"])).OfType<string>()];
        }
        string IMeetingTextGenerator.Provider => native ? "chatgpt" : "ollama";
        public string Model => "test";
        public bool SupportsNativeTools => native;

        private string? Next(bool named)
        {
            if (_next >= calls.Length) return null;
            var (action, key, value) = calls[_next++];
            var arguments = new JsonObject { ["action"] = action, ["key"] = key, ["value"] = value };
            if (named) arguments["tool"] = ChatSettingsCall.Name;
            return arguments.ToJsonString();
        }

        public Task<string> GenerateAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken)
        {
            // Muesli asks for a working note when a turn's own results take too much room.
            if (request.System.StartsWith("Write a short working note", StringComparison.Ordinal))
            {
                Notes.Add(request.User);
                return Task.FromResult("Looked at settings.");
            }
            Assert.False(native);
            Prompts.Add(request.System + request.User);
            if (Opening is { } opening)
            {
                Opening = null;
                return Task.FromResult(opening);
            }
            return Task.FromResult(Next(named: true) ?? Final);
        }

        public Task<MeetingNativeToolResponse> GenerateNativeAsync(MeetingNativeToolRequest request, CancellationToken cancellationToken)
        {
            Assert.True(native);
            Assert.Contains(request.Tools, tool => MeetingNativeToolTransport.Str(tool!["name"]) == ChatSettingsCall.Name);
            Prompts.Add(request.InputItems.ToJsonString(MeetingNativeToolTransport.Wire));
            if (!request.AllowTools || Next(named: false) is not { } arguments) return Task.FromResult(new MeetingNativeToolResponse([], [], Final));
            var id = RepeatId ? "call-1" : $"call-{_next}";
            var output = new JsonObject { ["type"] = "function_call", ["name"] = ChatSettingsCall.Name, ["call_id"] = id, ["arguments"] = arguments };
            return Task.FromResult(new MeetingNativeToolResponse([output], [new MeetingNativeToolCall(id, ChatSettingsCall.Name, arguments)], ""));
        }
    }

    /// <summary>Asks in a chat with nothing attached, or in one about saved meetings.</summary>
    private async Task<MeetingChatTurn> AskAsync(Provider provider, bool aboutMeetings = false, Func<ChatSettingsCall, CancellationToken, Task<string>>? run = null, bool steerable = false, CancellationToken cancellationToken = default)
    {
        var store = new MeetingChatStore(_persistence.Database);
        var catalog = Catalog();
        var engine = new MeetingChatEngine(store, new MeetingChatServices { Settings = run ?? ((call, token) => Task.FromResult(catalog.Execute(call, token))) });
        var scope = aboutMeetings ? MeetingChatScope.All : MeetingChatScopePolicy.Empty;
        var session = store.CreateSession(scope, "Chat", allowsRequestedMeetingDiscovery: !aboutMeetings);
        var turn = store.BeginTurn(session.Id, "Change my settings", scope, "test", "test", Guid.NewGuid(), skillRecentMeetingScope: MeetingChatScope.All);
        await engine.AnswerAsync(turn, provider, isDraft: false, control: steerable ? new ChatTurnControl(turn.AttemptId!.Value) : null, cancellationToken: cancellationToken);
        return store.Turns(session.Id).Single();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task AModelFindsInspectsAndChangesASetting(bool native, bool aboutMeetings)
    {
        var provider = new Provider(native, ("list", "microphone", null), ("get", "dictation_microphone", null), ("set", "dictation_microphone", Desk));
        var turn = await AskAsync(provider, aboutMeetings);
        Assert.Equal((MeetingChatTurnState.Completed, "Done."), (turn.State, turn.OriginalAnswer));
        Assert.Equal((Desk, 1), (_settings.MicrophoneName, _saves));
        // Each result reaches the model: names only after it asked for that setting, then the outcome.
        Assert.DoesNotContain("Desk Mic", provider.Prompts[1]);
        Assert.Contains("Desk Mic", provider.Prompts[2]);
        Assert.Contains("changed", provider.Prompts[3]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusedChangeIsExplainedToTheModelAndNothingIsSaved(bool native)
    {
        var provider = new Provider(native, ("set", "meetingSummaryProvider", "openai"), ("set", "dictation_model", "whisper-tiny-en"));
        await AskAsync(provider);
        Assert.Equal(0, _saves);
        Assert.Contains("only be changed in Settings", provider.Prompts[1]);
        Assert.Contains("Not changed", provider.Prompts[2]);
    }

    /// <summary>Every setting, found by its id, on both transports, with and without the control the app gives every answer.</summary>
    public static TheoryData<bool, bool, string, string, string, string, string> Sequences
    {
        get
        {
            var data = new TheoryData<bool, bool, string, string, string, string, string>();
            foreach (var native in new[] { true, false })
                foreach (var steerable in new[] { true, false })
                {
                    foreach (var row in Changes) data.Add(native, steerable, (string)row[0], (string)row[0], (string)row[1], (string)row[2], (string)row[3]);
                    foreach (var (search, id) in new[]
                             {
                                 ("microphone", "dictation_microphone"), ("microphone", "meeting_microphone"), ("model language", "model_language"), ("meeting model", "meeting_model"),
                                 ("dictation model", "dictation_model"), ("cleanup model", "cleanup_on_device_model"), ("meeting template", "meeting_template"), ("mute Zoom notifications", "muted_meeting_apps"),
                                 ("paste shortcut", "paste_shortcut"), ("script timeout", "meeting_hook_timeout"), ("all", "model_language"), ("all", "meeting_microphone")
                             })
                    {
                        var row = Changes.Single(change => (string)change[0] == id);
                        data.Add(native, steerable, search, id, (string)row[1], (string)row[2], (string)row[3]);
                    }
                }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Sequences))]
    public async Task FindInspectAndChangeInOneAnswerReachTheModelAndSaveOnce(bool native, bool steerable, string search, string id, string value, string expected, string fields)
    {
        var before = StartFromAnotherValue(id, value, fields);
        var catalog = Catalog();
        var returned = new List<string>();
        var provider = new Provider(native, ("list", search, null), ("get", id, null), ("set", id, value));
        var turn = await AskAsync(provider, steerable: steerable, run: (call, token) =>
        {
            returned.Add(catalog.Execute(call, token));
            return Task.FromResult(returned[^1]);
        });

        Assert.Equal(MeetingChatTurnState.Completed, turn.State);
        Assert.Equal((3, 4), (returned.Count, provider.Prompts.Count));
        Assert.All(provider.Prompts, prompt => Assert.DoesNotContain("budget_exhausted", prompt));
        // Each result reached the model whole, in the very next request, and no extra model call was spent on making room.
        for (var call = 0; call < 3; call++) Assert.Equal(returned[call], provider.Results(call + 1)[^1]);
        Assert.Empty(provider.Notes);
        if (!native) Assert.All(provider.Prompts, prompt => Assert.InRange(MeetingChatContextBudget.EstimateTokens(prompt), 1, 4_096));

        Assert.Contains(id, Listed(JsonNode.Parse(returned[0])!));
        var set = JsonNode.Parse(returned[2])!;
        Assert.Equal("changed", Str(set["outcome"]));
        Assert.Contains(expected, Str(set["value"]));
        Assert.Equal(1, _saves);
        Assert.Equal(fields.Split(','), Differences(before, _settings));
    }

    [Theory]
    [InlineData("microphone", "dictation_microphone", Desk)]
    [InlineData("dictation model", "dictation_model", Whisper)]
    [InlineData("meeting model", "meeting_model", Whisper)]
    [InlineData("template", "meeting_template", "Customer call 6")]
    [InlineData("model language", "model_language", Whisper + "=fr")]
    public async Task TheLongestListsOfChoicesStillFitASmallLocalModel(string search, string id, string value)
    {
        FillThePc();
        var provider = new Provider(false, ("list", search, null), ("get", id, null), ("set", id, "nonsense"), ("set", id, value));
        await AskAsync(provider, steerable: true);
        Assert.Equal(5, provider.Prompts.Count);
        Assert.All(provider.Prompts, prompt => Assert.DoesNotContain("budget_exhausted", prompt));
        Assert.Equal(Get(id)["options"]?.ToJsonString(), JsonNode.Parse(provider.Results(2)[^1])!["options"]?.ToJsonString());
        Assert.Contains("Not changed", provider.Results(3)[^1]);
        Assert.Equal("changed", Str(JsonNode.Parse(provider.Results(4)[^1])!["outcome"]));
        Assert.Equal(1, _saves);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoSettingsFromOneSearchAreBothChanged(bool native)
    {
        var provider = new Provider(native, ("list", "meeting", null), ("get", "meeting_microphone", null), ("set", "meeting_microphone", "Headset"), ("get", "meeting_model", null), ("set", "meeting_model", Whisper));
        await AskAsync(provider, steerable: true);
        Assert.All(provider.Prompts, prompt => Assert.DoesNotContain("budget_exhausted", prompt));
        Assert.Equal((6, 2, "Headset", Whisper), (provider.Prompts.Count, _saves, _settings.MeetingMicrophoneName, _settings.FinalMeetingModelId));
        // The search still names the second setting when the first is done, and the last request has both outcomes.
        Assert.Contains("meeting_model", provider.Results(3)[0]);
        Assert.Equal(["meeting_microphone", "meeting_model"], provider.Results(5).Select(result => JsonNode.Parse(result)!).Where(result => result["saved"] is not null).Select(result => Str(result["id"])));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoSettingsAreBothChangedWithAStreamingModelChosen(bool streamingReady)
    {
        _settings = _settings with { LiveMeetingModelId = StreamingModelCatalog.Nemotron35Id };
        _liveReady = streamingReady;
        var provider = new Provider(false, ("list", "meeting", null), ("get", "meeting_microphone", null), ("set", "meeting_microphone", "Headset"), ("get", "meeting_model", null), ("set", "meeting_model", Whisper));
        await AskAsync(provider, steerable: true);
        Assert.All(provider.Prompts, prompt => Assert.DoesNotContain("budget_exhausted", prompt));
        Assert.Equal((6, 2, "Headset", Whisper), (provider.Prompts.Count, _saves, _settings.MeetingMicrophoneName, _settings.FinalMeetingModelId));
        Assert.Equal(Str(Get("meeting_model")["effective"]), Str(JsonNode.Parse(provider.Results(5)[^1])!["effective"]));
    }

    [Fact]
    public async Task MakingRoomKeepsEverythingElseTheModelWasTold()
    {
        var provider = new Provider(false, ("list", "meeting model", null), ("get", "meeting_model", null), ("set", "meeting_model", Whisper))
        {
            Opening = """{"tool":"search_history","kind":"dictation","query":"budget","title":null,"limit":null,"from":null,"until":null,"cursor":null,"app":null}"""
        };
        await AskAsync(provider);
        Assert.Equal((5, 1), (provider.Prompts.Count, _saves));
        Assert.All(provider.Prompts, prompt =>
        {
            Assert.DoesNotContain("budget_exhausted", prompt);
            Assert.Contains(ChatSettingsCall.Guidance, prompt);
            Assert.Contains("USER QUESTION:\nChange my settings", prompt.ReplaceLineEndings("\n"));
        });
        // The other tool's result is unchanged. Only the search was shortened, to the ids it found.
        Assert.Equal(provider.Results(1)[0], provider.Results(4)[0]);
        Assert.Contains("Shortened", provider.Results(4)[1]);
        Assert.Contains("live_transcript", provider.Results(4)[1]);
        Assert.Contains("Find settings", provider.Prompts[4]);
    }

    [Fact]
    public async Task AModelWithRoomKeepsEveryResultWhole()
    {
        var provider = new Provider(false, ("list", "meeting model", null), ("get", "model_language", null), ("set", "model_language", Whisper + "=fr")) { ChatContextTokens = 32_768 };
        await AskAsync(provider);
        Assert.Equal([provider.Results(1)[0], provider.Results(2)[1], provider.Results(3)[2]], provider.Results(3));
    }

    [Fact]
    public void ARefusalKeepsWhatOnlyTheEarlierAnswerSaid()
    {
        var get = Get("dictation_model").ToJsonString();
        string Shorten(params string[] later) => ChatSettingsHistory.Shorten(new(ChatSettingsAction.Get, "dictation_model"), get, later);
        var kept = JsonNode.Parse(Shorten(Set("dictation_model", "whisper-tiny-en").ToJsonString()))!;
        Assert.Null(kept["options"]);
        Assert.Equal("parakeet-v3", Str(kept["effective"]));
        var missing = Assert.Single((JsonArray)kept["unavailable"]!)!;
        Assert.Contains("download it in Models", Str(missing["reason"]));
        Assert.Equal(Strings(Assert.Single((JsonArray)Get("dictation_model")["unavailable"]!)!["choices"]), Strings(missing["choices"]));

        // Another setting, a search, an unknown id or no result at all replaces nothing.
        Assert.Equal(get, Shorten(Get("theme").ToJsonString(), Run(ChatSettingsAction.List, "dictation model").ToJsonString(), Get("private_mode").ToJsonString(), "not json"));
        Assert.Equal(get, Shorten());
        var set = Set("theme", "dark").ToJsonString();
        Assert.Equal(set, ChatSettingsHistory.Shorten(new(ChatSettingsAction.Set, "theme", "dark"), set, [Set("theme", "system").ToJsonString()]));
    }

    [Fact]
    public async Task ASavedChangeIsReportedEvenWhenItsResultDoesNotFit()
    {
        var provider = new Provider(false, ("set", "theme", "dark"));
        await AskAsync(provider, aboutMeetings: true, run: (_, _) => Task.FromResult(new JsonObject { ["id"] = "theme", ["saved"] = true, ["outcome"] = "changed", ["label"] = new string('x', 20_000) }.ToJsonString()));
        Assert.StartsWith("budget_exhausted", provider.Results(1)[0]);
        Assert.Contains("\"outcome\":\"changed\"", provider.Prompts[1]);
    }

    [Fact]
    public async Task EveryAnswerFitsASmallLocalModel()
    {
        // The JSON provider here has the 8K context Muesli assumes for a local model it knows nothing about.
        foreach (var change in Changes)
        {
            var (id, value) = ((string)change[0], (string)change[1]);
            foreach (var (action, sent) in new[] { ("get", (string?)null), ("set", value), ("set", "nonsense") })
            {
                var provider = new Provider(false, (action, id, sent));
                await AskAsync(provider);
                Assert.Equal(2, provider.Prompts.Count);
                Assert.False(provider.Prompts[1].Contains("budget_exhausted"), $"{action} {id}");
            }
        }
    }

    [Fact]
    public async Task ARepeatedNativeCallNeverSavesTwice()
    {
        var again = new Provider(true, ("set", "theme", "dark"), ("set", "theme", "dark"));
        await AskAsync(again);
        Assert.Equal(("dark", 1), (_settings.Theme, _saves));
        Assert.Contains("unchanged", again.Prompts[2]);
        // A replayed call id is a protocol error and is not run at all.
        await Assert.ThrowsAnyAsync<Exception>(() => AskAsync(new Provider(true, ("set", "accent_color", "blue"), ("set", "accent_color", "red")) { RepeatId = true }));
        Assert.Equal(("2563eb", 2), (_settings.RecordingColorHex, _saves));
    }

    [Fact]
    public async Task ARepeatedJsonCallNeverRunsTwice()
    {
        var turn = await AskAsync(new Provider(false, ("set", "theme", "dark"), ("set", "theme", "dark")));
        Assert.Equal(MeetingChatTurnState.Completed, turn.State);
        Assert.Equal(("dark", 1), (_settings.Theme, _saves));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoppingTheAnswerBeforeTheChangeSavesNothing(bool native)
    {
        using var stop = new CancellationTokenSource();
        var catalog = Catalog();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AskAsync(new Provider(native, ("set", "theme", "dark")), run: (call, token) =>
        {
            stop.Cancel();
            return Task.FromResult(catalog.Execute(call, token));
        }, cancellationToken: stop.Token));
        Assert.Equal(0, _saves);
    }

    [Theory]
    [InlineData("""{"tool":"muesli_settings","action":"set","key":"theme","value":"dark","confirmed":true}""")]
    [InlineData("""{"tool":"muesli_settings","action":"set","key":"theme","value":null}""")]
    [InlineData("""{"tool":"muesli_settings","action":"get","key":"theme","value":"dark"}""")]
    [InlineData("""{"tool":"muesli_settings","action":"reset","key":"theme","value":null}""")]
    [InlineData("""{"tool":"muesli_settings","action":"set","key":"activation_delay_ms","value":375}""")]
    [InlineData("""{"tool":"muesli_settings","action":"list","key":"  ","value":null}""")]
    public void AForgedOrMalformedRequestIsNotATypedCall(string json) => Assert.Throws<MeetingChatHarnessException>(() => MeetingChatClient.ParseToolCall(json));
}
