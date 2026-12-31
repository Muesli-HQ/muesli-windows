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
        new SpeechAudio.ArrayMixer(8, 48000).Mix(input, output);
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
        new SpeechAudio.ArrayMixer(4, 48000).Mix([float.NaN, .5f, 0, float.PositiveInfinity, float.NaN, -.5f, 0, 0], output);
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

    // Writes the header by hand because WaveFileWriter only produces well-formed files.
    private static string RawWav(TestDirectory directory, WaveFormatEncoding encoding, int bits, int channels, int rate,
        byte[] data, uint? declaredBytes = null, bool extensible = false, int? byteRate = null)
    {
        var path = directory.File("raw.wav");
        using var writer = new BinaryWriter(File.Create(path));
        var formatBytes = extensible ? 40 : 16;
        var align = channels * bits / 8;
        var size = declaredBytes ?? (uint)data.Length;
        writer.Write("RIFF"u8);
        writer.Write(size == uint.MaxValue ? size : (uint)(20 + formatBytes) + size);
        writer.Write("WAVEfmt "u8);
        writer.Write(formatBytes);
        writer.Write((ushort)(extensible ? WaveFormatEncoding.Extensible : encoding));
        writer.Write((ushort)channels);
        writer.Write(rate);
        writer.Write(byteRate ?? rate * align);
        writer.Write((ushort)align);
        writer.Write((ushort)bits);
        if (extensible)
        {
            writer.Write((ushort)22);
            writer.Write((ushort)bits);
            writer.Write((1 << channels) - 1);
            writer.Write((int)encoding);
            writer.Write(new byte[] { 0, 0, 0x10, 0, 0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71 });
        }
        writer.Write("data"u8);
        writer.Write(size);
        writer.Write(data);
        return path;
    }

    /// <summary>One second of a 400 Hz tone at half scale, identical in every channel.</summary>
    private static byte[] RawTone(WaveFormatEncoding encoding, int bits, int channels, int rate)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        for (var i = 0; i < rate; i++)
        {
            var sample = .5 * Math.Sin(i * 2 * Math.PI * 400 / rate);
            for (var ch = 0; ch < channels; ch++)
            {
                if (encoding == WaveFormatEncoding.IeeeFloat && bits == 64) writer.Write(sample);
                else if (encoding == WaveFormatEncoding.IeeeFloat) writer.Write((float)sample);
                else if (bits == 16) writer.Write((short)(sample * short.MaxValue));
                else
                {
                    var value = (int)(sample * 8388607);
                    writer.Write((byte)value);
                    writer.Write((byte)(value >> 8));
                    writer.Write((byte)(value >> 16));
                }
            }
        }
        return stream.ToArray();
    }

    private static void AssertTone(string path, int expectedSamples = 16000)
    {
        var samples = SpeechAudio.ReadFile(path, out var ms, out _);
        Assert.InRange(samples.Length, expectedSamples - 10, expectedSamples + 10);
        Assert.InRange(ms, expectedSamples / 16 - 1, expectedSamples / 16 + 1);
        Assert.InRange(samples.Skip(500).Take(expectedSamples - 1000).Max(), .49f, .51f);
    }

    [Theory]
    [InlineData(16000, 1)]
    [InlineData(48000, 2)]
    [InlineData(48000, 4)]
    public void SixtyFourBitFloatWavIsRead(int rate, int channels)
    {
        using var dir = new TestDirectory();
        AssertTone(RawWav(dir, WaveFormatEncoding.IeeeFloat, 64, channels, rate,
            RawTone(WaveFormatEncoding.IeeeFloat, 64, channels, rate)));
    }

    [Theory]
    [InlineData(WaveFormatEncoding.Pcm, 16, 1, 16000)]
    [InlineData(WaveFormatEncoding.Pcm, 16, 2, 48000)]
    [InlineData(WaveFormatEncoding.Pcm, 24, 4, 48000)]
    [InlineData(WaveFormatEncoding.IeeeFloat, 32, 2, 48000)]
    public void ExtensibleWavIsReadAsItsSubFormat(WaveFormatEncoding encoding, int bits, int channels, int rate)
    {
        using var dir = new TestDirectory();
        AssertTone(RawWav(dir, encoding, bits, channels, rate, RawTone(encoding, bits, channels, rate), extensible: true));
    }

    [Fact]
    public void ExtensibleWavWithACompressedSubFormatIsRejected()
    {
        using var dir = new TestDirectory();
        var path = RawWav(dir, WaveFormatEncoding.ALaw, 8, 1, 16000, new byte[16000], extensible: true);
        Assert.Contains("Unsupported audio", Assert.Throws<InvalidDataException>(() => SpeechAudio.ReadFile(path, out _, out _)).Message);
    }

    [Theory]
    [InlineData(1, 16000)]
    [InlineData(2, 48000)]
    [InlineData(4, 48000)]
    public void StrayBytesAfterTheLastFrameAreIgnored(int channels, int rate)
    {
        using var dir = new TestDirectory();
        AssertTone(RawWav(dir, WaveFormatEncoding.Pcm, 16, channels, rate,
            [.. RawTone(WaveFormatEncoding.Pcm, 16, channels, rate), 0]));
    }

    [Theory]
    [InlineData(1, 16000)]
    [InlineData(2, 48000)]
    [InlineData(4, 48000)]
    public void WavCutShortKeepsTheAudioThatWasWritten(int channels, int rate)
    {
        using var dir = new TestDirectory();
        var full = RawTone(WaveFormatEncoding.Pcm, 16, channels, rate);
        // Half the audio is missing and the last frame is incomplete.
        AssertTone(RawWav(dir, WaveFormatEncoding.Pcm, 16, channels, rate,
            full[..(full.Length / 2 - 1)], declaredBytes: (uint)full.Length), 8000);
    }

    [Theory]
    [InlineData(1, 16000)]
    [InlineData(2, 48000)]
    public void StreamedWavWithAPlaceholderSizeIsRead(int channels, int rate)
    {
        // The placeholder claims about 4 GB, so buffers must follow the file and not the header.
        using var dir = new TestDirectory();
        var path = RawWav(dir, WaveFormatEncoding.Pcm, 16, channels, rate,
            RawTone(WaveFormatEncoding.Pcm, 16, channels, rate), declaredBytes: uint.MaxValue);
        var before = GC.GetAllocatedBytesForCurrentThread();
        AssertTone(path);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 16_000_000);
    }

    [Fact]
    public void WrongByteRateDoesNotBlockAReadableWav()
    {
        using var dir = new TestDirectory();
        AssertTone(RawWav(dir, WaveFormatEncoding.Pcm, 16, 2, 48000,
            RawTone(WaveFormatEncoding.Pcm, 16, 2, 48000), byteRate: 48000));
    }

    [Theory]
    [InlineData(1, 16000)]
    [InlineData(2, 48000)]
    public void WavWithoutASingleCompleteFrameIsStillRejected(int channels, int rate)
    {
        using var dir = new TestDirectory();
        var path = RawWav(dir, WaveFormatEncoding.Pcm, 16, channels, rate, [1], declaredBytes: 32000);
        Assert.Throws<InvalidDataException>(() => SpeechAudio.ReadFile(path, out _, out _));
    }

    private static double Voice(double seconds) =>
        .3 * Math.Sin(seconds * 2 * Math.PI * 230) + .1 * Math.Sin(seconds * 2 * Math.PI * 710);

    /// <summary>Capsules wired in opposite phase at the same level, each with its own sensor noise.</summary>
    private static byte[] OpposedCapsules(double noise)
    {
        var random = new Random(1);
        var samples = new float[48000 * 4];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = (float)((i % 2 == 0 ? 1 : -1) * Voice(i / 4 / 48000d) + noise * (random.NextDouble() * 2 - 1));
        var bytes = new byte[samples.Length * sizeof(float)];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static void AssertSteadyPolarity(float[] mono, int rate)
    {
        var window = rate / 100;
        var signs = new List<int>();
        for (var start = 0; start + window <= mono.Length; start += window)
        {
            double match = 0;
            for (var i = start; i < start + window; i++) match += mono[i] * Voice(i / (double)rate);
            signs.Add(Math.Sign(match));
        }
        Assert.InRange(signs.Count, 98, 101);
        Assert.Single(signs.Distinct());
        Assert.InRange(mono.Max(), .3f, .46f); // Speech peaks at .4; the noisiest case adds .05.
    }

    [Theory]
    [InlineData(0)]
    [InlineData(.001)]
    [InlineData(.005)]
    [InlineData(.05)]
    public void NearlyEqualOpposedCapsulesKeepOnePolarityInFiles(double noise)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 4);
        using var source = new RawSourceWaveStream(new MemoryStream(OpposedCapsules(noise)), format);
        var mono = new float[48000];
        Assert.Equal(mono.Length, SpeechAudio.Mono(source.ToSampleProvider()).Read(mono, 0, mono.Length));
        AssertSteadyPolarity(mono, 48000);
    }

    [Theory]
    [InlineData(480)]
    [InlineData(481)] // Leaves a one-frame window, too short to judge which capsule is louder.
    [InlineData(96)]
    [InlineData(4800)]
    public void NearlyEqualOpposedCapsulesKeepOnePolarityLive(int packetFrames)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 4);
        var bytes = OpposedCapsules(.005);
        var live = new StreamingPcmNormalizer();
        var mono = new List<float>();
        foreach (var packet in bytes.Chunk(packetFrames * format.BlockAlign))
            mono.AddRange(live.Convert(packet, packet.Length, format).Samples);
        AssertSteadyPolarity(mono.ToArray(), 16000);
    }

    [Theory]
    [InlineData(480)]
    [InlineData(96)]
    public void OpposedCapsulesSwitchWhenTheChosenOneGoesQuiet(int packetFrames)
    {
        // Speech moves from capsules 0 and 1 to capsules 2 and 3; holding on to capsule 0 would drop it.
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 4);
        var samples = new float[48000 * 4];
        for (var frame = 0; frame < 48000; frame++)
        {
            var first = frame < 24000 ? 0 : 2;
            samples[frame * 4 + first] = (float)Voice(frame / 48000d);
            samples[frame * 4 + first + 1] = -(float)Voice(frame / 48000d);
        }
        var bytes = new byte[samples.Length * sizeof(float)];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        var live = new StreamingPcmNormalizer();
        var mono = bytes.Chunk(packetFrames * format.BlockAlign)
            .SelectMany(packet => live.Convert(packet, packet.Length, format).Samples).ToArray();
        Assert.Equal(16000, mono.Length);
        // 10 ms after the change the new capsule must carry full level.
        Assert.InRange(mono.Skip(8160).Take(160).Max(), .25f, .42f);
        Assert.InRange(mono.Skip(8160).Max(), .3f, .42f);
    }

    [Fact]
    public void CancelledReadDoesNotOpenMedia() =>
        Assert.Throws<OperationCanceledException>(() =>
            SpeechAudio.ReadFile("unused.wav", out _, out _, cancellationToken: new CancellationToken(true)));

    // Every recognizer but Parakeet reads a dictation this way, as does Parakeet when it must resample.
    [Fact]
    public void ARecordingCanBeDeletedWhileItIsRead()
    {
        using var dir = new TestDirectory();
        var path = Fixture(dir, WaveFormat.CreateIeeeFloatWaveFormat(48000, 2), [.5f, .5f]);

        var samples = SpeechAudio.ReadFile(path, out _, out _, new DeleteOnProgress(path));

        Assert.False(File.Exists(path));
        Assert.InRange(samples.Length, 15990, 16010);
    }

    private sealed class DeleteOnProgress(string path) : IProgress<TranscriptionProgress>
    {
        public void Report(TranscriptionProgress value) => File.Delete(path);
    }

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
