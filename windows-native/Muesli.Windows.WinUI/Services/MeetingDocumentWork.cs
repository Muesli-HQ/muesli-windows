namespace Muesli.Windows.WinUI.Services;

public sealed class MeetingDocumentWork
{
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);

    public event EventHandler? Changed;

    public bool IsRunning => _jobs.Count > 0;

    public bool IsRunningFor(string meetingId) => _jobs.ContainsKey(meetingId);

    public string Label(string meetingId) => _jobs.GetValueOrDefault(meetingId)?.Label ?? "";

    public double Percent(string meetingId) => _jobs.GetValueOrDefault(meetingId)?.Percent ?? 0;

    public void Cancel(string meetingId) => _jobs.GetValueOrDefault(meetingId)?.Cancellation.Cancel();

    public async Task WhenDoneAsync(string meetingId)
    {
        while (_jobs.TryGetValue(meetingId, out var job)) await job.Done.Task;
    }

    public async Task EndAsync(string meetingId)
    {
        while (_jobs.TryGetValue(meetingId, out var job))
        {
            job.Cancellation.Cancel();
            await job.Done.Task;
        }
    }

    public void Report(string meetingId, string label, double percent)
    {
        if (!_jobs.TryGetValue(meetingId, out var job)) return;
        job.Label = label;
        job.Percent = percent;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task<T> RunAsync<T>(string meetingId, string label, Func<CancellationToken, Task<T>> work)
    {
        using var cancellation = new CancellationTokenSource();
        var job = new Job(label, cancellation);
        if (!_jobs.TryAdd(meetingId, job))
            throw new InvalidOperationException("muesli is still working on this meeting. Try again when it is done.");
        Changed?.Invoke(this, EventArgs.Empty);
        try { return await work(cancellation.Token); }
        finally
        {
            _jobs.Remove(meetingId);
            job.Done.SetResult();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class Job(string label, CancellationTokenSource cancellation)
    {
        public string Label { get; set; } = label;
        public double Percent { get; set; }
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
