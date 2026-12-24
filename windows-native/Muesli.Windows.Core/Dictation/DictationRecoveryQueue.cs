namespace Muesli.Windows.Services;

public enum DictationRetryOutcome
{
    Recovered,
    RecoveredButRecordingRemains,
    Failed,
    Cancelled,
    Refused
}

public sealed record DictationRetryResult(DictationRetryOutcome Outcome, string Message, string? Text = null, bool NeedsRestart = false);

public sealed class DictationRecoveryQueue(
    DictationRecoveryStore store,
    Func<string, CancellationToken, Task<string>> transcribe,
    Action<FailedDictation, string> saveToHistory,
    Func<string> modelName)
{
    private readonly object _gate = new();
    private CancellationTokenSource? _retry;
    private IReadOnlyList<FailedDictation> _items = [];

    public event Action? Changed;

    public DictationRecoveryStore Store { get; } = store;
    public IReadOnlyList<FailedDictation> Items => Volatile.Read(ref _items);
    public Guid? RetryingId { get; private set; }

    public void Refresh()
    {
        Volatile.Write(ref _items, Store.Recordings());
        Changed?.Invoke();
    }

    public async Task<DictationRetryResult> RetryAsync(Guid id)
    {
        var cancellation = new CancellationTokenSource();
        lock (_gate)
        {
            if (_retry is not null || Items.FirstOrDefault(item => item.Id == id) is null)
            {
                cancellation.Dispose();
                return new DictationRetryResult(DictationRetryOutcome.Refused, "Another recording is being retried.");
            }

            _retry = cancellation;
            RetryingId = id;
        }

        Changed?.Invoke();
        try
        {
            return await RetryCoreAsync(Items.First(item => item.Id == id), cancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _retry = null;
                RetryingId = null;
            }

            cancellation.Dispose();
            Refresh();
        }
    }

    public void CancelRetry()
    {
        lock (_gate) _retry?.Cancel();
    }

    public void Discard(Guid id)
    {
        lock (_gate)
        {
            if (RetryingId == id) throw new InvalidOperationException("This recording is being retried. Cancel the retry first.");
        }

        Store.Discard(id);
        Refresh();
    }

    public void DiscardAll()
    {
        lock (_gate)
        {
            if (_retry is not null) throw new InvalidOperationException("A recording is being retried. Cancel the retry first.");
        }

        Store.DiscardAll();
        Refresh();
    }

    private async Task<DictationRetryResult> RetryCoreAsync(FailedDictation record, CancellationToken cancellationToken)
    {
        var saved = false;
        try
        {
            var text = (await transcribe(Store.RequireAudio(record.Id), cancellationToken).ConfigureAwait(false)).Trim();
            cancellationToken.ThrowIfCancellationRequested();
            if (text.Length == 0) throw new DictationRecoveryException(DictationRecoveryFailure.EmptyTranscript);
            saveToHistory(record, text);
            saved = true;
            Store.Discard(record.Id);
            return new DictationRetryResult(DictationRetryOutcome.Recovered, "Your dictation was recovered and saved to Dictations.", text);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new DictationRetryResult(DictationRetryOutcome.Cancelled, "Retry cancelled. The recording is still available.");
        }
        catch (Exception exception) when (saved)
        {
            return new DictationRetryResult(
                DictationRetryOutcome.RecoveredButRecordingRemains,
                $"The text was saved to Dictations, but the recording could not be removed. Discard it when you no longer need it. {exception.Message}");
        }
        catch (Exception exception)
        {
            var reason = DictationFailureText.Reason(exception, modelName());
            var message = exception is DictationRecoveryException ? reason : $"{reason} The recording is still available.";
            return new DictationRetryResult(DictationRetryOutcome.Failed, message, NeedsRestart: exception is GpuDeviceLostException);
        }
    }
}
