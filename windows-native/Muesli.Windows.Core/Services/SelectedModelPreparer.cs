namespace Muesli.Windows.Services;

public enum ModelPreparationState
{
    Preparing,
    Ready,
    Failed
}

/// <summary>What the app is doing with the dictation model the user selected.</summary>
public sealed record ModelPreparation(string ModelId, ModelPreparationState State, Exception? Failure = null);

/// <summary>
/// Loads and warms the dictation model as soon as it is selected, as macOS does, so the first
/// dictation does not wait for it. Only the latest selection matters: one made while another model is
/// still loading replaces any that were waiting. A selection made during a dictation waits for
/// <see cref="Resume"/>, so the model that is transcribing is never taken away.
/// </summary>
public sealed class SelectedModelPreparer(
    Func<string, Task> prepare,
    Func<bool> isDictating,
    Action<string, Exception>? reportFailure = null) : IDisposable
{
    private readonly object _gate = new();
    private string? _requested;
    private bool _running;
    private bool _disposed;
    private ModelPreparation? _current;

    /// <summary>The latest selection's state, or null before the first one.</summary>
    public ModelPreparation? Current => Volatile.Read(ref _current);

    /// <summary>Raised on a background thread.</summary>
    public event Action<ModelPreparation>? Changed;

    public void Request(string modelId)
    {
        lock (_gate)
        {
            _requested = modelId;
        }

        Resume();
    }

    /// <summary>
    /// The selected model's files may have changed. Files that went missing end what is known about
    /// the model, so it is prepared again once they are back. A model whose files stayed in place is
    /// not prepared twice, even after a failure: the app reports a finished preparation here too, so
    /// that would retry without end.
    /// </summary>
    public void FilesChanged(string modelId, bool ready)
    {
        lock (_gate)
        {
            var known = _current?.ModelId == modelId;
            if (!ready)
            {
                if (known && _current!.State != ModelPreparationState.Preparing)
                {
                    Volatile.Write(ref _current, null);
                }

                return;
            }

            if (known)
            {
                return;
            }
        }

        Request(modelId);
    }

    /// <summary>Starts a selection that was waiting for a dictation to finish. Cheap when there is none.</summary>
    public void Resume()
    {
        lock (_gate)
        {
            if (_running || _disposed || _requested is null)
            {
                return;
            }

            _running = true;
        }

        _ = Task.Run(RunAsync);
    }

    /// <summary>A dictation produced text with this model, so an earlier failure to load it is over.</summary>
    public void ReportWorking(string modelId)
    {
        if (Current is { State: ModelPreparationState.Failed } failed && failed.ModelId == modelId)
        {
            Publish(new ModelPreparation(modelId, ModelPreparationState.Ready));
        }
    }

    private async Task RunAsync()
    {
        while (true)
        {
            string modelId;
            lock (_gate)
            {
                if (_disposed || _requested is null || isDictating())
                {
                    _running = false;
                    return;
                }

                modelId = _requested;
                _requested = null;
            }

            Publish(new ModelPreparation(modelId, ModelPreparationState.Preparing));
            ModelPreparation outcome;
            try
            {
                await prepare(modelId).ConfigureAwait(false);
                outcome = new ModelPreparation(modelId, ModelPreparationState.Ready);
            }
            catch (Exception exception)
            {
                outcome = new ModelPreparation(modelId, ModelPreparationState.Failed, exception);
                if (!_disposed)
                {
                    reportFailure?.Invoke(modelId, exception);
                }
            }

            Publish(outcome);
        }
    }

    private void Publish(ModelPreparation preparation)
    {
        lock (_gate)
        {
            // A newer selection reports for itself; this one no longer concerns the user.
            if (_disposed || (_requested is not null && _requested != preparation.ModelId))
            {
                return;
            }

            Volatile.Write(ref _current, preparation);
        }

        try
        {
            Changed?.Invoke(preparation);
        }
        catch (Exception exception)
        {
            // A listener that fails must not stop later selections from being prepared.
            reportFailure?.Invoke(preparation.ModelId, exception);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }
    }
}
