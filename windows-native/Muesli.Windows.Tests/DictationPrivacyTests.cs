using Muesli.Windows.Core.Services;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

/// <summary>macOS "Privacy mode" for dictation: pasted, not saved, no audio, no suggestions.</summary>
public sealed class DictationPrivacyTests
{
    [Fact]
    public void Off_by_default()
    {
        Assert.False(new MuesliSettings().PrivateMode);
        Assert.False(SettingsStore.NormalizeAfterDeserialization(new MuesliSettings()).PrivateMode);
    }

    [Fact]
    public void A_private_paste_returns_the_pill_to_idle_like_any_inserted_dictation()
    {
        Assert.Equal(FloatingIndicatorState.Idle,
            FloatingIndicatorStateClassifier.Classify(DictationPrivacy.InsertedStatus, isRecording: false, isTranscribing: false));
        Assert.Equal(FloatingIndicatorStateClassifier.Classify("Dictation inserted", false, false),
            FloatingIndicatorStateClassifier.Classify(DictationPrivacy.InsertedStatus, false, false));
    }

    [Fact]
    public void The_switch_lives_on_the_timeline_as_on_macos()
    {
        var timeline = File.ReadAllText(TestRepositoryLayout.Combine("windows-native", "Muesli.Windows.WinUI", "Pages", "TimelinePage.xaml"));
        var settings = File.ReadAllText(TestRepositoryLayout.Combine("windows-native", "Muesli.Windows.WinUI", "Pages", "SettingsPage.xaml"));
        Assert.Contains("PrivacyModeToggle", timeline, StringComparison.Ordinal);
        Assert.DoesNotContain("PrivacyModeToggle", settings, StringComparison.Ordinal);
    }

    [Fact]
    public void Turning_the_mode_on_stops_watching_the_last_dictation()
    {
        var prompts = File.ReadAllText(TestRepositoryLayout.Combine("windows-native", "Muesli.Windows.WinUI", "Services", "DictionarySuggestionPrompts.cs"));

        Assert.Contains("if (settings.PrivateMode) _monitor.Cancel();", prompts, StringComparison.Ordinal);
    }

    // Parakeet reads the kept copy for as long as it transcribes, also after Escape. Without delete
    // sharing a cancelled private dictation could not remove its audio.
    [Fact]
    public void Parakeet_does_not_block_removing_the_audio_it_is_reading()
    {
        var client = File.ReadAllText(TestRepositoryLayout.Combine("windows-native", "Muesli.Windows.Core", "Services", "NativeParakeetClient.cs"));

        Assert.Contains("new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)", client, StringComparison.Ordinal);
    }
}
