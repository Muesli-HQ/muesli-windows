using Muesli.Windows.Core.Services;
using Muesli.Windows.Services;
using NAudio.Wave;

namespace Muesli.Windows.Tests;

public sealed class DictationCaptureHealthTests : IDisposable
{
    private const int DiskFullCode = unchecked((int)0x80070070);
    private static readonly WaveFormat Format = new(16_000, 16, 1);
    private static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(20);
    private readonly string _root = Directory.CreateTempSubdirectory("muesli-capture-health-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task AQuickMicrophoneShowsNoAdvisory()
    {
        var events = new List<string>();
        await DictationCaptureHealth.WatchStartAsync(Task.CompletedTask, () => events.Add("slow"), () => events.Add("connected"), Soon);
        Assert.Empty(events);
    }

    [Fact]
    public async Task ASlowMicrophoneIsAnnouncedAndClearsOnTheFirstBuffer()
    {
        var events = new List<string>();
        var firstAudio = new TaskCompletionSource();
        var slow = new TaskCompletionSource();
        var watch = DictationCaptureHealth.WatchStartAsync(
            firstAudio.Task, () => { events.Add("slow"); slow.SetResult(); }, () => events.Add("connected"), Soon);

        await slow.Task;
        Assert.Equal(["slow"], events);
        firstAudio.SetResult();
        await watch;

        Assert.Equal(["slow", "connected"], events);
    }

    [Fact]
    public async Task AnAttemptThatEndsFirstSaysNothingMore()
    {
        var events = new List<string>();
        var firstAudio = new TaskCompletionSource();
        var slow = new TaskCompletionSource();
        var watch = DictationCaptureHealth.WatchStartAsync(firstAudio.Task, slow.SetResult, () => events.Add("connected"), Soon);

        await slow.Task;
        firstAudio.SetCanceled();
        await watch;

        Assert.Empty(events);
    }

    [Fact]
    public void AFullDiskIsReportedOnceAndLaterAudioIsStillAccepted()
    {
        var failures = new List<Exception>();
        var disk = new FillingStream(capacity: 10_000);
        using (var file = new CaptureWaveFile(Path.Combine(_root, "capture.wav"), Format, failures.Add, disk))
        {
            for (var buffer = 0; buffer < 20; buffer++) file.Write(new byte[1_000], 1_000);
        }

        Assert.True(DictationFailureText.IsDiskFull(Assert.Single(failures)));
    }

    [Fact]
    public void AudioWrittenBeforeTheDiskFilledStaysReadable()
    {
        var path = Path.Combine(_root, "interrupted.wav");
        using (var writer = new WaveFileWriter(path, Format)) writer.Write(new byte[32_000]);
        var bytes = File.ReadAllBytes(path);
        Array.Clear(bytes, 4, 4);
        Array.Clear(bytes, bytes.Length - 32_000 - 4, 4);
        File.WriteAllBytes(path, bytes);

        CaptureWaveFile.TryDescribeWrittenAudio(path);

        using var reader = new WaveFileReader(path);
        Assert.Equal(TimeSpan.FromSeconds(1), reader.TotalTime);
    }

    [Fact]
    public void CaptureProblemsAreNamedPlainlyAndShownAsWarnings()
    {
        var full = new IOException("There is not enough space on the disk.", DiskFullCode);
        var stopped = new InvalidOperationException("AUDCLNT_E_DEVICE_INVALIDATED");

        Assert.Null(DictationCaptureHealth.CapturedPartway(null));
        foreach (var status in new[]
                 {
                     DictationCaptureHealth.NothingCaptured(full), DictationCaptureHealth.NothingCaptured(stopped),
                     DictationCaptureHealth.CapturedPartway(full)!, DictationCaptureHealth.CapturedPartway(stopped)!
                 })
        {
            Assert.DoesNotContain("AUDCLNT", status);
            Assert.Equal(FloatingIndicatorState.Error, FloatingIndicatorStateClassifier.Classify(status, false, false));
        }
    }

    [Fact]
    public void AMicrophoneThatIsStillConnectingIsNotShownAsRecordingOrFailed() =>
        Assert.Equal(FloatingIndicatorState.Preparing, FloatingIndicatorStateClassifier.Classify(DictationCaptureHealth.StillConnecting, false, false));

    [Theory]
    [InlineData(FloatingIndicatorState.Preparing)]
    [InlineData(FloatingIndicatorState.Recording)]
    public void ThePillWidensForACaptureNotice(FloatingIndicatorState state)
    {
        var plain = FloatingIndicatorLayout.SizeFor(state, hovered: false);
        var notice = FloatingIndicatorLayout.SizeFor(state, hovered: false, recordingNotice: DictationCaptureHealth.StillConnectingTitle);
        Assert.True(notice.Width > plain.Width);
        Assert.Equal(plain.Height, notice.Height);
    }

    private sealed class FillingStream(int capacity) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Position + count > capacity) throw new IOException("There is not enough space on the disk.", DiskFullCode);
            base.Write(buffer, offset, count);
        }
    }
}
