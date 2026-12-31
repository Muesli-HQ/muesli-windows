using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

/// <summary>When setup offers "Bring your setup over", and how it resumes there.</summary>
public sealed class OnboardingImportStepTests
{
    [Theory]
    [InlineData(OnboardingUseCases.Dictation, new[] { 0, 1, 2, 3, 4, 7, 6 })]
    [InlineData(OnboardingUseCases.Meetings, new[] { 0, 1, 3, 7, 5, 6 })]
    [InlineData(OnboardingUseCases.Everything, new[] { 0, 1, 2, 3, 4, 7, 5, 6 })]
    public void The_import_step_follows_the_dictation_test_or_the_microphone(string useCase, int[] expected)
    {
        Assert.Equal(expected, OnboardingUseCases.Steps(useCase, includeImport: true));
        Assert.DoesNotContain(OnboardingSteps.Import, OnboardingUseCases.Steps(useCase));
    }

    [Theory]
    [InlineData(OnboardingUseCases.Dictation, OnboardingSteps.Ready)]
    [InlineData(OnboardingUseCases.Meetings, OnboardingSteps.Summaries)]
    [InlineData(OnboardingUseCases.Everything, OnboardingSteps.Summaries)]
    public void Resuming_after_the_source_is_gone_goes_on_to_the_next_step(string useCase, int next)
    {
        Assert.Equal(next, OnboardingUseCases.Normalize(OnboardingSteps.Import, useCase));
        Assert.Equal(OnboardingSteps.Import, OnboardingUseCases.Normalize(OnboardingSteps.Import, useCase, includeImport: true));
    }

    [Fact]
    public void Leaving_out_the_dictation_test_resumes_on_the_import_step() =>
        Assert.Equal(OnboardingSteps.Import, OnboardingUseCases.Normalize(OnboardingSteps.Test, OnboardingUseCases.Meetings, includeImport: true));

    [Theory]
    [InlineData(OnboardingSteps.Import, OnboardingSteps.Import)]
    [InlineData(OnboardingSteps.Test, OnboardingSteps.Test)]
    [InlineData(-3, OnboardingSteps.Welcome)]
    [InlineData(99, OnboardingSteps.Ready)]
    public void Saved_progress_reopens_a_step_that_exists(int saved, int reopened)
    {
        using var directory = new TestDirectory();
        var path = directory.File("progress.json");
        new OnboardingProgressStore(path).Save(new OnboardingProgress { Step = saved, HotkeyVerified = true });

        var loaded = new OnboardingProgressStore(path).Load();
        Assert.Equal(reopened, loaded.Step);
        Assert.True(loaded.HotkeyVerified);
    }

    [Fact]
    public void Setup_saves_the_shortcut_mode_and_follows_one_changed_in_settings()
    {
        var saved = new MuesliSettings { Hotkey = "Ctrl+Space" };
        MuesliSettings Update(Func<MuesliSettings, MuesliSettings> change) => saved = change(saved);
        var draft = new OnboardingDraft(saved);

        draft.Current = draft.Current with { DictationRecordingMode = DictationRecordingModes.PressToToggle };
        draft.Save(Update, new OnboardingProgress(), out var changedElsewhere);
        Assert.False(changedElsewhere);
        Assert.Equal(DictationRecordingModes.PressToToggle, saved.DictationRecordingMode);

        saved = saved with { DictationRecordingMode = DictationRecordingModes.HoldToTalk };
        draft.Save(Update, new OnboardingProgress(), out changedElsewhere);
        Assert.True(changedElsewhere);
        Assert.Equal(DictationRecordingModes.HoldToTalk, draft.Current.DictationRecordingMode);
    }
}
