namespace Muesli.Windows.Services;

public sealed record CudaPackInstallState(bool IsRunning, string Message, bool Failed = false)
{
    public static CudaPackInstallState Idle { get; } = new(false, "");
}

public sealed class CudaPackInstallation(
    Func<IProgress<ModelDownloadProgress>, CancellationToken, Task<ModelOperationResult>> install)
{
    private sealed class ProgressRelay(Action<ModelDownloadProgress> report) : IProgress<ModelDownloadProgress>
    {
        public void Report(ModelDownloadProgress value) => report(value);
    }

    private CancellationTokenSource? _running;
    private CudaPackInstallState _state = CudaPackInstallState.Idle;

    public event Action? Changed;

    public CudaPackInstallState State => Volatile.Read(ref _state);

    public async Task RunAsync()
    {
        var cancellation = new CancellationTokenSource();
        if (Interlocked.CompareExchange(ref _running, cancellation, null) is not null) return;
        Show(new(true, "Preparing the CUDA acceleration pack…"));
        var meter = new ModelTransferMeter();
        CudaPackInstallState outcome;
        try
        {
            var result = await install(new ProgressRelay(value => Show(new(true, meter.Describe(value)))), cancellation.Token);
            outcome = new(false, result.Text);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            outcome = new(false, "CUDA acceleration pack installation cancelled.");
        }
        catch (Exception exception)
        {
            outcome = new(false, $"CUDA acceleration pack failed: {exception.Message}", Failed: true);
        }

        Volatile.Write(ref _running, null);
        Show(outcome);
    }

    public void Cancel() => Volatile.Read(ref _running)?.Cancel();

    private void Show(CudaPackInstallState state)
    {
        Volatile.Write(ref _state, state);
        Changed?.Invoke();
    }
}
