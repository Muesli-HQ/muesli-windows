using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Shell;
using Xunit;

namespace Muesli.Windows.Tests;

public sealed class OnboardingPresentationTests
{
    [Theory]
    [InlineData(OnboardingSteps.Welcome, "", false, false, false)]
    [InlineData(OnboardingSteps.Welcome, "  ", true, true, false)]
    [InlineData(OnboardingSteps.Welcome, "Alex", false, false, true)]
    [InlineData(OnboardingSteps.Model, "Alex", false, false, true)]
    [InlineData(OnboardingSteps.Shortcut, "Alex", false, false, true)]
    [InlineData(OnboardingSteps.Microphone, "Alex", false, false, true)]
    [InlineData(OnboardingSteps.Test, "Alex", false, true, false)]
    [InlineData(OnboardingSteps.Test, "Alex", true, false, true)]
    [InlineData(OnboardingSteps.Summaries, "Alex", true, false, false)]
    [InlineData(OnboardingSteps.Summaries, "Alex", false, true, true)]
    public void Continue_waits_for_what_the_step_asks_for(int step, string name, bool testPassed, bool summariesReady, bool expected) =>
        Assert.Equal(expected, OnboardingPresentation.CanContinue(step, name, testPassed, summariesReady));

    [Theory]
    [InlineData(OnboardingSteps.Welcome, false, false, OnboardingSecondaryAction.SetUpLater)]
    [InlineData(OnboardingSteps.Microphone, false, false, OnboardingSecondaryAction.SetUpLater)]
    [InlineData(OnboardingSteps.Test, false, false, OnboardingSecondaryAction.Skip)]
    [InlineData(OnboardingSteps.Test, true, false, OnboardingSecondaryAction.None)]
    [InlineData(OnboardingSteps.Summaries, true, false, OnboardingSecondaryAction.Skip)]
    [InlineData(OnboardingSteps.Ready, true, false, OnboardingSecondaryAction.SetUpLater)]
    [InlineData(OnboardingSteps.Ready, true, true, OnboardingSecondaryAction.None)]
    public void Every_step_that_can_block_has_a_way_past_it(int step, bool testPassed, bool everythingReady, OnboardingSecondaryAction expected) =>
        Assert.Equal(expected, OnboardingPresentation.SecondaryAction(step, testPassed, everythingReady));

    [Fact]
    public void A_summary_provider_is_ready_once_it_can_answer()
    {
        foreach (var provider in SummaryProviderDisclosure.Available)
        {
            var signsIn = provider.Id is SummaryProviderDisclosure.ChatGpt or SummaryProviderDisclosure.ClaudeCode;
            Assert.Equal(
                !provider.RequiresApiKey && !signsIn,
                OnboardingPresentation.SummariesReady(provider.Id, hasApiKey: false, chatGptSignedIn: false, claudeCodeSignedIn: false));
            Assert.True(OnboardingPresentation.SummariesReady(provider.Id, hasApiKey: true, chatGptSignedIn: true, claudeCodeSignedIn: true));
        }
    }

    [Fact]
    public void Every_key_offered_in_setup_is_a_shortcut_the_app_can_listen_for()
    {
        foreach (var key in OnboardingPresentation.ModifierKeys.Concat(OnboardingPresentation.FunctionKeys))
        {
            Assert.Equal(key, HotkeyGestureParser.Parse(key).DisplayName);
            Assert.True(OnboardingPresentation.IsListedKey(key));
        }
        Assert.False(OnboardingPresentation.IsListedKey("Ctrl+Shift+Space"));
        Assert.False(OnboardingPresentation.IsListedKey("F13"));
    }

    [Theory]
    [InlineData("F8", false, "Choose one key to hold while you speak. Release it to finish.")]
    [InlineData("Ctrl+Shift+Space", false, "Hold your shortcut to dictate, or choose a single key below.")]
    [InlineData("F8", true, "Press and release your shortcut keys. Esc cancels.")]
    public void The_shortcut_step_says_what_to_do_next(string hotkey, bool recording, string expected) =>
        Assert.Equal(expected, OnboardingPresentation.ShortcutPrompt(hotkey, recording));

    [Theory]
    [InlineData(true, false, "Hold Right Ctrl and say something, then release.")]
    [InlineData(false, true, "Preparing Parakeet v3 for your first test.")]
    [InlineData(false, false, "The test needs Parakeet v3.")]
    public void The_test_step_names_what_it_is_waiting_for(bool modelReady, bool downloading, string firstLine) =>
        Assert.Equal(firstLine, OnboardingPresentation.TestPrompt("Right Ctrl", "Parakeet v3", modelReady, downloading, voiceNotesOnly: false).Split('\n')[0]);

    [Fact]
    public void Setup_for_voice_notes_tests_a_voice_note()
    {
        Assert.Equal("Test Voice Note", OnboardingPresentation.TestTitle(voiceNotesOnly: true));
        Assert.Equal("Test Dictation", OnboardingPresentation.TestTitle(voiceNotesOnly: false));
        Assert.StartsWith("Hold F8 to record a voice note, then release.",
            OnboardingPresentation.TestPrompt("F8", "Parakeet v3", modelReady: true, downloading: false, voiceNotesOnly: true), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(OnboardingUseCases.VoiceNotes, DictationOutputModes.Paste, DictationOutputModes.VoiceNote)]
    [InlineData("voice_notes_and_meetings", DictationOutputModes.Paste, DictationOutputModes.VoiceNote)]
    [InlineData(OnboardingUseCases.Everything, DictationOutputModes.VoiceNote, DictationOutputModes.Paste)]
    [InlineData(OnboardingUseCases.Dictation, DictationOutputModes.VoiceNote, DictationOutputModes.Paste)]
    [InlineData(OnboardingUseCases.Meetings, DictationOutputModes.VoiceNote, DictationOutputModes.VoiceNote)]
    public void Finishing_setup_makes_the_shortcut_do_what_was_chosen(string useCase, string before, string after)
    {
        var finished = OnboardingSettings.Finish(new MuesliSettings { OnboardingUseCase = useCase, DictationOutputMode = before });

        Assert.True(finished.OnboardingCompleted);
        Assert.Equal(after, finished.DictationOutputMode);
    }

    [Theory]
    [InlineData(null, true, SummaryProviderDisclosure.ChatGpt)]
    [InlineData(SummaryProviderDisclosure.Local, true, SummaryProviderDisclosure.ChatGpt)]
    [InlineData(SummaryProviderDisclosure.LmStudio, true, SummaryProviderDisclosure.ChatGpt)]
    [InlineData(SummaryProviderDisclosure.Ollama, false, SummaryProviderDisclosure.Ollama)]
    [InlineData(SummaryProviderDisclosure.ClaudeCode, true, SummaryProviderDisclosure.ClaudeCode)]
    [InlineData(SummaryProviderDisclosure.ClaudeCode, false, SummaryProviderDisclosure.ChatGpt)]
    public void The_summary_step_opens_on_the_saved_provider_when_it_has_a_tab(string? saved, bool claudeCodeInstalled, string tab)
    {
        Assert.Equal(tab, OnboardingPresentation.SummaryTab(saved, claudeCodeInstalled));

        var window = File.ReadAllText(TestRepositoryLayout.Combine("windows-native", "Muesli.Windows.WinUI", "OnboardingWindow.xaml"));
        Assert.All(OnboardingPresentation.SummaryTabs, id => Assert.Contains($"Tag=\"{id}\"", window, StringComparison.Ordinal));
    }

    [Fact]
    public void The_last_step_only_says_all_set_when_it_is()
    {
        Assert.Equal("You're all set", OnboardingPresentation.ReadyHeading(everythingReady: true).Title);
        Assert.Equal("Almost there", OnboardingPresentation.ReadyHeading(everythingReady: false).Title);
    }
}
