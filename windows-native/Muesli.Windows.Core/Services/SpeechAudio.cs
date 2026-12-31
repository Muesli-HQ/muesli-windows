using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Muesli.Windows.Services;

/// <summary>Convert one audio source at a time. Microphone and loopback remain separate tracks.</summary>
internal static class SpeechAudio
{
    internal const int Rate = 16000;
    private static readonly Guid PcmSubFormat = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid FloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");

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
            throw Unsupported(format);
        return standard;
    }

    private static InvalidDataException Unsupported(WaveFormat format) =>
        new($"Unsupported audio ({Describe(format)}, block alignment {format.BlockAlign}). " +
            "Use PCM or IEEE float audio with complete interleaved frames.");

    /// <summary>
    /// The format to decode a WAV file as. Files come from other tools, so this accepts more than
    /// live capture does: 64-bit float, and a wrong byte rate, which decoding does not need.
    /// </summary>
    private static WaveFormat WavFileFormat(WaveFormat header)
    {
        var encoding = header.Encoding;
        // NAudio reads an extensible header as raw extra bytes, not as WaveFormatExtensible. They
        // hold the valid bits (2), the channel mask (4) and the sub-format GUID (16).
        if (encoding == WaveFormatEncoding.Extensible && header is WaveFormatExtraData { ExtraSize: >= 22 } extra)
        {
            var subFormat = new Guid(extra.ExtraData.AsSpan(6, 16));
            if (subFormat == PcmSubFormat) encoding = WaveFormatEncoding.Pcm;
            else if (subFormat == FloatSubFormat) encoding = WaveFormatEncoding.IeeeFloat;
        }
        var bits = header.BitsPerSample;
        if (header.Channels is < 1 or > 64 || header.SampleRate <= 0 || header.BlockAlign != header.Channels * bits / 8 ||
            !(encoding == WaveFormatEncoding.Pcm && bits is 8 or 16 or 24 or 32 ||
              encoding == WaveFormatEncoding.IeeeFloat && bits is 32 or 64))
            throw Unsupported(header);
        return WaveFormat.CreateCustomFormat(encoding, header.SampleRate, header.Channels,
            header.SampleRate * header.BlockAlign, header.BlockAlign, bits);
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
            // As in NativeParakeetClient, a cancelled dictation's audio can be deleted while it is converted.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var wav = new WaveFileReader(stream);
            if (wav.WaveFormat.Encoding is WaveFormatEncoding.Pcm or WaveFormatEncoding.IeeeFloat or WaveFormatEncoding.Extensible)
            {
                formatDescription = Describe(wav.WaveFormat);
                return ReadWav(wav, out durationMs, progress, cancellationToken, new FileInfo(path).Length);
            }
        }

        // For compressed input the codec exposes decoded float samples.
        using var reader = new AudioFileReader(path);
        formatDescription = "decoded " + Describe(reader.WaveFormat);
        return Resample(reader, reader.TotalTime, out durationMs, progress, cancellationToken);
    }

    /// <summary>
    /// Read every complete frame. A recording that was cut off, streamed or padded still holds
    /// usable speech, so the header's size is only a limit and never a reason to reject the file.
    /// </summary>
    /// <param name="sourceBytes">
    /// Size of the underlying file or stream. A streamed WAV can declare 4 GB, and the buffers
    /// must not be allocated from that.
    /// </param>
    internal static float[] ReadWav(WaveFileReader reader, out int durationMs,
        IProgress<TranscriptionProgress>? progress = null, CancellationToken cancellationToken = default,
        long sourceBytes = long.MaxValue)
    {
        var format = WavFileFormat(reader.WaveFormat);
        var frames = Math.Min(reader.Length, sourceBytes) / format.BlockAlign;
        if (frames == 0) throw EmptyWav(format);

        var provider = new WholeFrameProvider(reader, format).ToSampleProvider();
        if (format.Channels != 1 || format.SampleRate != Rate)
            return Resample(provider, TimeSpan.FromSeconds(frames / (double)format.SampleRate), out durationMs, progress, cancellationToken);

        // Already normalized rolling packets and saved meeting tracks need no resampling.
        var samples = new float[checked((int)frames)];
        var total = 0;
        while (total < samples.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = provider.Read(samples, total, Math.Min(Rate, samples.Length - total));
            if (read <= 0) break;
            total += read;
        }
        if (total == 0) throw EmptyWav(format);
        durationMs = (int)Math.Round(total * 1000.0 / Rate);
        return total == samples.Length ? samples : samples[..total];
    }

    /// <summary>
    /// Converts a recording while it is still being made to the very samples <see cref="ReadWav"/>
    /// returns for the finished file. <paramref name="source"/> must block until it can fill a read
    /// and return less only at the end. Stops early when <paramref name="accept"/> returns false.
    /// </summary>
    internal static void ReadLive(IWaveProvider source, Func<float[], bool> accept)
    {
        var format = WavFileFormat(StandardFormat(source.WaveFormat));
        var provider = new WholeFrameProvider(source, format).ToSampleProvider();
        if (format.Channels == 1 && format.SampleRate == Rate)
        {
            var samples = new float[Rate];
            while (provider.Read(samples, 0, samples.Length) is > 0 and var read && accept(samples[..read])) { }
            return;
        }

        var output = new WaveFormat(Rate, 16, 1);
        using var resampler = Resampler(provider, output);
        var buffer = new byte[output.AverageBytesPerSecond];
        while (resampler.Read(buffer, 0, buffer.Length) is > 0 and var read)
        {
            var samples = new float[read / sizeof(short)];
            for (var i = 0; i < samples.Length; i++) samples[i] = BitConverter.ToInt16(buffer, i * sizeof(short)) / 32768f;
            if (!accept(samples)) return;
        }
    }

    private static MediaFoundationResampler Resampler(ISampleProvider input, WaveFormat output) =>
        new(Mono(input).ToWaveProvider16(), output) { ResamplerQuality = 60 };

    private static InvalidDataException EmptyWav(WaveFormat format) =>
        new($"The WAV has no complete audio frames ({Describe(format)}). Check the recording or re-export the file.");

    private static float[] Resample(ISampleProvider input, TimeSpan duration, out int durationMs,
        IProgress<TranscriptionProgress>? progress, CancellationToken cancellationToken)
    {
        var output = new WaveFormat(Rate, 16, 1);
        using var resampler = Resampler(input, output);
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

    /// <summary>Drops the incomplete frame that can end a WAV; it would misalign the channels.</summary>
    private sealed class WholeFrameProvider(IWaveProvider source, WaveFormat format) : IWaveProvider
    {
        public WaveFormat WaveFormat => format;

        public int Read(byte[] buffer, int offset, int count)
        {
            var read = source.Read(buffer, offset, count);
            return read - read % format.BlockAlign;
        }
    }

    /// <summary>
    /// Mixes three or more channels to mono in short windows. A quiet or disconnected capsule must
    /// not attenuate a working one. Simultaneous sources are kept, but one channel is used alone
    /// when opposing phases would cancel speech. Normalized weights never amplify the loudest
    /// input sample. Use one instance per audio stream: it remembers which channel it relies on.
    /// </summary>
    internal sealed class ArrayMixer(int channels, int sampleRate)
    {
        // Capsules at nearly the same level trade places as the loudest from window to window.
        // Following each change would flip the polarity of the speech when they are in opposite
        // phase, so the current channel is kept until another has twice its energy (3 dB).
        private const double SwitchRatio = 2;
        // A packet can end in a window of a few frames, too short to compare levels. Collect
        // energy until there are 5 ms of it.
        private readonly int _framesToJudge = Math.Max(1, sampleRate / 200);
        private readonly double[] _collected = new double[channels];
        private int _collectedFrames;
        private int _fallback = -1;

        internal void Mix(ReadOnlySpan<float> input, Span<float> mono)
        {
            Span<double> energy = stackalloc double[channels];
            energy.Clear();
            for (var i = 0; i < input.Length; i++)
            {
                var sample = input[i];
                if (float.IsFinite(sample)) energy[i % channels] += (double)sample * sample;
            }
            double sum = 0;
            foreach (var power in energy) sum += power;
            if (sum == 0)
            {
                mono.Clear();
                return;
            }
            ChooseFallback(energy, mono.Length);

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
                var sample = input[frame * channels + _fallback];
                mono[frame] = float.IsFinite(sample) ? Math.Clamp(sample, -1, 1) : 0;
            }
        }

        private void ChooseFallback(ReadOnlySpan<double> energy, int frames)
        {
            for (var ch = 0; ch < channels; ch++) _collected[ch] += energy[ch];
            _collectedFrames += frames;
            if (_fallback >= 0 && _collectedFrames < _framesToJudge) return;

            var strongest = 0;
            for (var ch = 1; ch < channels; ch++)
                if (_collected[ch] > _collected[strongest]) strongest = ch;
            if (_fallback < 0 || _collected[strongest] > SwitchRatio * _collected[_fallback]) _fallback = strongest;
            Array.Clear(_collected);
            _collectedFrames = 0;
        }
    }

    private sealed class ArrayMonoProvider(ISampleProvider source) : ISampleProvider
    {
        private readonly int _channels = source.WaveFormat.Channels;
        private readonly ArrayMixer _mixer = new(source.WaveFormat.Channels, source.WaveFormat.SampleRate);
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
                _mixer.Mix(_input.AsSpan(0, read), buffer.AsSpan(offset + frames, length));
                frames += length;
            }
            return frames;
        }
    }
}
