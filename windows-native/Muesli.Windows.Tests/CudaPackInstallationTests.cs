using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class CudaPackInstallationTests
{
    [Fact]
    public async Task ASecondStartWhileInstallingDoesNothing()
    {
        var starts = 0;
        var finish = new TaskCompletionSource<ModelOperationResult>();
        var pack = new CudaPackInstallation((_, _) => { starts++; return finish.Task; });

        var first = pack.RunAsync();
        await pack.RunAsync();
        Assert.True(pack.State.IsRunning);
        finish.SetResult(new ModelOperationResult("Installed."));
        await first;

        Assert.Equal(1, starts);
        Assert.Equal(new CudaPackInstallState(false, "Installed."), pack.State);
    }

    [Fact]
    public async Task APageOpenedLaterSeesTheProgressAndCanCancel()
    {
        var pack = new CudaPackInstallation(async (progress, token) =>
        {
            progress.Report(new ModelDownloadProgress("Downloading the pack", 50, 100));
            await Task.Delay(Timeout.Infinite, token);
            return new ModelOperationResult("Installed.");
        });
        var run = pack.RunAsync();

        Assert.True(pack.State.IsRunning);
        Assert.Contains("Downloading the pack", pack.State.Message, StringComparison.Ordinal);
        pack.Cancel();
        await run;

        Assert.False(pack.State.IsRunning);
        Assert.False(pack.State.Failed);
        Assert.Contains("cancelled", pack.State.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedInstallIsReportedAndCanBeStartedAgain()
    {
        var fail = true;
        var pack = new CudaPackInstallation((_, _) => fail
            ? Task.FromException<ModelOperationResult>(new IOException("No network."))
            : Task.FromResult(new ModelOperationResult("Installed.")));

        await pack.RunAsync();
        Assert.True(pack.State.Failed);
        Assert.Contains("No network.", pack.State.Message, StringComparison.Ordinal);

        fail = false;
        await pack.RunAsync();
        Assert.Equal(new CudaPackInstallState(false, "Installed."), pack.State);
    }
}
