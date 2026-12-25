using NAudio.MediaFoundation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Muesli.Windows.Services;

/// <summary>
/// macOS recording_format: saved meeting tracks can be kept as AAC in M4A instead of PCM WAV.
/// Runs after the transcript is final, so transcription always reads the lossless capture.
/// </summary>
public static class MeetingRecordingCompression
{
    private static readonly TimeSpan LengthTolerance = TimeSpan.FromSeconds(1);

    public static bool HoldsAll(string recording, IReadOnlyList<string> parts)
    {
        try
        {
            return File.Exists(recording) && parts.All(File.Exists) &&
                Length(recording) + LengthTolerance >= parts.Aggregate(TimeSpan.Zero, (total, part) => total + Length(part));
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static TimeSpan Length(string path)
    {
        using var reader = new AudioFileReader(path);
        return reader.TotalTime;
    }

    /// <summary>
    /// Encodes a saved WAV track to M4A beside it, leaving the WAV for the caller to remove once the
    /// meeting points at the M4A. Null when there is nothing to encode or encoding is impossible.
    /// </summary>
    public static string? EncodeM4a(string? wavPath, Action<string, Exception>? logError = null)
    {
        if (wavPath is null || !wavPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) || !File.Exists(wavPath))
            return null;
        var target = Path.ChangeExtension(wavPath, ".m4a");
        // Media Foundation picks the container from the extension, so the temporary file keeps it.
        var temporary = Path.ChangeExtension(wavPath, $".{Guid.NewGuid():N}.m4a");
        try
        {
            using (var reader = new AudioFileReader(wavPath))
            {
                // The Windows AAC encoder accepts only 44.1/48 kHz 16-bit PCM; captures are 16 kHz.
                var resampled = reader.WaveFormat.SampleRate is 44100 or 48000
                    ? (ISampleProvider)reader
                    : new WdlResamplingSampleProvider(reader, 48000);
                MediaFoundationEncoder.EncodeToAac(resampled.ToWaveProvider16(), temporary, 96000);
            }
            if (!HoldsAll(temporary, [wavPath])) throw new InvalidDataException("The compressed recording is shorter than the original.");
            File.Move(temporary, target, overwrite: true);
        }
        catch (Exception exception)
        {
            try { File.Delete(temporary); } catch (IOException) { }
            logError?.Invoke($"Meeting audio was kept as WAV: {Path.GetFileName(wavPath)} could not be encoded.", exception);
            return null;
        }

        return target;
    }

    public static void Delete(string? path, Action<string, Exception>? logError = null)
    {
        if (path is null) return;
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logError?.Invoke($"{Path.GetFileName(path)} is no longer used but could not be removed.", exception);
        }
    }
}
