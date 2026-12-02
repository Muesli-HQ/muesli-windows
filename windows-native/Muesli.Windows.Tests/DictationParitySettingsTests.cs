using System.IO;
using Muesli.Windows.Services;
using Xunit;

namespace Muesli.Windows.Tests;

/// <summary>Dictation parity, round two: settings, microphones, dictionary, audio quieting and the tray.</summary>
public sealed class DictationParitySettingsTests
{
    [Fact]
    public void A_schema_14_file_keeps_its_behaviour_after_the_upgrade()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "windows-settings.json");
        File.WriteAllText(path, "{ \"SchemaVersion\": 14, \"MicrophoneName\": \"Yeti Nano\" }");
        var store = new SettingsStore(path, new InMemorySecretStore());

        var settings = store.Load();

        // Meetings keep recording from the microphone they used before the split.
        Assert.Equal("Yeti Nano", settings.MicrophoneName);
        Assert.Equal("Yeti Nano", settings.MeetingMicrophoneName);
        Assert.True(settings.EnablePushToTalk);
        Assert.True(settings.ShowHotkeyOnFloatingIndicator);
        Assert.False(settings.PauseMediaDuringDictation);
        Assert.False(settings.MuteSystemAudioDuringDictation);
        Assert.Equal(DictationOutputModes.Paste, settings.DictationOutputMode);
        Assert.Equal(MuesliSettings.CurrentSchemaVersion, settings.SchemaVersion);
    }

    [Fact]
    public void An_automatic_meeting_microphone_stays_automatic_beside_a_chosen_dictation_microphone()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "windows-settings.json");
        var store = new SettingsStore(path, new InMemorySecretStore());
        store.Save(store.Load() with { MicrophoneName = "Yeti Nano", MeetingMicrophoneName = "" });

        var reloaded = new SettingsStore(path, new InMemorySecretStore()).Load();

        Assert.Equal("Yeti Nano", reloaded.MicrophoneName);
        Assert.Equal("", reloaded.MeetingMicrophoneName);
        Assert.Null(MicrophoneChoices.Normalize(reloaded.MeetingMicrophoneName));
    }

    [Fact]
    public void A_new_install_uses_automatic_for_both_microphones()
    {
        using var directory = new TempDirectory();
        var settings = new SettingsStore(Path.Combine(directory.Path, "windows-settings.json"), new InMemorySecretStore()).Load();

        Assert.Null(settings.MicrophoneName);
        Assert.Equal("", settings.MeetingMicrophoneName);
    }

    [Fact]
    public void The_windows_default_row_is_automatic_and_listed_once()
    {
        Assert.Null(MicrophoneChoices.Normalize(MicrophoneChoices.SystemDefault));
        Assert.Null(MicrophoneChoices.Normalize("Automatic"));
        Assert.Null(MicrophoneChoices.Normalize("  "));
        Assert.Equal("Yeti Nano", MicrophoneChoices.Normalize(" Yeti Nano "));
        Assert.Equal(
            ["Automatic", "Yeti Nano", "Laptop mic"],
            MicrophoneChoices.PickerRows([MicrophoneChoices.SystemDefault, "Yeti Nano", "Laptop mic", "yeti nano"]));
        Assert.Equal("Automatic", MicrophoneChoices.PickerRow(MicrophoneChoices.SystemDefault));
        Assert.Equal(AudioCaptureService.SystemDefaultMicrophone, MicrophoneChoices.SystemDefault);
    }

    [Fact]
    public void Output_mode_only_recognizes_voice_notes()
    {
        Assert.Equal(DictationOutputModes.VoiceNote, DictationOutputModes.Normalize(" Voice_Note "));
        Assert.Equal(DictationOutputModes.Paste, DictationOutputModes.Normalize(null));
        Assert.Equal(DictationOutputModes.Paste, DictationOutputModes.Normalize("type"));
        Assert.True(DictationOutputModes.IsVoiceNote(new MuesliSettings { DictationOutputMode = "voice_note" }));
    }

    [Fact]
    public void A_dictionary_word_with_no_replacement_corrects_near_misses_to_itself()
    {
        var entries = new[] { new DictionaryEntryRecord { Phrase = "Kubernetes", Replacement = "" } };

        Assert.Equal("Deploy it to Kubernetes today", DictionaryCorrectionService.Apply("Deploy it to Kubernetis today", entries));
        Assert.Equal("Deploy it to Kubernetes today", DictionaryCorrectionService.Apply("Deploy it to kubernetes today", entries));
        Assert.Equal("Nothing to fix here", DictionaryCorrectionService.Apply("Nothing to fix here", entries));
    }

    [Theory]
    [InlineData("C++")]
    [InlineData("C#")]
    [InlineData(".NET")]
    public void A_vocabulary_word_with_punctuation_never_rewrites_its_plain_prefix(string phrase)
    {
        var entries = new[] { new DictionaryEntryRecord { Phrase = phrase, Replacement = "" } };

        Assert.Equal("I wrote it in C and net", DictionaryCorrectionService.Apply("I wrote it in C and net", entries));
    }

    [Fact]
    public void Quieting_pauses_and_mutes_then_restores_only_what_it_changed()
    {
        var media = new FakeMedia { Playing = ["spotify"] };
        var output = new FakeOutput();
        var quieting = new DictationAudioQuieting(media, output);

        quieting.BeginAsync(pauseMedia: true, muteOutput: true, meetingActive: false).GetAwaiter().GetResult();
        Assert.Equal(["spotify"], media.Paused);
        Assert.True(output.Muted);

        // A second start while still quiet changes nothing more.
        quieting.BeginAsync(true, true, false).GetAwaiter().GetResult();
        Assert.Equal(1, media.PauseCalls);
        Assert.Equal(1, output.MuteCalls);

        quieting.RestoreAsync().GetAwaiter().GetResult();
        Assert.Equal(["spotify"], media.Resumed);
        Assert.False(output.Muted);

        // Nothing is left to put back.
        quieting.RestoreAsync().GetAwaiter().GetResult();
        Assert.Single(media.Resumed);
        Assert.Equal(1, output.RestoreCalls);
    }

    [Fact]
    public void Quieting_leaves_an_already_muted_device_muted()
    {
        var output = new FakeOutput { Muted = true };
        var quieting = new DictationAudioQuieting(null, output);

        quieting.BeginAsync(false, true, false).GetAwaiter().GetResult();
        quieting.RestoreAsync().GetAwaiter().GetResult();

        Assert.True(output.Muted);
        Assert.Equal(0, output.RestoreCalls);
    }

    [Fact]
    public void A_failed_unmute_is_retried_by_the_next_restore()
    {
        var output = new FakeOutput { FailRestores = 1 };
        var quieting = new DictationAudioQuieting(null, output, (_, _) => { });

        quieting.BeginAsync(false, true, false).GetAwaiter().GetResult();
        quieting.RestoreAsync().GetAwaiter().GetResult();
        Assert.True(output.Muted);

        quieting.RestoreAsync().GetAwaiter().GetResult();
        Assert.False(output.Muted);
        Assert.Equal(2, output.RestoreCalls);
    }

    [Theory]
    [InlineData(true, false)] // a meeting is recording that audio on purpose
    [InlineData(false, true)] // nothing on headphones reaches the microphone
    public void Quieting_does_nothing_during_meetings_or_on_headphones(bool meetingActive, bool headphones)
    {
        var media = new FakeMedia { Playing = ["spotify"] };
        var output = new FakeOutput { Headphones = headphones };
        var quieting = new DictationAudioQuieting(media, output);

        quieting.BeginAsync(true, true, meetingActive).GetAwaiter().GetResult();

        Assert.Equal(0, media.PauseCalls);
        Assert.False(output.Muted);
    }

    [Fact]
    public void Quieting_survives_a_failing_adapter_and_reports_it()
    {
        var reports = new List<string>();
        var quieting = new DictationAudioQuieting(new FakeMedia { Throw = true }, new FakeOutput(), (message, _) => reports.Add(message));

        quieting.BeginAsync(true, true, false).GetAwaiter().GetResult();
        quieting.RestoreAsync().GetAwaiter().GetResult();

        Assert.Contains(reports, report => report.Contains("pause media", StringComparison.Ordinal));
    }

    [Fact]
    public void Recent_dictation_labels_fit_one_menu_line()
    {
        Assert.Equal("Short note", TrayMenuModel.RecentDictationLabel("Short\nnote"));
        Assert.Equal("Fish && chips", TrayMenuModel.RecentDictationLabel("Fish & chips"));
        var label = TrayMenuModel.RecentDictationLabel(new string('a', 80));
        Assert.Equal(54, label.Length);
        Assert.EndsWith("…", label, StringComparison.Ordinal);
    }

    [Fact]
    public void The_tray_lists_recent_dictations_above_the_pages_when_asked()
    {
        var entries = TrayMenuModel.Build(false, false, false, false, false, showRecentDictations: true);
        var labels = entries.Select(entry => entry.IsSeparator ? "-" : entry.Label).ToArray();

        Assert.Equal(["-", "Recent dictations", "Dictations"], labels.Skip(3).Take(3));
    }

    private sealed class FakeMedia : IMediaPlaybackControl
    {
        public List<string> Playing { get; init; } = [];
        public List<string> Paused { get; } = [];
        public List<string> Resumed { get; } = [];
        public int PauseCalls { get; private set; }
        public bool Throw { get; init; }

        public Task<IReadOnlyList<object>> PausePlayingAsync()
        {
            PauseCalls++;
            if (Throw) throw new InvalidOperationException("no media service");
            Paused.AddRange(Playing);
            return Task.FromResult<IReadOnlyList<object>>(Playing.Cast<object>().ToList());
        }

        public Task ResumeAsync(IReadOnlyList<object> paused)
        {
            Resumed.AddRange(paused.Cast<string>());
            return Task.CompletedTask;
        }
    }

    private sealed class FakeOutput : ISystemOutputMute
    {
        public bool Muted { get; set; }
        public bool Headphones { get; init; }
        public int MuteCalls { get; private set; }
        public int RestoreCalls { get; private set; }

        public bool IsHeadphoneOutput() => Headphones;

        public object? Mute()
        {
            MuteCalls++;
            if (Muted) return null;
            Muted = true;
            return "speakers";
        }

        public int FailRestores { get; set; }

        public void Restore(object token)
        {
            RestoreCalls++;
            if (FailRestores-- > 0) throw new InvalidOperationException("endpoint gone");
            Muted = false;
        }
    }
}
