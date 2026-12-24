using Muesli.Windows.Services;
using NAudio.Wave;

namespace Muesli.Windows.Tests;

public sealed class MeetingAudioPreservationTests
{
    private static readonly DateTimeOffset Started = DateTimeOffset.UtcNow.AddMinutes(-30);

    [Fact]
    public void SecuringAPartNeedsNoSecondCopyOfTheAudio()
    {
        using var directory = new TestDirectory();
        var (store, journal) = NewSession(directory);
        var live = LivePath(store, journal, MeetingAudioChannel.Microphone, 0);
        WriteTone(live, seconds: 1);

        journal = store.AppendPart(journal, MeetingAudioChannel.Microphone, live, 0);
        var part = Path.Combine(store.GetSessionDirectory(journal.SessionId), Assert.Single(journal.MicrophoneParts));
        File.WriteAllText(live, "gone");

        Assert.Equal("gone", File.ReadAllText(part));
    }

    [Fact]
    public async Task AMergeFailureThatDeletesTheCaptureFilesKeepsEverySegmentAndItsPlaceInTheMeeting()
    {
        using var directory = new TestDirectory();
        var (store, journal) = NewSession(directory);
        var first = LivePath(store, journal, MeetingAudioChannel.Microphone, 1_000);
        var second = LivePath(store, journal, MeetingAudioChannel.Microphone, 62_000);
        WriteTone(first, seconds: 2);
        WriteTone(second, seconds: 3);
        var session = NewCaptureSession(store, () => journal, updated => journal = updated, out var warnings);

        var held = store.HoldLiveCaptures(journal, MeetingAudioChannel.Microphone);
        await session.SecureCaptureAsync(MeetingAudioChannel.Microphone, held, 1_400, () =>
        {
            File.Delete(first);
            File.Delete(second);
            throw new IOException("There is not enough space on the disk.");
        });

        Assert.Equal(2, journal.MicrophoneParts.Count);
        Assert.Equal([1_400L, 62_000L], journal.MicrophonePartOffsetsMs);
        Assert.Empty(warnings);
        Assert.Empty(Directory.GetFiles(store.GetSessionDirectory(journal.SessionId), "*.held.wav"));
        Assert.Equal(5_000, store.PartDurationsMs(journal, MeetingAudioChannel.Microphone).Sum());
    }

    [Fact]
    public async Task ACaptureThatCannotBeSecuredIsLeftOnDiskAndRecoveredLater()
    {
        using var directory = new TestDirectory();
        var (store, journal) = NewSession(directory);
        var live = LivePath(store, journal, MeetingAudioChannel.System, 5_000);
        WriteTone(live, seconds: 1);
        var session = NewCaptureSession(store, () => journal, updated => journal = updated, out var warnings);
        var held = store.HoldLiveCaptures(journal, MeetingAudioChannel.System);

        using (new FileStream(held[0].Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await session.SecureCaptureAsync(MeetingAudioChannel.System, held, 5_000, () =>
                Task.FromException<CapturedAudio>(new IOException("busy")));
        }

        Assert.Empty(journal.SystemParts);
        Assert.Single(warnings);
        Assert.True(store.HasUnlistedCapture(journal));
        var recovered = Assert.Single(store.DiscoverRecoverable()).Journal;
        Assert.Equal([5_000L], recovered.SystemPartOffsetsMs);
        Assert.False(store.HasUnlistedCapture(recovered));
    }

    [Fact]
    public void ACrashBetweenSecuringAPartAndDeletingTheCaptureDoesNotDuplicateTheAudio()
    {
        using var directory = new TestDirectory();
        var (store, journal) = NewSession(directory);
        var live = LivePath(store, journal, MeetingAudioChannel.Microphone, 0);
        WriteTone(live, seconds: 1);
        store.HoldLiveCaptures(journal, MeetingAudioChannel.Microphone);
        store.AppendPart(journal, MeetingAudioChannel.Microphone, live, 0);

        var recovered = Assert.Single(store.DiscoverRecoverable());

        Assert.Equal(1, recovered.MicrophonePartCount);
        Assert.Empty(Directory.GetFiles(
            store.GetSessionDirectory(journal.SessionId), $"{MeetingSessionJournalStore.MicrophoneCapturePrefix}*"));
    }

    [Fact]
    public void APartTheJournalNeverRecordedIsAdoptedInsteadOfOverwritten()
    {
        using var directory = new TestDirectory();
        var (store, journal) = NewSession(directory);
        var live = LivePath(store, journal, MeetingAudioChannel.Microphone, 0);
        WriteTone(live, seconds: 2);
        store.AppendPart(journal, MeetingAudioChannel.Microphone, live, 0);
        File.Delete(live);
        store.Save(journal);

        var recovered = Assert.Single(store.DiscoverRecoverable()).Journal;
        var next = LivePath(store, journal, MeetingAudioChannel.Microphone, 90_000);
        WriteTone(next, seconds: 1);
        recovered = store.AppendPart(recovered, MeetingAudioChannel.Microphone, next, 90_000);

        Assert.Equal(["microphone-part-0001.wav", "microphone-part-0002.wav"], recovered.MicrophoneParts);
        Assert.Equal([2_000L, 1_000L], store.PartDurationsMs(recovered, MeetingAudioChannel.Microphone));
    }

    [Fact]
    public void InterruptedCapturesKeepTheirPlaceInTheMeeting()
    {
        using var directory = new TestDirectory();
        var (store, journal) = NewSession(directory);
        WriteTone(LivePath(store, journal, MeetingAudioChannel.System, 120_000), seconds: 1);
        WriteTone(LivePath(store, journal, MeetingAudioChannel.System, 3_000), seconds: 1);

        var recovered = Assert.Single(store.DiscoverRecoverable()).Journal;

        Assert.Equal([3_000L, 120_000L], recovered.SystemPartOffsetsMs);
    }

    [Fact]
    public void AudioAnotherProgramHasOpenIsNeverMistakenForAnEmptyRecording()
    {
        using var directory = new TestDirectory();
        var (store, journal) = NewSession(directory);
        var live = LivePath(store, journal, MeetingAudioChannel.Microphone, 0);
        WriteTone(live, seconds: 1);

        using (new FileStream(live, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => store.AppendPart(journal, MeetingAudioChannel.Microphone, live, 0));
            Assert.Empty(store.DiscoverRecoverable());
        }

        Assert.True(File.Exists(live));
        Assert.Equal(1, Assert.Single(store.DiscoverRecoverable()).MicrophonePartCount);
    }

    [Fact]
    public void ALiveFileCanBeHeldWhileItIsStillBeingRecorded()
    {
        using var directory = new TestDirectory();
        var (store, journal) = NewSession(directory);
        var live = LivePath(store, journal, MeetingAudioChannel.Microphone, 0);
        using (var writer = new WaveFileWriter(live, new WaveFormat(16000, 16, 1)))
        {
            Assert.Single(store.HoldLiveCaptures(journal, MeetingAudioChannel.Microphone));
            writer.Write(new byte[32_000], 0, 32_000);
        }
        File.Delete(live);

        Assert.Equal(1, Assert.Single(store.DiscoverRecoverable()).MicrophonePartCount);
    }

    [Fact]
    public void DiskFullIsRecognisedHoweverItIsWrapped()
    {
        var full = new IOException("full", unchecked((int)0x80070070));
        Assert.True(MeetingDiskSpace.IsDiskFull(full));
        Assert.True(MeetingDiskSpace.IsDiskFull(new InvalidOperationException("wrapped", full)));
        Assert.True(MeetingDiskSpace.IsDiskFull(new AggregateException(new TimeoutException(), full)));
        Assert.False(MeetingDiskSpace.IsDiskFull(new IOException("in use", unchecked((int)0x80070020))));
        Assert.False(MeetingDiskSpace.IsDiskFull(null));
        Assert.Null(MeetingDiskSpace.LowSpaceWarning(MeetingDiskSpace.WarnBelowBytes));
        Assert.Contains("100 MB", MeetingDiskSpace.LowSpaceWarning(100L << 20), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MeetingThatTranscribedNothingBecauseItWasPausedKeepsLaterWordsAndGapsInPlace()
    {
        const int rate = 16000;
        var mic = new[] { new MeetingTrackPart(0, 60_000), new MeetingTrackPart(660_000, 60_000) };
        var live = RollingTranscriptOwnership.Build(
            [
                new LiveTranscriptSegment("m1", LiveTranscriptChannel.Microphone, 10 * rate, 12 * rate, "before the pause"),
                new LiveTranscriptSegment("m2", LiveTranscriptChannel.Microphone, 700 * rate, 702 * rate, "after the pause"),
                new LiveTranscriptSegment("s1", LiveTranscriptChannel.System, 0, rate, "hello")
            ],
            [new LiveTranscriptGap(LiveTranscriptChannel.Microphone, 670 * rate, 680 * rate, "transcription-backlog")],
            1, "m");
        using var directory = new TestDirectory();
        var track = directory.File("mic.wav");
        WriteTone(track, seconds: 120);
        double clipSeconds = 0;

        var (microphone, _) = await MeetingGapRecoveryService.BuildUnifiedOwnerResultsAsync(
            live, new MeetingAudioPaths(track, null), "m",
            (_, path) =>
            {
                using var reader = new WaveFileReader(path);
                clipSeconds = reader.TotalTime.TotalSeconds;
                return Task.FromResult(new TranscriptionResult("missed", null, 10_000,
                    [new TranscriptSegment("g", "", 1_250, 2_000, "missed words")]));
            },
            CancellationToken.None,
            new MeetingTrackTimelines(mic, []));

        Assert.Equal(10.5, clipSeconds, 1);
        Assert.Equal(["before the pause", "missed words", "after the pause"], microphone.Segments!.Select(segment => segment.Text));
        Assert.Equal([10_000, 671_000, 700_000], microphone.Segments!.Select(segment => segment.StartMs));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(59_999, 59_999)]
    [InlineData(300_000, 60_000)]
    [InlineData(660_000, 60_000)]
    [InlineData(661_000, 61_000)]
    [InlineData(999_000, 120_000)]
    public void MeetingTimeMapsBackOntoTheRecordedTrack(long meetingMs, long trackMs) =>
        Assert.Equal(trackMs, MeetingTranscriptTimeline.ToTrackMs(
            meetingMs, [new MeetingTrackPart(0, 60_000), new MeetingTrackPart(660_000, 60_000)]));

    private static (MeetingSessionJournalStore Store, MeetingSessionJournal Journal) NewSession(TestDirectory directory)
    {
        var store = new MeetingSessionJournalStore(directory.Path);
        return (store, store.Create("meet_keep", "Keep", Started, "mic", "parakeet-v3", true, null));
    }

    private static MeetingCaptureSession NewCaptureSession(
        MeetingSessionJournalStore store,
        Func<MeetingSessionJournal> journal,
        Action<MeetingSessionJournal> setJournal,
        out List<string> warnings)
    {
        var recorded = warnings = [];
        var session = new MeetingCaptureSession(
            new MeetingPersistenceBoundary(store),
            new NativeTranscriptionClient(TranscriptionModelCatalog.DefaultModelId));
        session.BindRepairHost(new MeetingCaptureRepairHost(
            () => true, () => MeetingSessionState.Recording, journal, setJournal, recorded.Add,
            (_, _) => { }, (_, _) => true, (_, _) => { }, _ => { }, new SemaphoreSlim(1, 1), () => CancellationToken.None));
        return session;
    }

    private static string LivePath(
        MeetingSessionJournalStore store, MeetingSessionJournal journal, MeetingAudioChannel channel, long offsetMs) =>
        Path.Combine(
            store.GetSessionDirectory(journal.SessionId),
            (channel == MeetingAudioChannel.Microphone
                ? MeetingSessionJournalStore.MicrophoneCapturePrefix
                : MeetingSessionJournalStore.SystemCapturePrefix) +
            $"{Started.ToUnixTimeMilliseconds() + offsetMs}-{Guid.NewGuid():N}.wav");

    private static void WriteTone(string path, int seconds)
    {
        using var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1));
        var samples = Enumerable.Repeat((short)900, 16000 * seconds).ToArray();
        var bytes = new byte[samples.Length * 2];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        writer.Write(bytes, 0, bytes.Length);
    }
}
