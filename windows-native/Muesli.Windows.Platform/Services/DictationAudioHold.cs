using System.IO;

namespace Muesli.Windows.Services;

/// <summary>
/// One stopped dictation's recording, held until the dictation is completely over. Only then is it
/// known whether privacy mode came on, so nothing is kept as <c>last-dictation.wav</c> any earlier.
/// Disposing deletes the recording, unless <see cref="KeepAsLatest"/> kept it.
/// </summary>
public sealed class DictationAudioHold : IDisposable
{
    private CapturedAudio? _audio;
    private Task _reader = Task.CompletedTask;

    internal void Take(CapturedAudio audio) => _audio = audio;

    /// <summary>A cancelled recognition can still be reading the recording after the dictation is over.</summary>
    internal void ReadBy(Task reader) => _reader = reader;

    /// <summary>
    /// Keeps the recording as the one bounded copy for the local benchmark tool. Each change to that
    /// copy goes through <paramref name="unlessPrivate"/>, which runs it or, for a private dictation,
    /// does not. Throws when the file system refuses; the dictation itself is not affected.
    /// </summary>
    public void KeepAsLatest(Func<Action, bool> unlessPrivate)
    {
        if (_audio is not { HasAudio: true } audio) return;
        var latest = Path.Combine(Path.GetDirectoryName(audio.TranscriptionPath)!, DictationTemporaryAudioPolicy.LatestFileName);
        if (!BenchmarkCaptureRetentionPolicy.ShouldRetain(audio.ByteLength, audio.HeldMs))
        {
            // Over the bound: the previous copy goes as well, so it is never mistaken for this one.
            unlessPrivate(() => CapturedAudio.TryDelete(latest));
            return;
        }

        if (_reader.IsCompleted)
        {
            try
            {
                unlessPrivate(() => File.Move(audio.TranscriptionPath, latest, overwrite: true));
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Another program has the recording open. It can still be copied.
            }
        }

        // Already private: do not even start a copy.
        if (!unlessPrivate(() => { })) return;
        // A real copy, not a hard link: whoever has the recording open would lock the link too.
        var copy = $"{latest}.{Guid.NewGuid():N}.tmp";
        try
        {
            // Outside unlessPrivate, which must be brief.
            File.Copy(audio.TranscriptionPath, copy);
            unlessPrivate(() => File.Move(copy, latest, overwrite: true));
        }
        finally
        {
            CapturedAudio.TryDelete(copy);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _audio, null) is not { } audio) return;
        if (_reader.IsCompleted)
        {
            audio.Dispose();
            return;
        }
        _ = _reader.ContinueWith(
            finished =>
            {
                _ = finished.Exception;
                audio.Dispose();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
