using Muesli.Windows.Core.Services;
using NAudio.CoreAudioApi;

namespace Muesli.Windows.Tests;

public sealed class MicrophoneStartupTests
{
    [Theory]
    [InlineData("f19f064d-082c-4e27-bc73-6882a1bb8e4c", 0)]
    [InlineData("e4870e26-3cc5-4cd2-ba46-ca0a9a70ed04", 3)]
    [InlineData("1da5d803-d492-4edd-8c23-e0c0ffee7f0e", 5)]
    public void FormatOrEnhancementChangeInvalidatesPreparedAndInFlightClient(string id, int number)
    {
        var key = new PropertyKey(new Guid(id), number);
        Assert.True(MicrophoneFormatChange.Invalidates("MIC", "mic", key));
        Assert.True(MicrophoneFormatChange.Invalidates(null, "mic", key));
        Assert.False(MicrophoneFormatChange.Invalidates("mic", "speaker", key));
        Assert.False(MicrophoneFormatChange.Invalidates("mic", "mic", new PropertyKey(new Guid(id), number + 1)));
    }

    [Fact]
    public void SilentBuffersAreAudioAndDoNotReopen()
    {
        var startup = new MicrophoneStartup();
        Assert.True(startup.AcceptPacket(480 * 16));
        Assert.True(startup.AcceptPacket(480 * 16));
        Assert.Equal(MicrophoneStartupAction.None, startup.OnTimeout(startup));
        Assert.True(startup.HasAudio);
    }

    [Fact]
    public void EmptyCallbacksReopenOnceAndRetiredCaptureCannotWrite()
    {
        var original = new MicrophoneStartup();
        Assert.False(original.AcceptPacket(0));
        Assert.Equal(MicrophoneStartupAction.Reopen, original.OnTimeout(original));
        Assert.False(original.AcceptPacket(480));
        Assert.Equal(MicrophoneStartupAction.None, original.OnTimeout(original));
        var retry = new MicrophoneStartup(retry: true);
        Assert.True(retry.AcceptPacket(480));
        Assert.Equal(MicrophoneStartupAction.None, retry.OnTimeout(retry));
        Assert.True(retry.HasAudio);
    }

    [Fact]
    public void FailedRetryShowsMicrophoneErrorOnlyOnce()
    {
        var retry = new MicrophoneStartup(retry: true);
        Assert.Equal(MicrophoneStartupAction.Fail, retry.OnTimeout(retry));
        Assert.True(retry.ExpiredWithoutAudio);
        Assert.Equal(MicrophoneStartupAction.None, retry.OnTimeout(retry));
        Assert.False(retry.AcceptPacket(480));
        var message = new MicrophoneNoAudioException().Message;
        Assert.Contains("Microphone", message);
        Assert.Equal(FloatingIndicatorState.Error, FloatingIndicatorStateClassifier.Classify(message, false, false));
    }

    [Fact]
    public void StopCancelAndNextDictationRetireOutstandingTimeouts()
    {
        var old = new MicrophoneStartup();
        var next = new MicrophoneStartup();
        Assert.Equal(MicrophoneStartupAction.None, old.OnTimeout(null));
        Assert.Equal(MicrophoneStartupAction.None, old.OnTimeout(next));
        Assert.False(next.ExpiredWithoutAudio);
        Assert.True(next.AcceptPacket(480));
    }

    [Fact]
    public void ArrivalAndTimeoutNeverBothWin()
    {
        for (var i = 0; i < 100; i++)
        {
            var attempt = new MicrophoneStartup();
            var accepted = false;
            var action = MicrophoneStartupAction.None;
            Parallel.Invoke(() => accepted = attempt.AcceptPacket(256), () => action = attempt.OnTimeout(attempt));
            Assert.Equal(accepted, attempt.HasAudio);
            Assert.Equal(!accepted, action == MicrophoneStartupAction.Reopen);
        }
    }
}
