using Muesli.Windows.Core.Services;

namespace Muesli.Windows.Tests;

public sealed class StoreUpdateTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    [Fact]
    public void ManualSummaryGuardsGenerationThroughPersistence()
    {
        var context = File.ReadAllText(TestRepositoryLayout.Combine(
            "windows-native", "Muesli.Windows.WinUI", "Services", "WinUiMeetingDetailContext.cs"));
        var method = context[context.IndexOf(" GenerateSummaryAsync(", StringComparison.Ordinal)..];
        method = method[..method.IndexOf("public async Task<RetranscriptionResult>", StringComparison.Ordinal)];
        var generation = method.IndexOf("await MeetingSummaryService.CreateSummaryResultAsync", StringComparison.Ordinal);
        Assert.Contains("using var activity = StoreUpdates.Policy.TryEnterWork();", method[..generation]);
        Assert.Contains("if (activity is null) throw", method[..generation]);
        Assert.Contains("_library.UpdateMeeting(updated)", method[generation..]);
    }

    [Fact]
    public async Task FinishingCaptureDoesNotReleaseAnotherNotesOperation()
    {
        var policy = new StoreUpdatePolicy(() => false,
            () => Task.FromResult<Func<Task<bool>>?>(() => Task.FromResult(true)));
        using var notes = policy.TryEnterWork();
        using (var capture = policy.TryEnterWork()) Assert.NotNull(capture);
        Assert.Equal(StoreUpdateResult.Deferred, await policy.CheckAsync(Now, true, true));
        notes!.Dispose();
        Assert.Equal(StoreUpdateResult.Completed, await policy.CheckAsync(Now, true, true));
    }

    [Fact]
    public async Task BackgroundChecksNeverInstallAndRespectCooldownAndReminder()
    {
        int installs = 0;
        var policy = new StoreUpdatePolicy(() => false,
            () => Task.FromResult<Func<Task<bool>>?>(() => Task.FromResult(++installs == 1)));
        Assert.Equal(StoreUpdateResult.Available, await policy.CheckAsync(Now));
        Assert.Equal(StoreUpdateResult.Deferred, await policy.CheckAsync(Now.AddHours(5)));
        policy.RemindAfter = Now.AddDays(1);
        Assert.Equal(StoreUpdateResult.Deferred, await policy.CheckAsync(Now.AddHours(7)));
        Assert.Equal(StoreUpdateResult.Available, await policy.CheckAsync(Now.AddHours(8), manual: true));
        Assert.Equal(StoreUpdateResult.Available, await policy.CheckAsync(Now.AddDays(1)));
        Assert.Equal(0, installs);
    }

    [Fact]
    public async Task CaptureDuringLookupWinsAndConcurrentCheckIsSkipped()
    {
        var lookup = new TaskCompletionSource<Func<Task<bool>>?>();
        var policy = new StoreUpdatePolicy(() => false, () => lookup.Task);
        var pending = policy.CheckAsync(Now, manual: true, install: true);
        Assert.Equal(StoreUpdateResult.Deferred, await policy.CheckAsync(Now, manual: true));
        using var recording = policy.TryEnterWork();
        Assert.NotNull(recording);
        lookup.SetResult(() => throw new InvalidOperationException());
        Assert.Equal(StoreUpdateResult.Deferred, await pending);
    }

    [Fact]
    public async Task ActiveSessionsBlockEvenAfterStartupLeaseEnds()
    {
        bool busy = true;
        var policy = new StoreUpdatePolicy(() => busy, () =>
        {
            busy = true;
            return Task.FromResult<Func<Task<bool>>?>(() => Task.FromResult(true));
        });
        Assert.Equal(StoreUpdateResult.Deferred, await policy.CheckAsync(Now, true, true));
        busy = false;
        Assert.Equal(StoreUpdateResult.Deferred, await policy.CheckAsync(Now, true, true));
    }

    [Theory]
    [InlineData(true, StoreUpdateResult.Completed)]
    [InlineData(false, StoreUpdateResult.Interrupted)]
    [InlineData(null, StoreUpdateResult.Unavailable)]
    public async Task ConsentBlocksCaptureAndAlwaysReleasesGate(bool? outcome, StoreUpdateResult expected)
    {
        var consent = new TaskCompletionSource<bool>();
        var policy = new StoreUpdatePolicy(() => false,
            () => Task.FromResult<Func<Task<bool>>?>(() => consent.Task));
        var update = policy.CheckAsync(Now, true, true);
        Assert.Null(policy.TryEnterWork());
        if (outcome is bool success) consent.SetResult(success);
        else consent.SetException(new IOException());
        Assert.Equal(expected, await update);
        using var work = policy.TryEnterWork();
        Assert.NotNull(work);
    }

    [Fact]
    public async Task OfflineCheckBacksOffAndManualCheckRefreshesStaleOffer()
    {
        int calls = 0;
        var policy = new StoreUpdatePolicy(() => false, () => ++calls switch
        {
            1 => throw new IOException(),
            2 => Task.FromResult<Func<Task<bool>>?>(() => Task.FromResult(true)),
            _ => Task.FromResult<Func<Task<bool>>?>(null)
        });
        Assert.Equal(StoreUpdateResult.Unavailable, await policy.CheckAsync(Now));
        Assert.Equal(StoreUpdateResult.Deferred, await policy.CheckAsync(Now.AddMinutes(29)));
        Assert.Equal(StoreUpdateResult.Available, await policy.CheckAsync(Now.AddMinutes(30)));
        Assert.Equal(StoreUpdateResult.Current, await policy.CheckAsync(Now.AddMinutes(31), true, true));
    }
}
