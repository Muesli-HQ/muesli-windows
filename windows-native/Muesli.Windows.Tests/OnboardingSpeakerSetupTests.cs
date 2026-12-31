using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class OnboardingSpeakerSetupTests
{
    [Theory]
    [InlineData(SpeakerSetupState.NotRequired, true)]
    [InlineData(SpeakerSetupState.Ready, true)]
    [InlineData(SpeakerSetupState.Missing, false)]
    [InlineData(SpeakerSetupState.Preparing, false)]
    [InlineData(SpeakerSetupState.Paused, false)]
    [InlineData(SpeakerSetupState.Failed, false)]
    [InlineData(SpeakerSetupState.Unavailable, false)]
    public void CachedTranscriptionAloneDoesNotCompleteMeetingSetup(SpeakerSetupState state, bool complete)
    {
        Assert.Equal(complete, OnboardingSpeakerSetup.ModelsReady(true, state));
        Assert.False(OnboardingSpeakerSetup.ModelsReady(false, state));
    }

    [Fact]
    public async Task DictationNeverProbesOrDownloadsSpeakerFiles()
    {
        var setup = new OnboardingSpeakerSetup(() => throw new InvalidOperationException(),
            () => throw new InvalidOperationException(), _ => throw new InvalidOperationException());
        await setup.StartAsync(OnboardingUseCases.Dictation);
        Assert.Equal(SpeakerSetupState.NotRequired, setup.State(OnboardingUseCases.Dictation));
    }

    [Theory]
    [InlineData(OnboardingUseCases.Meetings)]
    [InlineData(OnboardingUseCases.Everything)]
    public async Task MeetingPathsShareOneTransferAndRecheckTheActualCache(string useCase)
    {
        var ready = false;
        var calls = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var setup = new OnboardingSpeakerSetup(() => true, () => ready, async token =>
        {
            Interlocked.Increment(ref calls);
            await release.Task.WaitAsync(token);
            ready = true;
        });
        Assert.Equal(SpeakerSetupState.Missing, setup.State(useCase));
        Assert.Equal(0, calls);
        var first = setup.StartAsync(useCase);
        Assert.Same(first, setup.StartAsync(OnboardingUseCases.Everything));
        Assert.Equal(SpeakerSetupState.Preparing, setup.State(useCase));
        Assert.Equal(SpeakerSetupState.NotRequired, setup.State(OnboardingUseCases.Dictation));
        release.SetResult();
        await first;
        Assert.Equal(SpeakerSetupState.Ready, setup.State(useCase));
        await setup.StartAsync(useCase);
        Assert.Equal(1, calls);
        ready = false;
        Assert.Equal(SpeakerSetupState.Missing, setup.State(useCase));
        await setup.StartAsync(useCase);
        Assert.Equal(2, calls);
        Assert.Equal(SpeakerSetupState.Ready, setup.State(useCase));
    }

    [Fact]
    public async Task PauseResumeFailedVerificationAndRetryAreRecoverable()
    {
        var calls = 0;
        var ready = false;
        var updates = 0;
        const string useCase = OnboardingUseCases.Meetings;
        var setup = new OnboardingSpeakerSetup(() => true, () => ready, async token =>
        {
            switch (++calls)
            {
                case 1: await Task.Delay(Timeout.Infinite, token); break;
                case 2: throw new IOException("Connection lost");
                case 3: break; // Transfer returned but one of the two files is missing.
                default: ready = true; break;
            }
        });
        setup.Changed += () => Interlocked.Increment(ref updates);
        var transfer = setup.StartAsync(useCase);
        setup.Pause();
        await transfer.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SpeakerSetupState.Paused, setup.State(useCase));
        await setup.StartAsync(useCase);
        Assert.Equal(SpeakerSetupState.Failed, setup.State(useCase));
        await setup.StartAsync(useCase);
        Assert.Equal(SpeakerSetupState.Failed, setup.State(useCase));
        await setup.StartAsync(useCase);
        Assert.Equal(SpeakerSetupState.Ready, setup.State(useCase));
        Assert.Equal(8, updates);
    }

    [Fact]
    public async Task MissingRuntimeCannotPassEvenWithCachedModels()
    {
        var calls = 0;
        var setup = new OnboardingSpeakerSetup(() => false, () => true, _ =>
        {
            calls++;
            return Task.CompletedTask;
        });
        await setup.StartAsync(OnboardingUseCases.Everything);
        Assert.Equal(SpeakerSetupState.Unavailable, setup.State(OnboardingUseCases.Everything));
        Assert.Equal(0, calls);
    }
}
