using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Muesli.Windows.Services;

/// <summary>Convert one audio source at a time. Microphone and loopback remain separate tracks.</summary>
internal static class SpeechAudio
{
    internal const int Rate = 16000;

    internal static string Describe(WaveFormat format)
    {
        var path = format.Channels switch
        {
            1 => "mono passthrough",
            2 => "stereo 50/50",
            > 2 => "energy-weighted multichannel",
            _ => "invalid channel count"
        };
        return $"{format.Encoding} {format.BitsPerSample}-bit, {format.SampleRate} Hz, {format.Channels} channels, {path}";
    }

    internal static WaveFormat StandardFormat(WaveFormat format)
    {
        var standard = format is WaveFormatExtensible extended ? extended.ToStandardWaveFormat() : format;
        if (format.Channels is < 1 or > 64 || format.SampleRate <= 0 || format.AverageBytesPerSecond != (long)format.SampleRate * format.BlockAlign ||
            format.BlockAlign != format.Channels * format.BitsPerSample / 8 ||
            !(standard.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample is 8 or 16 or 24 or 32 ||
              standard.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32))
            throw new InvalidDataException($"Unsupported audio ({Describe(format)}, block alignment {format.BlockAlign}). " +
                "Use PCM or 32-bit IEEE float audio with complete interleaved frames.");
        return standard;
    }

    internal static int ReadInt24(byte[] buffer, int offset)
    {
        var value = buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16);
        return (value << 8) >> 8;
    }

    internal static ISampleProvider Mono(ISampleProvider source) => source.WaveFormat.Channels switch
    {
        1 => source,
        2 => new StereoToMonoSampleProvider(source),
        >= 3 and <= 64 => new ArrayMonoProvider(source),
        _ => throw new InvalidDataException($"Invalid audio channel count ({Describe(source.WaveFormat)}).")
    };

    internal static ISampleProvider ForSavedTrack(ISampleProvider source)
    {
        var mono = Mono(source);
        return mono.WaveFormat.SampleRate == Rate ? mono : new WdlResamplingSampleProvider(mono, Rate);
    }

    internal static float[] ReadFile(string path, out int durationMs, out string formatDescription,
        IProgress<TranscriptionProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase))
        {
            using var wav = new WaveFileReader(path);
            if (wav.WaveFormat.Encoding is WaveFormatEncoding.Pcm or WaveFormatEncoding.IeeeFloat or WaveFormatEncoding.Extensible)
            {
                formatDescription = Describe(wav.WaveFormat);
                return ReadWav(wav, out durationMs, progress, cancellationToken);
            }
        }

        // For compressed input the codec exposes decoded float samples.
        using var reader = new AudioFileReader(path);
        formatDescription = "decoded " + Describe(reader.WaveFormat);
        return Resample(reader, reader.TotalTime, out durationMs, progress, cancellationToken);
    }

    internal static float[] ReadWav(WaveFileReader reader, out int durationMs,
        IProgress<TranscriptionProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var format = StandardFormat(reader.WaveFormat);
        if (reader.Length == 0 || reader.Length % format.BlockAlign != 0)
            throw new InvalidDataException($"Empty or incomplete WAV frames ({Describe(format)}). Check the recording or re-export the file.");

        IWaveProvider source = reader.WaveFormat is WaveFormatExtensible
            ? new StandardWaveProvider(reader, format) : reader;
        var provider = source.ToSampleProvider();
        if (format.Channels != 1 || format.SampleRate != Rate)
            return Resample(provider, reader.TotalTime, out durationMs, progress, cancellationToken);

        // Already normalized rolling packets and saved meeting tracks need no resampling.
        var samples = new float[checked((int)(reader.Length / format.BlockAlign))];
        var total = 0;
        while (total < samples.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = provider.Read(samples, total, Math.Min(Rate, samples.Length - total));
            if (read <= 0) throw new InvalidDataException($"Truncated WAV ({Describe(format)}).");
            total += read;
        }
        durationMs = (int)Math.Round(total * 1000.0 / Rate);
        return samples;
    }

    private static float[] Resample(ISampleProvider input, TimeSpan duration, out int durationMs,
        IProgress<TranscriptionProgress>? progress, CancellationToken cancellationToken)
    {
        var output = new WaveFormat(Rate, 16, 1);
        using var resampler = new MediaFoundationResampler(Mono(input).ToWaveProvider16(), output)
        {
            ResamplerQuality = 60
        };
        var throttle = new ThrottledTranscriptionProgress(progress);
        var expected = Math.Max(0, (int)Math.Ceiling(duration.TotalSeconds * Rate));
        var samples = new float[Math.Max(expected, Rate)];
        var buffer = new byte[output.AverageBytesPerSecond];
        var total = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = resampler.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            var count = read / sizeof(short);
            if (total + count > samples.Length) Array.Resize(ref samples, checked(samples.Length + Math.Max(Rate, samples.Length / 8)));
            for (var i = 0; i < count; i++)
                samples[total + i] = BitConverter.ToInt16(buffer, i * sizeof(short)) / 32768f;
            total += count;
            if (expected > 0) throttle.Report(TranscriptionStage.Decoding, total / (double)expected);
        }
        if (total < 160)
            throw new InvalidDataException($"Too little decodable audio ({Describe(input.WaveFormat)}). Check the recording or re-export as PCM WAV.");
        durationMs = (int)Math.Round(total * 1000.0 / Rate);
        return total == samples.Length ? samples : samples[..total];
    }

    private sealed class StandardWaveProvider(IWaveProvider source, WaveFormat format) : IWaveProvider
    {
        public WaveFormat WaveFormat => format;
        public int Read(byte[] buffer, int offset, int count) => source.Read(buffer, offset, count);
    }

    // Work in short windows. A quiet or disconnected capsule must not attenuate a working
    // one. Keep simultaneous sources, but use the strongest channel when opposing phases
    // would cancel speech. Normalized weights never amplify the loudest input sample.
    internal static void MixArray(ReadOnlySpan<float> input, int channels, Span<float> mono)
    {
        Span<double> energy = stackalloc double[channels];
        energy.Clear();
        for (var i = 0; i < input.Length; i++)
        {
            var sample = input[i];
            if (float.IsFinite(sample)) energy[i % channels] += (double)sample * sample;
        }
        var strongest = 0;
        double sum = 0;
        for (var ch = 0; ch < channels; ch++)
        {
            if (energy[ch] > energy[strongest]) strongest = ch;
            sum += energy[ch];
        }
        if (sum == 0)
        {
            mono.Clear();
            return;
        }

        double mixedEnergy = 0;
        for (var frame = 0; frame < mono.Length; frame++)
        {
            double mixed = 0;
            for (var ch = 0; ch < channels; ch++)
            {
                var sample = input[frame * channels + ch];
                if (float.IsFinite(sample)) mixed += sample * energy[ch];
            }
            mono[frame] = (float)Math.Clamp(mixed / sum, -1, 1);
            mixedEnergy += mono[frame] * mono[frame];
        }
        // Compare with the power expected from independent channels. A large number
        // of unrelated surround channels should not itself trigger the phase fallback.
        double independentEnergy = 0;
        foreach (var power in energy)
        {
            var weight = power / sum;
            independentEnergy += power * weight * weight;
        }
        if (mixedEnergy >= independentEnergy * 0.25) return;
        for (var frame = 0; frame < mono.Length; frame++)
        {
            var sample = input[frame * channels + strongest];
            mono[frame] = float.IsFinite(sample) ? Math.Clamp(sample, -1, 1) : 0;
        }
    }

    private sealed class ArrayMonoProvider(ISampleProvider source) : ISampleProvider
    {
        private readonly int _channels = source.WaveFormat.Channels;
        private readonly float[] _input = new float[Math.Max(1, source.WaveFormat.SampleRate / 100) * source.WaveFormat.Channels];
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);

        public int Read(float[] buffer, int offset, int count)
        {
            var frames = 0;
            while (frames < count)
            {
                var requested = Math.Min(count - frames, _input.Length / _channels) * _channels;
                var read = source.Read(_input, 0, requested);
                if (read == 0) break;
                if (read % _channels != 0)
                    throw new InvalidDataException($"Incomplete frame ({Describe(source.WaveFormat)}).");
                var length = read / _channels;
                MixArray(_input.AsSpan(0, read), _channels, buffer.AsSpan(offset + frames, length));
                frames += length;
            }
            return frames;
        }
    }
}
