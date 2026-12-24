namespace Muesli.Windows.Services;

public enum CleanupOperationKind
{
    Download,
    Delete
}

public sealed record CleanupModelActivity(
    CleanupOperationKind? Running,
    bool IsPausing,
    ModelDownloadSnapshot? Transfer,
    bool IsPaused,
    string Failure)
{
    public static CleanupModelActivity Idle { get; } = new(null, false, null, false, "");

    public bool IsBusy => Running is not null;
}

public sealed record CleanupModelActivityChange(string ModelId, bool FilesChanged);

public sealed class CleanupModelOperations
{
    private sealed class Entry
    {
        public CleanupModelActivity Activity = CleanupModelActivity.Idle;
        public CancellationTokenSource? Cancellation;
    }

    private sealed class ProgressRelay(Action<ModelDownloadProgress> report) : IProgress<ModelDownloadProgress>
    {
        public void Report(ModelDownloadProgress value) => report(value);
    }

    public static CleanupModelOperations Shared { get; } = new();

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public event EventHandler<CleanupModelActivityChange>? Changed;

    public CleanupModelActivity ActivityOf(string modelId)
    {
        lock (_gate) return _entries.TryGetValue(modelId, out var entry) ? entry.Activity : CleanupModelActivity.Idle;
    }

    public async Task<bool> RunAsync(
        string modelId,
        CleanupOperationKind kind,
        Func<IProgress<ModelDownloadProgress>, CancellationToken, Task> operation)
    {
        var cancellation = new CancellationTokenSource();
        lock (_gate)
        {
            if (!_entries.TryGetValue(modelId, out var entry)) _entries[modelId] = entry = new Entry();
            if (entry.Activity.IsBusy) return false;
            entry.Cancellation = cancellation;
            entry.Activity = CleanupModelActivity.Idle with { Running = kind };
        }

        Notify(modelId, filesChanged: false);
        try
        {
            await operation(new ProgressRelay(value => Report(modelId, value)), cancellation.Token);
            Finish(modelId, CleanupModelActivity.Idle);
            return true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Finish(modelId, CleanupModelActivity.Idle with
            {
                IsPaused = true,
                Transfer = ActivityOf(modelId).Transfer is { } transfer ? transfer with { Phase = ModelDownloadPhase.Paused, Message = "" } : null
            });
        }
        catch (Exception exception)
        {
            Finish(modelId, CleanupModelActivity.Idle with { Failure = exception.Message });
        }

        return false;
    }

    public void Pause(string modelId)
    {
        CancellationTokenSource? cancellation;
        lock (_gate)
        {
            if (!_entries.TryGetValue(modelId, out var entry) ||
                entry.Activity is not { Running: CleanupOperationKind.Download, IsPausing: false }) return;
            entry.Activity = entry.Activity with { IsPausing = true };
            cancellation = entry.Cancellation;
        }

        Notify(modelId, filesChanged: false);
        cancellation?.Cancel();
    }

    private void Report(string modelId, ModelDownloadProgress progress)
    {
        if (progress.Snapshot is null) return;
        lock (_gate)
        {
            var entry = _entries[modelId];
            if (!entry.Activity.IsBusy) return;
            entry.Activity = entry.Activity with { Transfer = progress.Snapshot };
        }

        Notify(modelId, filesChanged: false);
    }

    private void Finish(string modelId, CleanupModelActivity activity)
    {
        lock (_gate)
        {
            var entry = _entries[modelId];
            entry.Cancellation = null;
            entry.Activity = activity;
        }

        Notify(modelId, filesChanged: true);
    }

    private void Notify(string modelId, bool filesChanged) =>
        Changed?.Invoke(this, new CleanupModelActivityChange(modelId, filesChanged));
}
