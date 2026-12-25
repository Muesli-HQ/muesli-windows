namespace Muesli.Windows.Tests;

public sealed class SelectedModelPreparerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Selecting_a_model_prepares_it_and_reports_both_states()
    {
        var host = new Host();

        host.Preparer.Request("nano");
        await host.Until(ModelPreparationState.Ready, "nano");

        Assert.Equal(["nano"], host.Prepared);
        Assert.Equal([("nano", ModelPreparationState.Preparing), ("nano", ModelPreparationState.Ready)], host.States);
    }

    [Fact]
    public async Task Only_the_latest_selection_is_prepared_after_one_that_is_still_loading()
    {
        var host = new Host();
        var loading = host.Block("first");

        host.Preparer.Request("first");
        await host.Started("first");
        host.Preparer.Request("skipped");
        host.Preparer.Request("last");
        loading.SetResult();
        await host.Until(ModelPreparationState.Ready, "last");

        Assert.Equal(["first", "last"], host.Prepared);
        // The replaced model never claims to be ready.
        Assert.DoesNotContain(("first", ModelPreparationState.Ready), host.States);
    }

    [Fact]
    public async Task A_selection_made_during_a_dictation_waits_for_it_to_end()
    {
        var host = new Host { Dictating = true };

        host.Preparer.Request("nano");
        await Task.Delay(100);
        Assert.Empty(host.Prepared);

        host.Dictating = false;
        // The first attempt may still be winding down, exactly as when a dictation ends.
        for (var i = 0; i < 100 && host.Prepared.Count == 0; i++)
        {
            host.Preparer.Resume();
            await Task.Delay(20);
        }

        await host.Until(ModelPreparationState.Ready, "nano");
        Assert.Equal(["nano"], host.Prepared);
    }

    [Fact]
    public async Task A_failure_is_reported_until_the_model_works_and_does_not_block_the_next_selection()
    {
        var host = new Host();
        host.Block("broken").SetException(new InvalidOperationException("missing file"));

        host.Preparer.Request("broken");
        await host.Until(ModelPreparationState.Failed, "broken");
        Assert.Equal(["broken"], host.Failures);

        host.Preparer.ReportWorking("other");
        Assert.Equal(ModelPreparationState.Failed, host.Preparer.Current!.State);
        Assert.Equal("missing file", host.Preparer.Current.Failure!.Message);
        host.Preparer.ReportWorking("broken");
        Assert.Equal(ModelPreparationState.Ready, host.Preparer.Current!.State);

        host.Preparer.Request("nano");
        await host.Until(ModelPreparationState.Ready, "nano");
    }

    [Theory]
    [InlineData(false, ModelPreparationState.Ready)]
    [InlineData(true, ModelPreparationState.Failed)]
    public async Task A_model_downloaded_again_is_prepared_again(bool fails, ModelPreparationState first)
    {
        var host = new Host();
        if (fails) host.Block("nano").SetException(new InvalidOperationException("damaged file"));
        host.Preparer.FilesChanged("nano", ready: true);
        await host.Until(first, "nano");
        host.Unblock("nano");

        // Its files went missing, then a new download finished.
        host.Preparer.FilesChanged("nano", ready: false);
        Assert.Null(host.Preparer.Current);
        host.Preparer.FilesChanged("nano", ready: true);

        await host.UntilCurrent(ModelPreparationState.Ready);
        Assert.Equal(["nano", "nano"], host.Prepared);
    }

    [Fact]
    public async Task A_finished_preparation_reported_as_a_file_change_does_not_start_another()
    {
        // The app raises the same event for a finished preparation as for changed files.
        var host = new Host();
        host.Preparer.Changed += preparation => host.Preparer.FilesChanged(preparation.ModelId, ready: true);
        host.Block("broken").SetException(new InvalidOperationException("cannot load"));

        host.Preparer.Request("broken");
        await host.UntilCurrent(ModelPreparationState.Failed);
        await Task.Delay(100);
        Assert.Equal(["broken"], host.Prepared);

        host.Preparer.Request("nano");
        await host.Until(ModelPreparationState.Ready, "nano");
        await Task.Delay(100);
        Assert.Equal(["broken", "nano"], host.Prepared);
    }

    [Fact]
    public async Task A_listener_that_throws_does_not_stop_later_preparations()
    {
        var host = new Host();
        host.Preparer.Changed += _ => throw new InvalidOperationException("listener");

        host.Preparer.Request("one");
        await host.Until(ModelPreparationState.Ready, "one");
        host.Preparer.Request("two");
        await host.Until(ModelPreparationState.Ready, "two");
    }

    [Fact]
    public async Task Nothing_is_prepared_after_disposal()
    {
        var host = new Host();
        host.Preparer.Dispose();

        host.Preparer.Request("nano");
        await Task.Delay(100);

        Assert.Empty(host.Prepared);
    }

    private sealed class Host
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, TaskCompletionSource> _blocks = [];
        private readonly List<string> _prepared = [];
        private readonly List<string> _failures = [];
        private readonly List<(string, ModelPreparationState)> _states = [];
        private volatile bool _dictating;

        public Host()
        {
            Preparer = new SelectedModelPreparer(PrepareAsync, () => _dictating, (id, _) =>
            {
                lock (_gate) _failures.Add(id);
            });
            Preparer.Changed += preparation =>
            {
                lock (_gate) _states.Add((preparation.ModelId, preparation.State));
            };
        }

        public SelectedModelPreparer Preparer { get; }
        public bool Dictating { set => _dictating = value; }
        public List<string> Prepared { get { lock (_gate) return [.. _prepared]; } }
        public List<string> Failures { get { lock (_gate) return [.. _failures]; } }
        public List<(string, ModelPreparationState)> States { get { lock (_gate) return [.. _states]; } }

        public TaskCompletionSource Block(string id) => _blocks[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Unblock(string id) => _blocks.Remove(id);

        public Task UntilCurrent(ModelPreparationState state) => WaitFor(() => Preparer.Current?.State == state);

        public Task Started(string id) => WaitFor(() => Prepared.Contains(id));

        public Task Until(ModelPreparationState state, string id) => WaitFor(() => States.Contains((id, state)));

        private static async Task WaitFor(Func<bool> condition)
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(started.Elapsed < Timeout, "Timed out.");
                await Task.Delay(10);
            }
        }

        private Task PrepareAsync(string id)
        {
            lock (_gate) _prepared.Add(id);
            return _blocks.TryGetValue(id, out var block) ? block.Task : Task.CompletedTask;
        }
    }
}
