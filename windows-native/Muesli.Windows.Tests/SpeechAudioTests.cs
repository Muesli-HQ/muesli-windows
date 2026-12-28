using Muesli.Windows.Services;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Muesli.Windows.Tests;

public sealed class SpeechAudioTests
{
    private static string Fixture(TestDirectory directory, WaveFormat format, float[] gains, int seconds = 1)
    {
        var path = directory.File("fixture.wav");
        using var writer = new WaveFileWriter(path, format);
        var frame = new float[gains.Length];
        for (var i = 0; i < format.SampleRate * seconds; i++)
        {
            var sample = (float)Math.Sin(i * 2 * Math.PI * 400 / format.SampleRate);
            for (var ch = 0; ch < gains.Length; ch++) frame[ch] = sample * gains[ch];
            writer.WriteSamples(frame, 0, frame.Length);
        }
        return path;
    }

    [Theory]
    [InlineData(16000, 1, false)]
    [InlineData(44100, 1, false)]
    [InlineData(48000, 2, false)]
    [InlineData(16000, 1, true)]
    [InlineData(48000, 1, true)]
    [InlineData(48000, 2, true)]
    [InlineData(48000, 4, true)]
    [InlineData(44100, 3, false)]
    [InlineData(48000, 6, false)]
    [InlineData(48000, 8, true)]
    public void ConvertsToOneSecondOfMonoSpeech(int rate, int channels, bool floating)
    {
        using var dir = new TestDirectory();
        var format = floating ? WaveFormat.CreateIeeeFloatWaveFormat(rate, channels) : new WaveFormat(rate, 16, channels);
        var path = Fixture(dir, format, Enumerable.Repeat(0.6f, channels).ToArray());
        var samples = SpeechAudio.ReadFile(path, out var ms, out var description);
        Assert.Contains($"{channels} channels", description);
        Assert.Contains($"{rate} Hz", description);
        Assert.Contains(floating ? "IeeeFloat 32-bit" : "Pcm 16-bit", description);
        Assert.InRange(samples.Length, 15995, 16005);
        Assert.InRange(ms, 999, 1001);
        Assert.InRange(samples.Skip(500).Take(15000).Max(), .59f, .61f);
        Assert.True(samples.All(s => float.IsFinite(s) && Math.Abs(s) <= 1));
        using var source = new AudioFileReader(path);
        var saved = SpeechAudio.ForSavedTrack(source);
        Assert.Equal(1, saved.WaveFormat.Channels);
        Assert.Equal(16000, saved.WaveFormat.SampleRate);
        if (channels == 1) Assert.Same(source, SpeechAudio.Mono(source));
    }

    [Fact]
    public void StereoMatchesNAudioExactlyEvenForUnequalAndOpposingSamples()
    {
        using var dir = new TestDirectory();
        var path = Fixture(dir, WaveFormat.CreateIeeeFloatWaveFormat(48000, 2), [.8f, -.2f]);
        using var a = new AudioFileReader(path);
        using var b = new AudioFileReader(path);
        var original = new float[48000];
        var converted = new float[48000];
        Assert.Equal(48000, new StereoToMonoSampleProvider(a).Read(original, 0, original.Length));
        Assert.Equal(48000, SpeechAudio.Mono(b).Read(converted, 0, converted.Length));
        Assert.Equal(original, converted);
        Assert.InRange(converted.Max(), .299f, .301f);
    }

    [Theory]
    [InlineData(0, 0, .7, 0, .7)]
    [InlineData(.8, -.8, .8, -.8, .8)]
    [InlineData(.8, .1, 0, 0, .789)]
    [InlineData(0, 0, 0, 0, 0)]
    [InlineData(1.2, 1.2, 1.2, 1.2, 1)]
    public void ArrayUsesActiveSignalWithoutClipping(float a, float b, float c, float d, float expected)
    {
        using var dir = new TestDirectory();
        var path = Fixture(dir, WaveFormat.CreateIeeeFloatWaveFormat(48000, 4), [a, b, c, d]);
        using var wav = new WaveFileReader(path);
        Assert.Equal(16, wav.WaveFormat.BlockAlign);
        Assert.Equal(768000, wav.WaveFormat.AverageBytesPerSecond);
        var samples = SpeechAudio.ReadWav(wav, out _);
        Assert.InRange(samples.Max(), expected - .01f, expected + .01f);
        Assert.True(samples.All(s => Math.Abs(s) <= 1));
        wav.Position = 0;
        var packet = new byte[480 * 16];
        var live = new StreamingPcmNormalizer();
        for (int i = 0; i < 4; i++)
        {
            var frames = live.Convert(packet, wav.Read(packet, 0, packet.Length), wav.WaveFormat);
            Assert.Equal(i * 160, frames.StartSample);
            Assert.Equal(160, frames.Samples.Length);
            Assert.InRange(frames.Samples.Max(), expected - .002f, expected + .002f);
        }
    }

    [Fact]
    public void IndependentSurroundChannelsSurviveMixing()
    {
        // Eight channels with one distinct impulse each. No channel should be discarded.
        var input = new float[64];
        for (var i = 0; i < 8; i++) input[i * 8 + i] = 1;
        var output = new float[8];
        SpeechAudio.MixArray(input, 8, output);
        Assert.All(output, sample => Assert.Equal(.125f, sample));
    }

    [Fact]
    public void ExtensibleFloatAndPcm24UseTheSameLevelsForCaptureAndSpeech()
    {
        foreach (var format in new WaveFormat[] { new WaveFormatExtensible(48000, 32, 4), new WaveFormat(48000, 24, 4) })
        {
            var bytes = new byte[480 * format.BlockAlign];
            for (int index = 0; index < bytes.Length; index += format.BlockAlign)
            {
                if (format.BitsPerSample == 32) BitConverter.GetBytes(.5f).CopyTo(bytes, index + 4);
                else bytes[index + 5] = 0x40;
            }
            var metrics = AudioBufferMetrics.Measure(MeetingAudioChannel.Microphone, bytes, bytes.Length, format);
            Assert.Equal(.5f, metrics.Peak);
            var live = new StreamingPcmNormalizer().Convert(bytes, bytes.Length, format);
            Assert.All(live.Samples, sample => Assert.Equal(.5f, sample));
        }
    }

    [Fact]
    public void NonFiniteArraySamplesCannotPoisonSpeech()
    {
        var output = new float[2];
        SpeechAudio.MixArray([float.NaN, .5f, 0, float.PositiveInfinity, float.NaN, -.5f, 0, 0], 4, output);
        Assert.Equal(new[] { .5f, -.5f }, output);
    }

    [Fact]
    public void InvalidPacketsAndUnsupportedEncodingsHaveFormatDiagnostics()
    {
        var live = new StreamingPcmNormalizer();
        var error = Assert.Throws<InvalidDataException>(() => live.Convert(new byte[15], 15,
            WaveFormat.CreateIeeeFloatWaveFormat(48000, 4)));
        Assert.Contains("4 channels", error.Message);
        Assert.Contains("48000 Hz", error.Message);
        Assert.Throws<InvalidDataException>(() => live.Convert([], 0, new WaveFormat(48000, 12, 4)));
        Assert.Throws<InvalidDataException>(() => live.Convert([], 0, WaveFormat.CreateALawFormat(8000, 1)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    [InlineData(1601)]
    public void EmptyOrIncompleteWavIsRejected(int bytes)
    {
        using var dir = new TestDirectory();
        var path = dir.File("incomplete.wav");
        using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(48000, 4)))
            writer.Write(new byte[bytes], 0, bytes);
        Assert.Throws<InvalidDataException>(() => SpeechAudio.ReadFile(path, out _, out _));
    }

    [Fact]
    public void CancelledReadDoesNotOpenMedia() =>
        Assert.Throws<OperationCanceledException>(() =>
            SpeechAudio.ReadFile("unused.wav", out _, out _, cancellationToken: new CancellationToken(true)));

    [Fact]
    public async Task ShortRollingCaptureDecodesTheActualFourChannelFallbackFile()
    {
        using var dir = new TestDirectory();
        var path = Fixture(dir, WaveFormat.CreateIeeeFloatWaveFormat(48000, 4), [0, .5f, -.5f, 0]);
        var rolling = new DictationRollingTranscriber(_ => throw new InvalidOperationException(), file =>
        {
            var samples = SpeechAudio.ReadFile(file, out var duration, out _);
            Assert.InRange(samples.Max(), .49f, .51f);
            return Task.FromResult(new TranscriptionResult("fallback<|end|>", DurationMs: duration));
        });
        var result = await rolling.FinishAsync(path);
        Assert.Equal("fallback", result.Text);
        Assert.StartsWith("Rolling fallback: short-recording", result.Diagnostic);
        Assert.InRange(result.DurationMs, 999, 1001);
    }
}
