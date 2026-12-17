using Muesli.Windows.Services;
using NAudio.Wave;

namespace Muesli.Windows.Tests;

public sealed class OfflineAudioTests
{
    [Theory]
    [InlineData(16000, 1)]
    [InlineData(16000, 2)]
    [InlineData(48000, 2)]
    public void DownmixPreservesPartialLastBufferAndChannelLevels(int rate, int channels)
    {
        using var directory = new TestDirectory();
        var path = directory.File("speech.wav");
        using (var writer = new WaveFileWriter(path, new WaveFormat(rate, 16, channels)))
        {
            for (var frame = 0; frame < rate * 5 / 4; frame++)
            {
                writer.WriteSample(frame < rate ? 0.5f : -0.5f);
                if (channels == 2) writer.WriteSample(0);
            }
        }

        var samples = NativeOfflineAsrClient.ReadResampledMonoSamples(path, out var duration);

        Assert.Equal(1250, duration);
        Assert.Equal(20000, samples.Length);
        Assert.Equal(0.5f / channels, samples[8000], 3);
        Assert.Equal(-0.5f / channels, samples[19000], 3);
    }

    [Fact]
    public void CancellationAfterFirstBufferStopsDecodingBeforeEnd()
    {
        using var directory = new TestDirectory();
        var path = directory.File("long.wav");
        using (var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1)))
            writer.Write(new byte[96000]);

        using var cancellation = new CancellationTokenSource();
        var progress = new CancelOnProgress(cancellation);
        Assert.Throws<OperationCanceledException>(() =>
            NativeOfflineAsrClient.ReadResampledMonoSamples(path, out _, progress, cancellation.Token));
    }

    private sealed class CancelOnProgress(CancellationTokenSource cancellation) : IProgress<TranscriptionProgress>
    {
        public void Report(TranscriptionProgress value)
        {
            Assert.Equal(TranscriptionStage.Decoding, value.Stage);
            Assert.True(value.Fraction is > 0 and < 1);
            cancellation.Cancel();
        }
    }
}
