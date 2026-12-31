namespace Muesli.Windows.Services;

public enum SpeakerSetupState { NotRequired, Missing, Preparing, Paused, Failed, Unavailable, Ready }

/// <summary>
/// One preparation per app, independent of which step (or window) is open. The native client
/// owns both files, integrity checks, cross-process locking, retry and partial downloads.
/// </summary>
public sealed class OnboardingSpeakerSetup(
    Func<bool> runtimeAvailable,
    Func<bool> verified,
    Func<CancellationToken, Task> prepare)
{
    private readonly object _gate = new();
    private CancellationTokenSource? _active;
    private Task _work = Task.CompletedTask;
    private SpeakerSetupState _last = SpeakerSetupState.Missing;

    public OnboardingSpeakerSetup() : this(
        () => NativeDiarizationClient.IsRuntimeAvailable,
        () => NativeDiarizationClient.IsReady,
        token => NativeDiarizationClient.EnsureModelsAsync(cancellationToken: token)) { }

    public event Action? Changed;

    public static bool ModelsReady(bool transcriptionReady, SpeakerSetupState speakers) =>
        transcriptionReady && speakers is SpeakerSetupState.NotRequired or SpeakerSetupState.Ready;

    public SpeakerSetupState State(string? useCase)
    {
        if (!OnboardingUseCases.IncludesMeetings(useCase)) return SpeakerSetupState.NotRequired;
        lock (_gate)
        {
            if (_active is not null) return SpeakerSetupState.Preparing;
            if (!runtimeAvailable()) return SpeakerSetupState.Unavailable;
            // Recheck on resume and Finish. Another process can repair or delete the cache.
            return verified() ? SpeakerSetupState.Ready : _last;
        }
    }

    public Task StartAsync(string? useCase)
    {
        Task work;
        lock (_gate)
        {
            var state = State(useCase);
            if (state == SpeakerSetupState.Preparing) return _work;
            if (state is not (SpeakerSetupState.Missing or SpeakerSetupState.Paused or SpeakerSetupState.Failed))
                return Task.CompletedTask;

            var source = _active = new CancellationTokenSource();
            work = _work = Task.Run(() => PrepareAsync(source));
        }
        Changed?.Invoke();
        return work;
    }

    public void Pause()
    {
        lock (_gate) _active?.Cancel();
    }

    private async Task PrepareAsync(CancellationTokenSource source)
    {
        var result = SpeakerSetupState.Failed;
        try
        {
            await prepare(source.Token).ConfigureAwait(false);
            // A successful transfer alone is insufficient. Only State can report Ready.
            if (verified()) result = SpeakerSetupState.Missing;
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            result = SpeakerSetupState.Paused;
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Speaker setup failed ({0})", error.GetType().Name);
        }
        finally
        {
            lock (_gate)
            {
                _last = result;
                _active = null;
            }
            source.Dispose();
            Changed?.Invoke();
        }
    }
}
