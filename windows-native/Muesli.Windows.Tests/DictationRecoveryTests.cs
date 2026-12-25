using Muesli.Windows.Services;
using NAudio.Wave;

namespace Muesli.Windows.Tests;

public sealed class DictationRecoveryTests : IDisposable
{
    private static readonly DateTimeOffset StartedAt = new(2026, 12, 23, 18, 51, 26, TimeSpan.FromHours(5.5));
    private readonly string _root = Directory.CreateTempSubdirectory("muesli-dictation-recovery-").FullName;
    private readonly DictationRecoveryStore _store;

    public DictationRecoveryTests() => _store = new DictationRecoveryStore(Path.Combine(_root, "Dictation Recovery"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void SavedRecordingOutlivesTheCaptureFile()
    {
        var capture = Recording("dictation-tmp-1.wav");
        var audio = File.ReadAllBytes(capture);

        var saved = Save(capture);
        File.Delete(capture);

        Assert.Equal(audio, File.ReadAllBytes(_store.RequireAudio(saved.Id)));
        Assert.Equal(saved, Assert.Single(_store.Recordings()));
    }

    [Fact]
    public void LaterDictationsDoNotReplaceASavedRecording()
    {
        var alias = Recording("last-dictation.wav", seconds: 1);
        var first = Save(alias);
        var firstLength = new FileInfo(_store.AudioPath(first.Id)).Length;
        File.Delete(alias);
        Recording("last-dictation.wav", seconds: 3);
        Save(alias);

        Assert.Equal(2, _store.Recordings().Count);
        Assert.Equal(firstLength, new FileInfo(_store.AudioPath(first.Id)).Length);
    }

    [Fact]
    public void RecordingsFromEarlierVersionsWithoutDetailsAreListed()
    {
        var id = Guid.NewGuid();
        var session = Directory.CreateDirectory(Path.Combine(_store.Directory, id.ToString().ToUpperInvariant())).FullName;
        File.Move(Recording("older.wav", seconds: 2), Path.Combine(session, "audio.wav"));
        File.WriteAllText(Path.Combine(session, "transcript.txt"), "half a sentence");

        var listed = Assert.Single(_store.Recordings());

        Assert.Equal(id, listed.Id);
        Assert.Equal(2, listed.DurationSeconds, precision: 1);
        Assert.Equal("half a sentence", listed.PartialTranscript);
    }

    [Fact]
    public void UnrelatedAndEmptyFoldersAreIgnored()
    {
        Directory.CreateDirectory(Path.Combine(_store.Directory, "notes"));
        Directory.CreateDirectory(Path.Combine(_store.Directory, Guid.NewGuid().ToString()));

        Assert.Empty(_store.Recordings());
    }

    [Fact]
    public void ARecordingWithNoAudioIsNotSaved()
    {
        var empty = Path.Combine(_root, "empty.wav");
        File.WriteAllBytes(empty, new byte[44]);

        Assert.Equal(DictationRecoveryFailure.NoCapturedAudio, Assert.Throws<DictationRecoveryException>(() => Save(empty)).Failure);
        Assert.Empty(_store.Recordings());
    }

    [Fact]
    public void DriverResetKeepsTheRecordingAndAsksForARestartWithoutProviderText()
    {
        var failure = Preserve(new GpuDeviceLostException("Cohere Nano", new Exception("CUDA failure 999: unknown error")));

        Assert.True(failure.NeedsRestart);
        Assert.NotNull(failure.Recovery);
        Assert.True(File.Exists(_store.AudioPath(failure.Recovery.Id)));
        Assert.Contains("graphics driver was reset", failure.Reason);
        Assert.DoesNotContain("CUDA", failure.Reason + failure.Recovery.FailureMessage + DictationFailureText.PillStatus(failure));
        Assert.Contains("Restart muesli", DictationFailureText.PillStatus(failure));
    }

    [Fact]
    public void APrivateDictationKeepsNoRecordingButStillAsksForARestart()
    {
        var capture = Recording("dictation-tmp-private.wav");

        var failure = DictationFailurePolicy.Preserve(
            new GpuDeviceLostException("Cohere Nano", new Exception("CUDA failure 999: unknown error")),
            null, capture, StartedAt, 20.9, "Cohere Nano", (_, _) => { });

        Assert.True(failure.NeedsRestart);
        Assert.False(failure.RecordingIsSaved);
        Assert.Null(failure.Recovery);
        Assert.Null(failure.KeptRecordingPath);
        Assert.Empty(_store.Recordings());
        Assert.Contains("Restart muesli", DictationFailureText.PillStatus(failure));
        Assert.DoesNotContain("saved", DictationFailureText.PillStatus(failure));
    }

    [Fact]
    public void UnknownEngineErrorsAreDescribedPlainly()
    {
        var failure = Preserve(new Exception("[ErrorCode:RuntimeException] Non-zero status code returned while running MatMul node."));

        Assert.Equal("Cohere Nano could not transcribe this recording.", failure.Reason);
        Assert.False(failure.NeedsRestart);
        Assert.Equal("Dictation failed. Your recording is saved.", DictationFailureText.PillStatus(failure));
    }

    [Fact]
    public void AnIncompleteLiveStreamKeepsItsPartialTranscript()
    {
        var failure = Preserve(new BufferedDictationFinalizer.IncompleteStream("decoder stopped", "the first half"));

        Assert.Equal("the first half", failure.Recovery?.PartialTranscript);
        Assert.Equal(DictationFailureText.LiveTranscriptionIncomplete, failure.Reason);
    }

    [Fact]
    public void WhenTheRecoveryFolderIsUnavailableTheOriginalIsMovedOutOfCleanup()
    {
        File.WriteAllText(_store.Directory, "a file where the folder should be");
        var capture = Recording("dictation-tmp-2.wav");

        var failure = Preserve(new Exception("engine"), capture);

        Assert.Null(failure.Recovery);
        Assert.True(failure.RecordingIsSaved);
        Assert.False(File.Exists(capture));
        Assert.True(File.Exists(failure.KeptRecordingPath));
        Assert.StartsWith("failed-dictation-", Path.GetFileName(failure.KeptRecordingPath));
    }

    [Theory]
    [InlineData(unchecked((int)0x80070070), true)]
    [InlineData(unchecked((int)0x80070027), true)]
    [InlineData(unchecked((int)0x80070020), false)]
    public void FullDisksAreRecognizedInsideWrappedErrors(int code, bool full) =>
        Assert.Equal(full, DictationFailureText.IsDiskFull(new InvalidOperationException("capture", new IOException("write", code))));

    [Fact]
    public void CancelledAndTemporaryCapturesAreNotKept()
    {
        Assert.False(DictationFailurePolicy.ShouldPreserve(new OperationCanceledException(), cancellationRequested: true, isTemporaryCapture: false));
        Assert.False(DictationFailurePolicy.ShouldPreserve(new Exception(), cancellationRequested: false, isTemporaryCapture: true));
        Assert.True(DictationFailurePolicy.ShouldPreserve(new Exception(), cancellationRequested: false, isTemporaryCapture: false));
    }

    [Fact]
    public async Task RetrySavesTheTextThenRemovesTheRecording()
    {
        var saved = Save(Recording("a.wav"));
        var history = new List<(string Id, string Text)>();
        var recordingExistedWhenSaved = false;
        var queue = Queue((_, _) => Task.FromResult(" recovered words "), (record, text) =>
        {
            recordingExistedWhenSaved = File.Exists(_store.AudioPath(record.Id));
            history.Add((record.HistoryId, text));
        });

        var result = await queue.RetryAsync(saved.Id);

        Assert.Equal(DictationRetryOutcome.Recovered, result.Outcome);
        Assert.Equal((saved.HistoryId, "recovered words"), Assert.Single(history));
        Assert.True(recordingExistedWhenSaved);
        Assert.Empty(queue.Items);
        Assert.False(File.Exists(_store.AudioPath(saved.Id)));
    }

    [Fact]
    public async Task AFailedRetryKeepsTheRecordingAndSaysSo()
    {
        var saved = Save(Recording("a.wav"));
        var queue = Queue((_, _) => throw new GpuDeviceLostException("Cohere Nano", new Exception("CUDA failure 999")), (_, _) => Assert.Fail("saved"));

        var result = await queue.RetryAsync(saved.Id);

        Assert.Equal(DictationRetryOutcome.Failed, result.Outcome);
        Assert.True(result.NeedsRestart);
        Assert.DoesNotContain("CUDA", result.Message);
        Assert.Single(queue.Items);
    }

    [Fact]
    public async Task ARetryThatHearsNothingKeepsTheRecording()
    {
        var saved = Save(Recording("a.wav"));
        var queue = Queue((_, _) => Task.FromResult("  "), (_, _) => Assert.Fail("saved"));

        var result = await queue.RetryAsync(saved.Id);

        Assert.Equal("No text was recognized. The recording is still available.", result.Message);
        Assert.Single(queue.Items);
    }

    [Fact]
    public async Task ACancelledRetryKeepsTheRecordingAndBlocksASecondRetryMeanwhile()
    {
        var saved = Save(Recording("a.wav"));
        var started = new TaskCompletionSource();
        var queue = Queue(async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return "";
        }, (_, _) => Assert.Fail("saved"));

        var retry = queue.RetryAsync(saved.Id);
        await started.Task;
        Assert.Equal(saved.Id, queue.RetryingId);
        Assert.Equal(DictationRetryOutcome.Refused, (await queue.RetryAsync(saved.Id)).Outcome);
        Assert.Throws<InvalidOperationException>(() => queue.Discard(saved.Id));
        queue.CancelRetry();

        Assert.Equal(DictationRetryOutcome.Cancelled, (await retry).Outcome);
        Assert.Null(queue.RetryingId);
        Assert.Single(queue.Items);
    }

    [Fact]
    public void DiscardRemovesOneRecordingAndDiscardAllRemovesTheRest()
    {
        var first = Save(Recording("a.wav"));
        Save(Recording("b.wav"));
        Save(Recording("c.wav"));
        var queue = Queue((_, _) => Task.FromResult(""), (_, _) => { });

        queue.Discard(first.Id);
        Assert.Equal(2, queue.Items.Count);
        queue.DiscardAll();
        Assert.Empty(queue.Items);
    }

    [Fact]
    public void ARecordingLeftByACrashIsOfferedForRetry()
    {
        Recording("dictation-tmp-crash.wav", seconds: 2);
        Recording("dictation-tmp-tap.wav", samples: 1_600);
        Recording("meeting-mic-other.wav", seconds: 2);

        DictationTemporaryAudioPolicy.KeepInterruptedRecordings(_root, _store, "Cohere Nano", (_, _) => Assert.Fail("reported"));

        var kept = Assert.Single(_store.Recordings());
        Assert.Equal(2, kept.DurationSeconds, precision: 1);
        Assert.Equal(DictationFailureText.Interrupted, kept.FailureMessage);
    }

    [Fact]
    public void ARecordingThatCouldNotBeFinishedKeepsEveryReadablePart()
    {
        var parts = new[] { Recording("dictation-tmp-one.wav", seconds: 2), Recording("dictation-tmp-two.wav", seconds: 3) };

        var failure = UnfinishedDictation.Keep(
            new CaptureFinalizationException(parts, new IOException("disk")), _store, "Cohere Nano", (_, _) => { });

        Assert.True(failure.RecordingIsSaved);
        Assert.Equal(DictationFailureText.CouldNotFinishRecording, failure.Reason);
        Assert.Equal([2, 3], _store.Recordings().Select(recording => (int)Math.Round(recording.DurationSeconds)).Order());
        Assert.All(parts, part => Assert.False(File.Exists(part)));
    }

    [Fact]
    public void AnUnfinishedPrivateRecordingIsRemoved()
    {
        var part = Recording("dictation-tmp-private.wav");

        var failure = UnfinishedDictation.Keep(
            new CaptureFinalizationException([part], new IOException("disk")), null, "Cohere Nano", (_, _) => { });

        Assert.False(failure.RecordingIsSaved);
        Assert.False(File.Exists(part));
        Assert.Empty(_store.Recordings());
    }

    [Fact]
    public void AnOpenLatestDictationFileDoesNotStopTheNewOne()
    {
        var recording = Recording("dictation-tmp-new.wav", seconds: 2);
        var latest = Recording("last-dictation.wav");
        using (File.Open(latest, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.False(AudioCaptureService.TryLinkOrCopyCapture(recording, latest));

        Assert.True(File.Exists(recording));
        Assert.True(AudioCaptureService.TryLinkOrCopyCapture(recording, latest));
        Assert.Equal(new FileInfo(recording).Length, new FileInfo(latest).Length);
    }

    [Fact]
    public void AnUnreadablePartDoesNotLoseTheOthers()
    {
        var good = Recording("dictation-tmp-good.wav", seconds: 2);
        var broken = Path.Combine(_root, "dictation-tmp-broken.wav");
        File.WriteAllBytes(broken, [1, 2, 3]);
        var merged = Path.Combine(_root, "dictation-merged-1.wav");

        AudioCaptureService.MergeSegments([good, broken], merged);

        Assert.Equal(2, DictationRecoveryStore.DurationSeconds(merged), precision: 1);
        Assert.Throws<InvalidDataException>(() => AudioCaptureService.MergeSegments([broken], merged));
    }

    private DictationRecoveryQueue Queue(Func<string, CancellationToken, Task<string>> transcribe, Action<FailedDictation, string> save)
    {
        var queue = new DictationRecoveryQueue(_store, transcribe, save, () => "Cohere Nano");
        queue.Refresh();
        return queue;
    }

    private DictationFailedException Preserve(Exception failure, string? capture = null) => DictationFailurePolicy.Preserve(
        failure, _store, capture ?? Recording("dictation-tmp-x.wav"), StartedAt, 20.9, "Cohere Nano", (_, _) => { });

    private FailedDictation Save(string wav) => _store.Save(wav, StartedAt, 20.9, "Cohere Nano", "The graphics driver was reset.");

    private string Recording(string name, int seconds = 1, int? samples = null)
    {
        var path = Path.Combine(_root, name);
        using var writer = new WaveFileWriter(path, new WaveFormat(16_000, 16, 1));
        writer.Write(new byte[2 * (samples ?? 16_000 * seconds)]);
        return path;
    }
}
