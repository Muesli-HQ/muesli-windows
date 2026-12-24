using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class MeetingCaptureHealthTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    [Fact]
    public void AMicrophoneThatStopsDeliveringIsRestartedWithACooldownAndACap()
    {
        var recovery = new MeetingMicrophoneRecovery(Start);
        var stalled = Snapshot(MeetingChannelHealth.Healthy, lastCallback: Start.AddSeconds(10), lastSignal: Start.AddSeconds(10));

        Assert.False(recovery.ShouldRestart(stalled, false, Start.AddSeconds(13)));
        Assert.True(recovery.ShouldRestart(stalled, false, Start.AddSeconds(14)));
        Assert.False(recovery.ShouldRestart(stalled, false, Start.AddSeconds(20)));
        Assert.True(recovery.ShouldRestart(stalled, false, Start.AddSeconds(29)));
        Assert.True(recovery.ShouldRestart(stalled, false, Start.AddSeconds(44)));
        Assert.False(recovery.ShouldRestart(stalled, false, Start.AddSeconds(200)));

        recovery.NoteCaptureStarted(Start.AddSeconds(200));
        for (var second = 201; second <= 212; second++)
        {
            Assert.False(recovery.ShouldRestart(
                Snapshot(MeetingChannelHealth.Healthy, Start.AddSeconds(second), Start.AddSeconds(second)), false, Start.AddSeconds(second)));
        }
        Assert.True(recovery.ShouldRestart(
            Snapshot(MeetingChannelHealth.Healthy, Start.AddSeconds(212), Start.AddSeconds(212)), false, Start.AddSeconds(217)));
    }

    [Fact]
    public void AMutedOrQuietMicrophoneIsNotTreatedAsBroken()
    {
        var recovery = new MeetingMicrophoneRecovery(Start);
        var now = Start.AddSeconds(30);
        Assert.False(recovery.ShouldRestart(Snapshot(MeetingChannelHealth.Silent, now, null), mutedByUser: true, now));
        Assert.False(recovery.ShouldRestart(Snapshot(MeetingChannelHealth.Silent, now, Start.AddSeconds(5)), mutedByUser: false, now));
        Assert.True(recovery.ShouldRestart(Snapshot(MeetingChannelHealth.Silent, now, null), mutedByUser: false, now));
    }

    [Fact]
    public void RemoteSilenceIsReportedOnlyWhenAMeetingAppWasNeverHeardAndClearsWithTheFirstSound()
    {
        var monitor = new MeetingAudioHealthMonitor(Start);
        var quickNote = new MeetingAudioHealthMonitor(Start, expectsRemoteAudio: false);
        for (var second = 0; second <= 50; second++)
        {
            foreach (var each in new[] { monitor, quickNote })
            {
                each.Note(Metrics(MeetingAudioChannel.Microphone, second, 0.2f));
                each.Note(Metrics(MeetingAudioChannel.System, second, 0));
            }
            if (second < 45) Assert.Empty(monitor.Evaluate(Start.AddSeconds(second)).Warnings);
        }
        Assert.Contains("remote speakers may be missing", Assert.Single(monitor.Evaluate(Start.AddSeconds(50)).Warnings), StringComparison.Ordinal);
        Assert.Empty(quickNote.Evaluate(Start.AddSeconds(50)).Warnings);

        monitor.Note(Metrics(MeetingAudioChannel.System, 51, 0.1f));
        Assert.Empty(monitor.Evaluate(Start.AddSeconds(51)).Warnings);
        for (var second = 52; second < 200; second++)
        {
            monitor.Note(Metrics(MeetingAudioChannel.Microphone, second, 0.2f));
            monitor.Note(Metrics(MeetingAudioChannel.System, second, 0));
        }
        Assert.Empty(monitor.Evaluate(Start.AddSeconds(200)).Warnings);
    }

    [Fact]
    public void AWarningDisappearsWithItsCauseUnlessItLasted()
    {
        var tracker = new MeetingHealthWarningTracker();
        Assert.Empty(tracker.Observe(["quiet"], Start));
        Assert.Equal(["quiet"], tracker.Active);
        Assert.Empty(tracker.Observe(["quiet"], Start.AddSeconds(30)));
        Assert.Empty(tracker.Observe([], Start.AddSeconds(31)));
        Assert.Empty(tracker.Active);
        Assert.Empty(tracker.Observe(["quiet"], Start.AddSeconds(100)));
        Assert.Equal(["quiet"], tracker.Observe(["quiet"], Start.AddSeconds(130)));
        Assert.Empty(tracker.Observe(["quiet"], Start.AddSeconds(200)));
    }

    private static MeetingChannelHealthSnapshot Snapshot(
        MeetingChannelHealth health, DateTimeOffset? lastCallback, DateTimeOffset? lastSignal) =>
        new(health, Start, lastCallback, lastSignal, 1, 0, 0, 0, null);

    private static MeetingAudioMetrics Metrics(MeetingAudioChannel channel, int second, float peak) =>
        new(channel, Start.AddSeconds(second), 16000, peak / 2, peak, 0);
}
