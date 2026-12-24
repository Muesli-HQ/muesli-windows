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
        Assert.Equal(firstLine, OnboardingPresentation.TestPrompt("Right Ctrl", "Parakeet v3", modelReady, downloading).Split('\n')[0]);

    [Fact]
    public void The_last_step_only_says_all_set_when_it_is()
    {
        Assert.Equal("You're all set", OnboardingPresentation.ReadyHeading(everythingReady: true).Title);
        Assert.Equal("Almost there", OnboardingPresentation.ReadyHeading(everythingReady: false).Title);
    }
}
