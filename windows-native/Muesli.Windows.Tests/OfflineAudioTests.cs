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

        var samples = ResampledAudio.ReadMono16k(path, out var duration);

        Assert.Equal(1250, duration);
        Assert.Equal(20000, samples.Length);
        Assert.Equal(0.5f / channels, samples[8000], 3);
        Assert.Equal(-0.5f / channels, samples[19000], 3);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(6)]
    public void EveryChannelOfAnExtensibleFileIsHeard(int channels)
    {
        using var directory = new TestDirectory();
        for (var speaking = 0; speaking < channels; speaking++)
        {
            var path = ExtensibleWave(directory.File($"channel{speaking}.wav"), channels, speaking);

            var samples = ResampledAudio.ReadMono16k(path, out var duration);

            Assert.InRange(duration, 990, 1010);
            Assert.Equal(0.6f / channels, samples[8000], 2);
        }
    }

    private static string ExtensibleWave(string path, int channels, int speaking)
    {
        const int rate = 16000;
        using var writer = new BinaryWriter(File.Create(path));
        var data = rate * channels * 2;
        writer.Write("RIFF"u8);
        writer.Write(60 + data);
        writer.Write("WAVEfmt "u8);
        writer.Write(40);
        writer.Write((ushort)0xFFFE);
        writer.Write((ushort)channels);
        writer.Write(rate);
        writer.Write(rate * channels * 2);
        writer.Write((ushort)(channels * 2));
        writer.Write((ushort)16);
        writer.Write((ushort)22);
        writer.Write((ushort)16);
        writer.Write((1 << channels) - 1);
        writer.Write(new Guid("00000001-0000-0010-8000-00aa00389b71").ToByteArray());
        writer.Write("data"u8);
        writer.Write(data);
        for (var frame = 0; frame < rate; frame++)
            for (var channel = 0; channel < channels; channel++)
                writer.Write((short)(channel == speaking ? 0.6 * short.MaxValue : 0));
        return path;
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
            ResampledAudio.ReadMono16k(path, out _, progress, cancellation.Token));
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
