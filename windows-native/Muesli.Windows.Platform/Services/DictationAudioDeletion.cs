using System.IO;

namespace Muesli.Windows.Services;

/// <summary>
/// Deletes dictation recordings another program still has open, in the background, once it lets go.
/// Takes only names that belong to a single capture, never <c>last-dictation.wav</c>, so a late retry
/// cannot reach a later dictation's audio. One loop serves every file and ends after
/// <paramref name="attempts"/> tries; the next recording starts it again, and so does the next launch.
/// </summary>
internal sealed class DictationAudioDeletion(int attempts, TimeSpan longestDelay)
{
    private static readonly TimeSpan FirstDelay = TimeSpan.FromMilliseconds(50);

    private readonly HashSet<string> _waiting = new(StringComparer.OrdinalIgnoreCase);
    private int _attemptsLeft;
    private TimeSpan _delay;
    private bool _running;

    /// <summary>Tries for about ten minutes.</summary>
    public static DictationAudioDeletion Shared { get; } = new(300, TimeSpan.FromSeconds(2));

    internal bool IsRunning { get { lock (_waiting) return _running; } }

    public void Defer(string path)
    {
        if (!DictationTemporaryAudioPolicy.IsSingleCaptureFile(path)) return;
        lock (_waiting)
        {
            _waiting.Add(Path.GetFullPath(path));
            Run();
        }
    }

    /// <summary>Tries again for files an earlier run gave up on.</summary>
    public void Resume()
    {
        lock (_waiting)
        {
            if (_waiting.Count > 0) Run();
        }
    }

    private void Run()
    {
        _attemptsLeft = attempts;
        _delay = FirstDelay;
        if (_running) return;
        _running = true;
        _ = Task.Run(RetryAsync);
    }

    private async Task RetryAsync()
    {
        while (true)
        {
            TimeSpan delay;
            lock (_waiting)
            {
                if (_waiting.Count == 0 || _attemptsLeft-- <= 0)
                {
                    _running = false;
                    return;
                }
                delay = _delay < longestDelay ? _delay : longestDelay;
                _delay = delay * 2;
            }
            await Task.Delay(delay).ConfigureAwait(false);

            string[] paths;
            lock (_waiting) paths = [.. _waiting];
            foreach (var path in paths)
            {
                if (!TryDelete(path)) continue;
                lock (_waiting) _waiting.Remove(path);
            }
        }
    }

    /// <summary>False unless the file is known to be gone. File.Exists would also say so of a file it may not see.</summary>
    private static bool TryDelete(string path)
    {
        try
        {
            // Asked every time: the folder can have been replaced by a link since the last attempt.
            if (Persistence.LibraryFiles.MayBeBehindLink(Path.GetDirectoryName(path)!)) return false;
            File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
