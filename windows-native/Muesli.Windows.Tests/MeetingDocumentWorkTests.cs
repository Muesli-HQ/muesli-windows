using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.Tests;

public sealed class MeetingDocumentWorkTests
{
    private const string MeetingId = "meet_1";

    [Fact]
    public async Task EndingTheWorkWaitsUntilItHasClosedTheRecording()
    {
        using var directory = new TestDirectory();
        var recording = Path.Combine(directory.Path, "system.wav");
        await File.WriteAllBytesAsync(recording, [1, 2, 3]);
        var work = new MeetingDocumentWork();
        var closing = new TaskCompletionSource();
        var running = work.RunAsync(MeetingId, "Re-transcribing", async cancellationToken =>
        {
            using var reader = File.OpenRead(recording);
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            finally { await closing.Task; }
            return true;
        });

        var ended = work.EndAsync(MeetingId);
        Assert.False(ended.IsCompleted);
        Assert.Throws<IOException>(() => File.Delete(recording));

        closing.SetResult();
        await ended;
        File.Delete(recording);
        Assert.False(File.Exists(recording));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task WaitingForTheWorkLetsItFinish()
    {
        var work = new MeetingDocumentWork();
        var finish = new TaskCompletionSource<string>();
        var running = work.RunAsync(MeetingId, "Re-transcribing", _ => finish.Task);

        var done = work.WhenDoneAsync(MeetingId);
        Assert.False(done.IsCompleted);
        Assert.True(work.WhenDoneAsync("meet_2").IsCompleted);

        finish.SetResult("new transcript");
        await done;
        Assert.False(work.IsRunning);
        Assert.Equal("new transcript", await running);
    }
}
