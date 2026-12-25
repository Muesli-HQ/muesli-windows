using System.IO;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Muesli.Windows.Services;

internal static class ResampledAudio
{
    private const int SampleRate = 16000;
    private const int MinimumSamples = 160;

    public static float[] ReadMono16k(
        string sourcePath,
        out int durationMs,
        IProgress<TranscriptionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var reader = OpenReader(sourcePath);
        var provider = ToMono16k(reader);

        var expectedSamples = (long)Math.Ceiling(reader.TotalTime.TotalSeconds * SampleRate);
        var throttle = new ThrottledTranscriptionProgress(progress);
        var samples = new float[Math.Max(SampleRate, (int)expectedSamples + SampleRate)];
        var total = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (total == samples.Length) Array.Resize(ref samples, checked(samples.Length * 2));
            var read = provider.Read(samples, total, Math.Min(samples.Length - total, SampleRate));
            if (read <= 0) break;
            total += read;
            if (expectedSamples > 0) throttle.Report(TranscriptionStage.Decoding, total / (double)expectedSamples);
        }

        durationMs = (int)Math.Round(total * 1000.0 / SampleRate);
        if (total < MinimumSamples || durationMs <= 0)
        {
            throw new InvalidDataException(
                $"Windows could not decode an audio track from '{Path.GetFileName(sourcePath)}'. " +
                "Install the required Windows media codec or convert the file to WAV, MP3, or M4A and try again.");
        }

        return total == samples.Length ? samples : samples[..total];
    }

    public static WaveStream OpenReader(string path) =>
        IsExtensibleWave(path) ? new MediaFoundationReader(path) : new AudioFileReader(path);

    public static bool IsExtensibleWave(string path)
    {
        if (!Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase)) return false;
        using var reader = new WaveFileReader(path);
        return reader.WaveFormat.Encoding == WaveFormatEncoding.Extensible;
    }

    public static ISampleProvider ToMono(WaveStream reader)
    {
        var provider = reader as ISampleProvider ?? reader.ToSampleProvider();
        return provider.WaveFormat.Channels == 1 ? provider : new ChannelAverage(provider);
    }

    public static ISampleProvider ToMono16k(WaveStream reader)
    {
        var mono = ToMono(reader);
        return mono.WaveFormat.SampleRate == SampleRate ? mono : new WdlResamplingSampleProvider(mono, SampleRate);
    }

    public static long DecodedLength(string path, WaveStream reader)
    {
        if (!Path.GetExtension(path).Equals(".aac", StringComparison.OrdinalIgnoreCase)) return reader.Length;
        var buffer = new byte[reader.WaveFormat.AverageBytesPerSecond];
        long length = 0;
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0) length += read;
        reader.Position = 0;
        return length;
    }

    private sealed class ChannelAverage(ISampleProvider source) : ISampleProvider
    {
        private readonly int _channels = source.WaveFormat.Channels;
        private float[] _frames = [];

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);

        public int Read(float[] buffer, int offset, int count)
        {
            if (_frames.Length < count * _channels) _frames = new float[count * _channels];
            var frames = source.Read(_frames, 0, count * _channels) / _channels;
            for (var frame = 0; frame < frames; frame++)
            {
                var sum = 0f;
                for (var channel = 0; channel < _channels; channel++) sum += _frames[frame * _channels + channel];
                buffer[offset + frame] = sum / _channels;
            }
            return frames;
        }
    }
}
