namespace Muesli.Windows.Services;

/// <summary>
/// The one background preparation of Nano's GGUF in this process. Deleting Nano stops it and waits
/// for it to let go of the setup lock and the files, so it can never finish after the deletion.
/// </summary>
internal static class NanoStaging
{
    private static readonly object Gate = new();
    private static CancellationTokenSource? _stop;
    private static Task _work = Task.CompletedTask;

    internal static Task Start(Func<CancellationToken, Task> work, CancellationToken exiting)
    {
        lock (Gate)
        {
            if (!_work.IsCompleted) throw new InvalidOperationException("Nano is already being prepared.");
            var stop = CancellationTokenSource.CreateLinkedTokenSource(exiting);
            _stop = stop;
            return _work = Task.Run(() => work(stop.Token));
        }
    }

    /// <summary>Returns once the work has ended, however it ended. Does nothing when there is none.</summary>
    internal static async Task StopAsync(CancellationToken cancellationToken)
    {
        CancellationTokenSource? stop;
        Task work;
        lock (Gate)
        {
            stop = _stop;
            work = _work;
        }

        stop?.Cancel();
        await Task.WhenAny(work).WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}
