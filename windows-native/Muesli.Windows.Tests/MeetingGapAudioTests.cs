using System.Diagnostics;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Services.Persistence;
using Muesli.Windows.WinUI.Services;
using NAudio.Wave;

namespace Muesli.Windows.Tests;

/// <summary>
/// The clips cut from a recording to transcribe what the live transcript missed: they are meeting audio, so
/// they are kept out of the library, removed at once, and removed at the next start after a crash.
/// </summary>
public sealed class MeetingGapAudioTests
{
    private const string Unique = "0123456789abcdef0123456789abcdef";
    private const string Upper = "ABCDEF0123456789ABCDEF0123456789";

    private static readonly MeetingLiveTranscriptionResult OneGap = new(
        [], [new(LiveTranscriptChannel.Microphone, 16000, 32000, MeetingLiveTranscriptionSession.DroppedPacketReason)],
        1, "live-model", LiveTranscriptOwnershipMode.UnifiedLiveAndFinal);

    private static string Recording(TestDirectory directory)
    {
        var path = directory.File(Path.Combine("library", "captures", "recordings", "meet_1767000000000_0a1b2c3d", "microphone.wav"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1));
        writer.Write(new byte[16000 * 2 * 4], 0, 16000 * 2 * 4);
        return path;
    }

    private static async Task<string> Recover(
        string recording, string clips, Func<string, Task<TranscriptionResult>> transcribe, Action<TimeSpan>? waitToDelete = null) =>
        (await MeetingGapRecoveryService.BuildUnifiedOwnerResultsAsync(
            OneGap, new MeetingAudioPaths(recording, null), "offline-final", (_, path) => transcribe(path), clips,
            CancellationToken.None, waitToDelete)).Microphone.Text;

    /// <summary>Opens a clip the way a virus scanner does: others may read it, and nobody can delete it.</summary>
    private static FileStream Hold(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read);

    private static readonly Task<TranscriptionResult> Recovered = Task.FromResult(
        new TranscriptionResult("recovered", null, 900, [new TranscriptSegment("seg1", "You", 0, 900, "recovered")]));

    private static string Put(params string[] path)
    {
        var file = Path.Combine(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "content");
        return file;
    }

    [Fact]
    public async Task AClipIsKeptInTheAppsOwnFolderOnlyWhileItIsTranscribed()
    {
        using var directory = new TestDirectory();
        var recording = Recording(directory);
        var clips = directory.File("clips");
        var seen = "";

        await Recover(recording, clips, path =>
        {
            seen = path;
            using var reader = new WaveFileReader(path);
            // One second of gap with a quarter of a second around it, in the recording's own format.
            Assert.Equal((1500, 16000), ((int)reader.TotalTime.TotalMilliseconds, reader.WaveFormat.SampleRate));
            Assert.Equal([recording], Directory.GetFiles(directory.File("library"), "*", SearchOption.AllDirectories));
            return Task.FromResult(new TranscriptionResult(""));
        });

        Assert.Equal(clips, Path.GetDirectoryName(seen));
        Assert.True(LibraryFiles.IsGapClipFileName(Path.GetFileName(seen)));
        Assert.Empty(Directory.GetFiles(clips));
        Assert.Equal([recording], Directory.GetFiles(directory.File("library"), "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClipIsRemovedWhenTranscribingFailsOrIsCancelled(bool cancelled)
    {
        using var directory = new TestDirectory();
        var clips = directory.File("clips");
        var made = 0;

        await Assert.ThrowsAnyAsync<Exception>(() => Recover(Recording(directory), clips, path =>
        {
            made += Directory.GetFiles(clips).Length;
            return Task.FromException<TranscriptionResult>(cancelled ? new OperationCanceledException() : new InvalidOperationException("model failed"));
        }));

        Assert.Equal(1, made);
        Assert.Empty(Directory.GetFiles(clips));
    }

    [Fact]
    public async Task AClipThatCouldNotBeFinishedIsRemoved()
    {
        using var directory = new TestDirectory();
        var recording = Recording(directory);
        var clips = directory.File("clips");
        using var other = new FileStream(recording, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        // The second half of the gap cannot be read, as with a damaged disk.
        other.Lock(48000, 80000);

        await Assert.ThrowsAnyAsync<IOException>(() => Recover(recording, clips, _ => throw new InvalidOperationException("must not run")));

        Assert.True(Directory.Exists(clips));
        Assert.Empty(Directory.GetFiles(clips));
    }

    /// <summary>The clip is let go during one of the waits, so nothing here depends on how fast the PC is.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AClipBrieflyInUseIsStillRemoved(int releasedDuringWait)
    {
        using var directory = new TestDirectory();
        var clips = directory.File("clips");
        var waits = new List<double>();
        FileStream? scanner = null;

        var text = await Recover(Recording(directory), clips, path =>
        {
            scanner = Hold(path);
            return Recovered;
        }, wait =>
        {
            waits.Add(wait.TotalMilliseconds);
            Assert.Single(Directory.GetFiles(clips));
            if (waits.Count == releasedDuringWait) scanner!.Dispose();
        });

        Assert.Equal("recovered", text);
        Assert.Empty(Directory.GetFiles(clips));
        Assert.Equal(new double[] { 50, 100, 150, 200 }.Take(releasedDuringWait), waits);
    }

    [Fact]
    public async Task AClipHeldLongerThanTheRetriesIsLeftForALaterStart()
    {
        using var directory = new TestDirectory();
        var profile = MuesliProfilePaths.Managed(directory.File("state"), directory.File("Muesli"));
        var clips = MeetingGapAudio.DirectoryIn(profile);
        var unrelated = Put(clips, "holiday.wav");
        var waits = new List<double>();
        FileStream? scanner = null;

        // The transcript is not lost over a file that could not be deleted.
        Assert.Equal("recovered", await Recover(Recording(directory), clips, path =>
        {
            scanner = Hold(path);
            return Recovered;
        }, wait => waits.Add(wait.TotalMilliseconds)));

        using (scanner)
        {
            Assert.Equal([50, 100, 150, 200], waits);
            Assert.True(File.Exists(scanner!.Name));
            // The app's own waits run out without an error too.
            MeetingGapAudio.Delete(scanner.Name);
            Assert.True(File.Exists(scanner.Name));
            // A start while it is still held opens the library, and says that nothing was deleted.
            StartOnce(profile);
            Assert.Equal(0, MeetingGapAudio.DeleteAbandoned(clips));
            Assert.True(File.Exists(scanner.Name));
        }

        StartOnce(profile);
        Assert.Equal([unrelated], Directory.GetFiles(clips));
        Assert.Equal("content", File.ReadAllText(unrelated));
    }

    /// <summary>A start and an end of the app, on a thread of its own because the profile is released by the thread that took it.</summary>
    private static void StartOnce(MuesliProfilePaths profile)
    {
        Exception? failure = null;
        var app = new Thread(() => failure = Record.Exception(() => new WinUiLibraryContext(profile, _ => { }).Dispose()));
        app.Start();
        app.Join();
        Assert.Null(failure);
    }

    [Fact]
    public void DeletingTheLibraryDoesNotClaimSuccessWhileAClipIsHeld()
    {
        using var directory = new TestDirectory();
        var profile = MuesliProfilePaths.Managed(directory.File("state"), directory.File("Muesli"));
        Assert.True(ManagedLibrary.Prepare(profile).IsReady);
        var clip = Put(MeetingGapAudio.DirectoryIn(profile), $"muesli-gap-{Unique}.wav");
        var earlier = Put(profile.CaptureDirectory, "recordings", "meet_1767000000000_0a1b2c3d", $".muesli-gap-{Unique}.wav");
        string[] unrelated = [Put(MeetingGapAudio.DirectoryIn(profile), "holiday.wav"), Put(profile.CaptureDirectory, "holiday.wav")];

        LibraryEraser.Begin(profile);
        using (Hold(clip))
        using (Hold(earlier))
        {
            // Held for all of it, so its own retries run out whatever the PC is doing.
            var refused = LibraryEraser.Finish(profile);
            Assert.False(refused.Completed);
            Assert.Equal(new[] { clip, earlier }.Order(StringComparer.Ordinal), refused.FailedPaths.Order(StringComparer.Ordinal));
            Assert.DoesNotContain("was deleted", refused.Message);
            Assert.Equal(LibraryState.Erasing, LibraryMarker.Read(profile.LibraryDirectory).Marker!.State);
            // The next start asks again instead of opening an empty library.
            Assert.Equal(LibraryStartupOutcome.DeletionUnfinished, ManagedLibrary.Prepare(profile).Outcome);
            Assert.True(File.Exists(clip) && File.Exists(earlier));
        }

        var erased = LibraryEraser.Finish(profile);
        Assert.Equal((true, 2), (erased.Completed, erased.DeletedFiles));
        Assert.False(File.Exists(clip) || File.Exists(earlier));
        Assert.All(unrelated, file => Assert.Equal("content", File.ReadAllText(file)));
    }

    [Fact]
    public void ClipsLeftByACrashGoAtTheNextStartOfThatProfileAndOfNoOther()
    {
        using var directory = new TestDirectory();
        var profile = MuesliProfilePaths.Managed(directory.File("state"), directory.File("Muesli"));
        var other = MuesliProfilePaths.Managed(directory.File("other-state"), directory.File("other"));
        var elsewhere = Put(MeetingGapAudio.DirectoryIn(other), $"muesli-gap-{Unique}.wav");
        var clip = Path.Combine(MeetingGapAudio.DirectoryIn(profile), $"muesli-gap-{Unique}.wav");

        using (new WinUiLibraryContext(profile, _ => { }))
        {
            // The running app is using this one. A second start of the same profile is refused before it cleans up.
            Put(clip);
            Exception? refused = null;
            var second = new Thread(() => refused = Record.Exception(() => new WinUiLibraryContext(profile, _ => { }).Dispose()));
            second.Start();
            second.Join();
            Assert.IsType<InvalidOperationException>(refused);
            Assert.True(File.Exists(clip));
        }

        using (new WinUiLibraryContext(profile, _ => { })) Assert.False(File.Exists(clip));
        Assert.True(File.Exists(elsewhere));
    }

    [Fact]
    public void ClipsAreRemovedEvenWhenTheLibraryCannotBeOpened()
    {
        using var directory = new TestDirectory();
        var profile = MuesliProfilePaths.Managed(directory.File("state"), directory.File("Muesli"));
        Put(directory.File("Muesli"), LibraryMarker.FileName);
        var clip = Put(MeetingGapAudio.DirectoryIn(profile), $"muesli-gap-{Unique}.wav");

        Assert.Throws<LibraryUnavailableException>(() => new WinUiLibraryContext(profile, _ => { }));
        Assert.False(File.Exists(clip));
    }

    [Fact]
    public void CleaningUpTakesOnlyWholeGeneratedNamesAndNothingThroughALink()
    {
        using var directory = new TestDirectory();
        var clips = directory.File("clips");
        var ours = Put(clips, $"muesli-gap-{Unique}.wav");
        string[] others =
        [
            Put(clips, "holiday.wav"),
            Put(clips, "muesli-gap-mine.wav"),
            Put(clips, $"muesli-gap-{Upper}.wav"),
            Put(clips, $"muesli-gap-{Unique}.wav.bak"),
            Put(clips, $"my-muesli-gap-{Unique}.wav"),
            Put(clips, $".muesli-gap-{Unique}.wav"),
            Put(clips, "folder", $"muesli-gap-{Unique}.wav"),
            Put(directory.File("unrelated"), "clips", $"muesli-gap-{Unique}.wav")
        ];

        Assert.Equal(1, MeetingGapAudio.DeleteAbandoned(clips));
        Assert.False(File.Exists(ours));

        using (var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/J", directory.File("cache"), directory.File("unrelated")]) { CreateNoWindow = true, RedirectStandardOutput = true })!)
            process.WaitForExit();
        Assert.True(LibraryFiles.IsLinkedDirectory(directory.File("cache")));
        Assert.Equal(0, MeetingGapAudio.DeleteAbandoned(directory.File(Path.Combine("cache", "clips"))));

        Assert.All(others, file => Assert.True(File.Exists(file), file));
        Assert.Equal(0, MeetingGapAudio.DeleteAbandoned(directory.File("never-made")));
    }

    [Fact]
    public void DeletingTheLibraryTakesClipsWhereverABuildPutThem()
    {
        using var directory = new TestDirectory();
        var profile = MuesliProfilePaths.Managed(directory.File("state"), directory.File("Muesli"));
        Assert.True(ManagedLibrary.Prepare(profile).IsReady);
        const string meeting = "meet_1767000000000_0a1b2c3d";
        var recordings = Path.Combine(profile.CaptureDirectory, "recordings");
        var session = Path.Combine(profile.CaptureDirectory, "in-progress", meeting);
        Put(MeetingGapAudio.DirectoryIn(profile), $"muesli-gap-{Unique}.wav");
        // Earlier builds cut them beside the recording.
        Put(recordings, meeting, $".muesli-gap-{Unique}.wav");
        Put(session, $".muesli-gap-{Unique}.wav");
        string[] others = new[] { Path.Combine(recordings, meeting), session }
            .SelectMany(folder => new[]
            {
                Put(folder, $".muesli-gap-{Upper}.wav"),
                Put(folder, $".muesli-gap-{Unique[1..]}.wav"),
                Put(folder, $".muesli-gap-{Unique}.wav.bak"),
                Put(folder, $"muesli-gap-{Unique}.wav"),
                Put(folder, ".muesli-gap-mine.wav")
            })
            .Append(Put(recordings, "family", $".muesli-gap-{Unique}.wav"))
            .Append(Put(profile.CaptureDirectory, $".muesli-gap-{Unique}.wav"))
            .ToArray();

        LibraryEraser.Begin(profile);
        var erased = LibraryEraser.Finish(profile);

        Assert.True(erased.Completed, erased.Message);
        Assert.Equal(others.Append(LibraryMarker.PathIn(profile.LibraryDirectory)).Order(StringComparer.Ordinal),
            Directory.GetFiles(profile.LibraryDirectory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal));
        Assert.False(Directory.Exists(MeetingGapAudio.DirectoryIn(profile)));
    }
}
