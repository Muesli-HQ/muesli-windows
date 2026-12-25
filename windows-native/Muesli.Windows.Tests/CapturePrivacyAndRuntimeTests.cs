using Muesli.Windows.Core.Profiles;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.Tests;

public sealed class CapturePrivacyAndRuntimeTests
{
    [Fact]
    public void SavedTracksCompressToM4aThatStillDecodesAndStaysOwned()
    {
        using var directory = new TestDirectory();
        var storage = new CaptureStorageService(directory.Path);
        var meetingDirectory = Path.Combine(directory.Path, "recordings", "meet_1");
        Directory.CreateDirectory(meetingDirectory);
        var wav = Path.Combine(meetingDirectory, "microphone.wav");
        // One second of 16 kHz mono tone, the shape meeting capture saves.
        var tone = new NAudio.Wave.SampleProviders.OffsetSampleProvider(
            new NAudio.Wave.SampleProviders.SignalGenerator(16000, 1) { Frequency = 440, Gain = 0.2 }) { TakeSamples = 16000 };
        NAudio.Wave.WaveFileWriter.CreateWaveFile16(wav, tone);

        var m4a = MeetingRecordingCompression.EncodeM4a(wav, (_, error) => throw error);

        Assert.Equal(Path.ChangeExtension(wav, ".m4a"), m4a);
        Assert.True(File.Exists(wav));
        MeetingRecordingCompression.Delete(wav, (_, error) => throw error);
        Assert.False(File.Exists(wav));
        using (var reader = new NAudio.Wave.AudioFileReader(m4a))
            Assert.InRange(reader.TotalTime.TotalSeconds, 0.9, 1.2);
        Assert.True(storage.IsOwnedMeetingAudioPath("meet_1", m4a));
        Assert.True(storage.IsOwnedMeetingAudioPath("meet_1", Path.Combine(meetingDirectory, "system-resume-meet_2.m4a")));
        Assert.False(storage.IsOwnedMeetingAudioPath("meet_1", Path.Combine(meetingDirectory, "notes.m4a")));
        Assert.Null(MeetingRecordingCompression.EncodeM4a(m4a, (_, error) => throw error));
    }

    [Fact]
    public void MeetingRetentionUsesUniqueStablePathsAndProtectsImports()
    {
        using var directory = new TestDirectory();
        var storage = new CaptureStorageService(directory.Path);
        var firstSource = directory.File("native-first.wav");
        var secondSource = directory.File("native-second.wav");
        File.WriteAllBytes(firstSource, [1, 2, 3]);
        File.WriteAllBytes(secondSource, [4, 5, 6]);
        using var first = Audio(firstSource);
        using var second = Audio(secondSource);

        var firstPaths = storage.PersistMeetingAudio("meet_1", first, null);
        var secondPaths = storage.PersistMeetingAudio("meet_2", second, null);

        Assert.NotEqual(firstPaths.MicrophonePath, secondPaths.MicrophonePath);
        Assert.True(File.Exists(firstPaths.MicrophonePath));
        Assert.True(storage.IsOwnedMeetingAudioPath("meet_1", firstPaths.MicrophonePath));
        var import = directory.File("imported.mp3");
        File.WriteAllText(import, "user owned");
        Assert.False(storage.IsOwnedMeetingAudioPath("meet_1", import));
        storage.DeleteOwnedMeetingAudio("meet_1", new[] { import, firstPaths.MicrophonePath! });
        Assert.True(File.Exists(import));
        Assert.False(File.Exists(firstPaths.MicrophonePath));
    }

    [Fact]
    public void ClearingMeetingsDeletesTheirOwnAudioAndKeepsImportedOriginals()
    {
        using var directory = new TestDirectory();
        using var library = new WinUiLibraryContext(MuesliProfilePaths.Isolated(directory.Path));
        string[] owned =
        [
            Recording("meet_1", "microphone.wav"),
            Recording("meet_1", "system-resume-meet_2.m4a"),
            Recording("meet_deleted_earlier", "system.wav")
        ];
        var candidate = Written(Path.Combine(library.Profile.DataDirectory, "retranscription", "meet_1.json"));
        var original = Written(directory.File("imported.mp3"));
        library.SaveMeeting(new PersistedMeeting { Id = "meet_1", Title = "Recorded", CreatedAt = DateTime.UtcNow, MicrophoneAudioPath = owned[0] });
        library.SaveMeeting(new PersistedMeeting { Id = "meet_3", Title = "Imported", CreatedAt = DateTime.UtcNow, SourcePath = original });

        Assert.Equal(2, library.ClearMeetings());

        Assert.Empty(library.History.LoadMeetings());
        Assert.All(owned.Append(candidate), path => Assert.False(File.Exists(path), path));
        Assert.True(File.Exists(original));

        string Recording(string meeting, string name) =>
            Written(Path.Combine(library.Profile.CaptureDirectory, "recordings", meeting, name));

        static string Written(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "audio");
            return path;
        }
    }

    [Fact]
    public void MeetingsStayWhenTheirAudioCannotBeDeleted()
    {
        using var directory = new TestDirectory();
        using var library = new WinUiLibraryContext(MuesliProfilePaths.Isolated(directory.Path));
        var audio = Path.Combine(library.Profile.CaptureDirectory, "recordings", "meet_1", "microphone.wav");
        Directory.CreateDirectory(Path.GetDirectoryName(audio)!);
        File.WriteAllText(audio, "audio");
        library.SaveMeeting(new PersistedMeeting { Id = "meet_1", Title = "Recorded", CreatedAt = DateTime.UtcNow, MicrophoneAudioPath = audio });

        using (File.OpenRead(audio)) Assert.Throws<IOException>(() => library.ClearMeetings());

        Assert.Single(library.History.LoadMeetings());
    }

    [Fact]
    public void TransientAudioCleanupIsIdempotentAndLegacyInventoryExcludesRetainedMeetingFiles()
    {
        using var directory = new TestDirectory();
        var transient = directory.File("native-old.wav");
        File.WriteAllBytes(transient, new byte[10]);
        var latest = directory.File("last-dictation.wav");
        File.WriteAllBytes(latest, new byte[20]);
        var retainedDir = System.IO.Path.Combine(directory.Path, "recordings", "meet_1");
        Directory.CreateDirectory(retainedDir);
        File.WriteAllBytes(System.IO.Path.Combine(retainedDir, "microphone.wav"), new byte[30]);
        var storage = new CaptureStorageService(directory.Path);

        var inventory = storage.InspectLegacyAndTransientCaptures();
        Assert.Single(inventory.Paths);
        Assert.Equal(10, inventory.TotalBytes);
        storage.DeleteLegacyAndTransientCaptures(inventory);
        Assert.True(File.Exists(latest));
        Assert.True(File.Exists(System.IO.Path.Combine(retainedDir, "microphone.wav")));

        var owned = directory.File("meeting-system-temp.wav");
        File.WriteAllText(owned, "temp");
        var audio = Audio(owned);
        audio.Dispose();
        audio.Dispose();
        Assert.False(File.Exists(owned));
    }

    [Fact]
    public void LogRedactionAndRetentionArePrivacySafe()
    {
        var redacted = AppLogService.Redact("url=https://meet.google.com/abc-defg-hij; targetWindowTitle=Budget.xlsx - Excel; done");
        Assert.DoesNotContain("meet.google.com", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Budget.xlsx", redacted, StringComparison.Ordinal);

        var now = DateTimeOffset.UtcNow;
        var selected = AppLogService.SelectLogsForDeletion(
            [
                new LogRetentionEntry("new", 8, now),
                new LogRetentionEntry("old", 1, now.AddDays(-20)),
                new LogRetentionEntry("middle", 8, now.AddDays(-1))
            ],
            now,
            TimeSpan.FromDays(14),
            10);
        Assert.Contains("old", selected);
        Assert.Contains("middle", selected);
        Assert.DoesNotContain("new", selected);
    }

    [Fact]
    public void RuntimeFailuresNeverMapToReady()
    {
        var failed = RuntimeStatusMapper.Map(null, new InvalidOperationException());
        Assert.Equal("Diagnostics failed", failed.RuntimeStatus);
        Assert.Equal("Unknown", failed.ProviderStatus);

        var cpu = RuntimeStatusMapper.Map(new RuntimeDiagnostics(
            "Native", true, true, "CPU", "Ready", "Ready", "Disabled", "cache", 0, "detail"));
        Assert.Equal("Runtime available", cpu.RuntimeStatus);
        Assert.Equal("CPU", cpu.ProviderStatus);
    }

    [Fact]
    public void CaptureFinalizationFailureDeletesDetachedSourceAndDerivedFiles()
    {
        using var directory = new TestDirectory();
        var source = directory.File("native-detached.wav");
        var derived = directory.File("normalized-partial.wav");
        File.WriteAllText(source, "source audio");
        File.WriteAllText(derived, "partial normalized audio");

        Action failFinalization = () =>
        {
            using var cleanup = new CaptureFinalizationCleanup(source);
            cleanup.Track(derived);
            throw new InvalidOperationException("simulated finalization failure");
        };

        Assert.Throws<InvalidOperationException>(failFinalization);

        Assert.False(File.Exists(source));
        Assert.False(File.Exists(derived));
    }

    [Fact]
    public void CompletedCaptureFinalizationTransfersFilesToCapturedAudioOwner()
    {
        using var directory = new TestDirectory();
        var source = directory.File("native-complete.wav");
        File.WriteAllText(source, "audio");

        using (var cleanup = new CaptureFinalizationCleanup(source))
        {
            cleanup.Complete();
        }

        Assert.True(File.Exists(source));
        using (Audio(source))
        {
        }
        Assert.False(File.Exists(source));
    }

    [Fact]
    public async Task MeetingCleanupWaitsForUnobservedDiarizationAndContainsItsFailure()
    {
        var diarization = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? reported = null;

        var cleanupWait = MeetingRecordingCoordinator.AwaitDiarizationBeforeCleanupAsync(
            diarization.Task,
            alreadyObserved: false,
            exception => reported = exception);

        Assert.False(cleanupWait.IsCompleted);
        diarization.SetException(new InvalidOperationException("simulated native failure"));
        await cleanupWait;

        Assert.IsType<InvalidOperationException>(reported);
    }

    [Fact]
    public void SuccessfulDiarizationEvidenceRemovesStaleFailureWarnings()
    {
        var warnings = MeetingRecordingCoordinator.CleanupHealthWarnings(
            [
                "Speaker diarization failed; transcript used fallback speaker labels.",
                "Speaker diarization returned no speaker segments; transcript used [System audio] fallback."
            ],
            transcript: "[00:00:02] Speaker 1: Hello from the meeting.");

        Assert.Empty(warnings);
    }

    private static CapturedAudio Audio(string path) => new(
        path, path, [path], new FileInfo(path).Length, 1, 0, 0, "test", "test");
}
