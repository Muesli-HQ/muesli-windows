using System.Text.Json.Nodes;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Chat;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.Tests;

/// <summary>
/// One settings context for every surface: a change edits its own field of the latest settings, and
/// its observers apply live effects once, wherever the change came from.
/// </summary>
public sealed class SettingsLiveChangeTests : IDisposable
{
    private readonly TestDirectory _directory = new();
    private readonly WinUiLibraryContext _library;
    private readonly WinUiSettingsContext _settings;
    private int _saves;

    public SettingsLiveChangeTests()
    {
        _library = new WinUiLibraryContext(MuesliProfilePaths.Isolated(_directory.Path));
        _settings = new WinUiSettingsContext(_library, new InMemorySecretStore());
        _settings.Changed += (_, _) => _saves++;
    }

    public void Dispose()
    {
        _library.Dispose();
        _directory.Dispose();
    }

    private MuesliSettings OnDisk() => new WinUiSettingsContext(_library, new InMemorySecretStore()).Load();

    [Fact]
    public void An_update_that_changes_nothing_writes_and_raises_nothing()
    {
        _settings.Update(settings => settings with { Theme = "light" });
        var written = File.GetLastWriteTimeUtc(_library.Profile.SettingsPath);
        _saves = 0;

        var result = _settings.Update(settings => settings with { Theme = "light" });

        Assert.Same(_settings.Load(), result);
        Assert.Equal(0, _saves);
        Assert.Equal(written, File.GetLastWriteTimeUtc(_library.Profile.SettingsPath));
    }

    [Fact]
    public void Updates_to_different_settings_at_the_same_time_all_survive()
    {
        using var start = new ManualResetEventSlim();
        Func<MuesliSettings, MuesliSettings>[] changes =
        [
            settings => settings with { Theme = "light" },
            settings => settings with { UserName = "Ada" },
            settings => settings with { HotkeyTriggerThresholdMs = 275 },
            settings => settings with { IndicatorStyle = "minimal" },
            settings => settings with { RecordingColorHex = "ef4444" }
        ];
        var writers = changes.Select(change => Task.Run(() => { start.Wait(); _settings.Update(change); })).ToArray();
        start.Set();
        Task.WhenAll(writers).GetAwaiter().GetResult();

        var saved = OnDisk();
        Assert.Equal(("light", "Ada", 275, "minimal", "ef4444"),
            (saved.Theme, saved.UserName, saved.HotkeyTriggerThresholdMs, saved.IndicatorStyle, saved.RecordingColorHex));
    }

    [Fact]
    public void An_observer_may_save_from_the_change_it_is_told_about()
    {
        _settings.Changed += (_, settings) =>
        {
            if (settings.Theme == "light") _settings.Update(latest => latest with { UserName = "Ada" });
        };

        _settings.Update(settings => settings with { Theme = "light" });

        Assert.Equal(("light", "Ada"), (OnDisk().Theme, OnDisk().UserName));
    }

    public static TheoryData<string, string> ChatSettings => new()
    {
        { "theme", "light" },
        { "open_dashboard_on_launch", "" },
        { "sound_effects", "" },
        { "floating_indicator", "" },
        { "indicator_style", "minimal" },
        { "indicator_hotkey_hint", "" },
        { "live_waveform_on_hover", "" },
        { "recording_mode", DictationRecordingModes.PressToToggle },
        { "double_tap_dictation", "" },
        { "activation_delay_ms", "275" },
        { "paste_shortcut", PasteShortcuts.All[^1] },
        { "dictation_output", DictationOutputModes.VoiceNote },
        { "remove_filler_words", "" },
        { "pause_media_while_dictating", "" },
        { "mute_audio_while_dictating", "" },
        { "meeting_detection", "" },
        { "share_usage_analytics", "" },
        { "recording_policy", MeetingRecordingSavePolicies.Always },
        { "export_content", "transcript" },
        { "summary_ollama_model", "qwen3:8b" }
    };

    /// <summary>
    /// Each preference Chat can change reaches the observers once and survives a restart. An empty
    /// value means the opposite of the current one.
    /// </summary>
    [Theory]
    [MemberData(nameof(ChatSettings))]
    public void A_setting_changed_through_chat_is_observed_once_and_persists(string id, string value)
    {
        _settings.Update(settings => settings with { Hotkey = "Ctrl+Shift+F9", UserName = "Ada" });
        var chat = new ChatSettingsCatalog(_settings.Load, _settings.Save, new ChatSettingsHost
        {
            Confirm = (_, _) => Task.FromResult(true), InspectModel = (_, _, _) => Task.FromResult(new ChatModelCheck())
        });
        string Read(ChatSettingsCatalog catalog) =>
            JsonNode.Parse(catalog.Execute(new ChatSettingsCall(ChatSettingsAction.Get, id)))!["value"]!.GetValue<string>();
        var before = Read(chat);
        if (value.Length == 0) value = before == "true" ? "false" : "true";
        Assert.NotEqual(before, value);
        MuesliSettings? observed = null;
        _settings.Changed += (_, settings) => observed = settings;
        _saves = 0;

        var reply = JsonNode.Parse(chat.Execute(new ChatSettingsCall(ChatSettingsAction.Set, id, value)))!;

        Assert.Equal(value, reply["value"]!.GetValue<string>());
        Assert.Equal(1, _saves);
        Assert.Same(_settings.Load(), observed);
        Assert.Equal(value, Read(new ChatSettingsCatalog(OnDisk, _ => { })));
        Assert.Equal("Ada", OnDisk().UserName);
    }

    [Fact]
    public void The_meeting_detector_starts_and_stops_once_per_change_of_its_setting()
    {
        var calls = new List<string>();
        var detector = new MeetingDetectionSwitch(() => calls.Add("start"), () => calls.Add("stop"));
        _settings.Update(settings => settings with { AutoMeetingDetectionEnabled = true });
        detector.Apply(_settings.Load().AutoMeetingDetectionEnabled);
        _settings.Changed += (_, settings) => detector.Apply(settings.AutoMeetingDetectionEnabled);
        Assert.Equal(["start"], calls);

        _settings.Update(settings => settings with { Theme = "light" });
        _settings.Save(_settings.Load() with { UserName = "Ada" });
        Assert.Equal(["start"], calls);

        _settings.Update(settings => settings with { AutoMeetingDetectionEnabled = false });
        _settings.Update(settings => settings with { Theme = "dark" });
        Assert.Equal(["start", "stop"], calls);

        _settings.Update(settings => settings with { AutoMeetingDetectionEnabled = true });
        Assert.Equal(["start", "stop", "start"], calls);
    }

    [Fact]
    public void A_detector_that_is_off_at_startup_is_left_alone_and_one_that_failed_to_start_is_tried_again()
    {
        var starts = 0;
        var stops = 0;
        var detector = new MeetingDetectionSwitch(
            () => { if (++starts == 1) throw new InvalidOperationException("Not ready."); },
            () => stops++);

        detector.Apply(false);
        Assert.Equal((0, 0), (starts, stops));

        Assert.Throws<InvalidOperationException>(() => detector.Apply(true));
        detector.Apply(true);
        detector.Apply(true);
        Assert.Equal((2, 0), (starts, stops));
    }
}
