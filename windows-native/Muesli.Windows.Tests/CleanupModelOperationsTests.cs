using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class CleanupModelOperationsTests
{
    private const string Lite = CleanupModelCatalog.MuesliCleanupId;
    private const string Pro = CleanupModelCatalog.ProQwenId;

    private readonly CleanupModelOperations _operations = new();
    private readonly List<CleanupModelActivityChange> _changes = [];

    public CleanupModelOperationsTests() => _operations.Changed += (_, change) => _changes.Add(change);

    [Fact]
    public async Task AFinishedDownloadLeavesTheCardIdle()
    {
        Assert.True(await _operations.RunAsync(Lite, CleanupOperationKind.Download, (progress, _) =>
        {
            progress.Report(Halfway(Lite));
            Assert.Equal(0.5, _operations.ActivityOf(Lite).Transfer?.Fraction);
            return Task.CompletedTask;
        }));

        Assert.Equal(CleanupModelActivity.Idle, _operations.ActivityOf(Lite));
        Assert.Equal([false, false, true], _changes.Select(change => change.FilesChanged));
    }

    [Fact]
    public async Task PausingKeepsTheSavedProgress()
    {
        var started = new TaskCompletionSource();
        var download = _operations.RunAsync(Lite, CleanupOperationKind.Download, async (progress, token) =>
        {
            progress.Report(Halfway(Lite));
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        });
        await started.Task;

        _operations.Pause(Lite);
        Assert.False(await download);

        var activity = _operations.ActivityOf(Lite);
        Assert.True(activity.IsPaused);
        Assert.False(activity.IsBusy);
        Assert.Equal(ModelDownloadPhase.Paused, activity.Transfer?.Phase);
        Assert.Equal(0.5, activity.Transfer?.Fraction);
        Assert.Equal("", activity.Failure);
    }

    [Fact]
    public async Task ModelsDownloadSideBySideButOneModelRunsOnce()
    {
        var release = new TaskCompletionSource();
        var lite = _operations.RunAsync(Lite, CleanupOperationKind.Download, (_, _) => release.Task);
        var pro = _operations.RunAsync(Pro, CleanupOperationKind.Download, (_, _) => release.Task);

        Assert.True(_operations.ActivityOf(Lite).IsBusy);
        Assert.True(_operations.ActivityOf(Pro).IsBusy);
        Assert.False(await _operations.RunAsync(Lite, CleanupOperationKind.Delete, (_, _) => throw new InvalidOperationException("must not start")));

        release.SetResult();
        Assert.True(await lite);
        Assert.True(await pro);
    }

    [Fact]
    public async Task AFailureStaysUntilTheNextAttempt()
    {
        Assert.False(await _operations.RunAsync(Lite, CleanupOperationKind.Download, (_, _) => throw new IOException("The disk is full.")));
        Assert.Equal("The disk is full.", _operations.ActivityOf(Lite).Failure);

        await _operations.RunAsync(Lite, CleanupOperationKind.Download, (_, _) =>
        {
            Assert.Equal("", _operations.ActivityOf(Lite).Failure);
            return Task.CompletedTask;
        });
        Assert.Equal("", _operations.ActivityOf(Lite).Failure);
    }

    [Fact]
    public async Task ADeleteCannotBePaused()
    {
        var release = new TaskCompletionSource();
        var delete = _operations.RunAsync(Lite, CleanupOperationKind.Delete, (_, token) =>
        {
            token.ThrowIfCancellationRequested();
            return release.Task;
        });

        _operations.Pause(Lite);
        Assert.False(_operations.ActivityOf(Lite).IsPausing);

        release.SetResult();
        Assert.True(await delete);
    }

    private static ModelDownloadProgress Halfway(string id) =>
        new ModelDownloadSnapshot(id, ModelDownloadPhase.Downloading, "model.gguf", 50, 100, 0, 1, 10, TimeSpan.FromSeconds(5), 0, "")
            .ToProgress("Downloading");
}
