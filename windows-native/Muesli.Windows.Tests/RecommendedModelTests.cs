using Muesli.Windows.Services;
using Xunit;

namespace Muesli.Windows.Tests;

public sealed class RecommendedModelTests
{
    [Theory]
    [InlineData(false, "en", "cohere-nano-int8")]
    [InlineData(true, "en", "cohere-nano-fp16")]
    [InlineData(false, "ja", "cohere-nano-int8")]
    [InlineData(true, "ru", "parakeet-v3")]
    [InlineData(false, "hi", "parakeet-v3")]
    public void Nano_is_recommended_when_it_knows_the_language(bool canRunNanoPro, string language, string expected) =>
        Assert.Equal(expected, TranscriptionModelCatalog.Recommended(canRunNanoPro, language).Id);

    [Fact]
    public void The_recommended_model_runs_on_this_pc() =>
        Assert.True(TranscriptionModelCatalog.IsSupportedOnThisPc(TranscriptionModelCatalog.RecommendedOnThisPc));

    [Fact]
    public void Settings_without_a_model_keep_the_model_they_had() =>
        Assert.Equal("parakeet-v3", new MuesliSettings().DictationModelId);

    [Fact]
    public void Only_an_untouched_first_setup_is_preselected()
    {
        var fresh = new MuesliSettings();
        var start = new OnboardingProgress();
        Assert.True(OnboardingModelDefault.Applies(fresh, start, _ => false));
        Assert.False(OnboardingModelDefault.Applies(fresh, start, _ => true));
        Assert.False(OnboardingModelDefault.Applies(fresh with { OnboardingCompleted = true }, start, _ => false));
        Assert.False(OnboardingModelDefault.Applies(fresh, start with { Completed = true }, _ => false));
        Assert.False(OnboardingModelDefault.Applies(fresh, start with { Step = OnboardingSteps.Model }, _ => false));
        Assert.False(OnboardingModelDefault.Applies(fresh with { DictationModelId = "whisper-small-en" }, start, _ => false));
        Assert.False(OnboardingModelDefault.Applies(fresh with { FinalMeetingModelId = "whisper-small-en" }, start, _ => false));
    }
}
