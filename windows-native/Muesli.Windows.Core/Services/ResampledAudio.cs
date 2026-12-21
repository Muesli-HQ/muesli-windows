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
        using var reader = new AudioFileReader(sourcePath);
        ISampleProvider provider = reader.WaveFormat.Channels == 1 ? reader : reader.ToMono();
        if (provider.WaveFormat.SampleRate != SampleRate) provider = new WdlResamplingSampleProvider(provider, SampleRate);

        var expectedSamples = (long)Math.Ceiling(reader.TotalTime.TotalSeconds * SampleRate);
        var throttle = new ThrottledTranscriptionProgress(progress);
        var samples = new float[Math.Max(SampleRate, (int)expectedSamples + SampleRate)];
        var total = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (total == samples.Length) Array.Resize(ref samples, checked(samples.Length * 2));
            var read = provider.Read(samples, total, Math.Min(samples.Length - total, SampleRate * 4));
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
}
