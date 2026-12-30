namespace Muesli.Windows.Core.Services;

public enum StoreUpdateResult { Deferred, Current, Available, Interrupted, Completed, Unavailable }

// Checks run on the UI dispatcher. Capture starts can also arrive from the keyboard hook.
public sealed class StoreUpdatePolicy(Func<bool> busy, Func<Task<Func<Task<bool>>?>> findUpdate)
{
    private readonly object _gate = new();
    private int _workers;
    private bool _installing;
    private bool _checking;
    public DateTimeOffset NextCheck { get; private set; }
    public DateTimeOffset RemindAfter { get; set; }

    public bool Busy
    {
        get { lock (_gate) return _installing || _workers != 0 || busy(); }
    }

    public IDisposable? TryEnterWork()
    {
        lock (_gate)
        {
            if (_installing) return null;
            _workers++;
            return new Lease(this);
        }
    }

    private sealed class Lease(StoreUpdatePolicy policy) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                lock (policy._gate) policy._workers--;
        }
    }

    public async Task<StoreUpdateResult> CheckAsync(DateTimeOffset now, bool manual = false, bool install = false)
    {
        if (_checking || Busy || (!manual && (now < NextCheck || now < RemindAfter)))
            return StoreUpdateResult.Deferred;

        _checking = true;
        try
        {
            // Never hold a capture lock across a network lookup. Refresh even on Update now.
            var request = await findUpdate();
            lock (_gate)
            {
                if (_workers != 0 || busy()) return StoreUpdateResult.Deferred;
                NextCheck = now.AddHours(6);
                if (request is null) return StoreUpdateResult.Current;
                if (!install) return StoreUpdateResult.Available;
                _installing = true;
            }
            return await request() ? StoreUpdateResult.Completed : StoreUpdateResult.Interrupted;
        }
        catch (Exception)
        {
            NextCheck = now.AddMinutes(30);
            return StoreUpdateResult.Unavailable;
        }
        finally
        {
            lock (_gate) _installing = false;
            _checking = false;
        }
    }
}
