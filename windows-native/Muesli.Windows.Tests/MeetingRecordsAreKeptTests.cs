using Muesli.Windows.Core.Insights;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;
using NAudio.Wave;

namespace Muesli.Windows.Tests;

public sealed class MeetingRecordsAreKeptTests
{
    private const int TwentyDaysMs = 20 * 24 * 60 * 60 * 1000;

    [Fact]
    public void ALibraryOfMoreThan596HoursOpens()
    {
        using var directory = new TestDirectory();
        using var library = new WinUiLibraryContext(MuesliProfilePaths.Isolated(directory.Path));
        library.History.SaveMeetings(
        [
            new PersistedMeeting { Id = "a", Title = "A", DurationMs = TwentyDaysMs },
            new PersistedMeeting { Id = "b", Title = "B", DurationMs = TwentyDaysMs }
        ]);

        Assert.Equal(2L * TwentyDaysMs, library.ReadSnapshot().TotalDurationMs);
    }

    [Fact]
    public void DeletingAMeetingRemovesEveryFileMadeForItAndNothingElse()
    {
        using var directory = new TestDirectory();
        var paths = MuesliProfilePaths.Isolated(directory.Path);
        using var library = new WinUiLibraryContext(paths);
        var recordings = Path.Combine(paths.CaptureDirectory, "recordings");
        string[] owned = [Path.Combine(recordings, "meet_1", "microphone-resume-meet_3.wav"), Path.Combine(recordings, "meet_1", "microphone-resume-meet_3-combined.wav")];
        string[] others = [Path.Combine(recordings, "meet_2", "microphone.wav"), directory.File("original.mp3")];
        foreach (var path in owned.Concat(others))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [1]);
        }
        library.History.SaveMeetings([new PersistedMeeting { Id = "meet_1", MicrophoneAudioPath = owned[1], SourcePath = others[1] }]);
        var candidates = new RetranscriptionCandidateStore(Path.Combine(paths.DataDirectory, "retranscription"));
        candidates.SetGeneratedNotesStale("meet_1", "test", DateTimeOffset.UnixEpoch);

        Assert.True(library.DeleteMeeting("meet_1"));

        Assert.All(owned, path => Assert.False(File.Exists(path)));
        Assert.All(others, path => Assert.True(File.Exists(path)));
        Assert.False(candidates.IsGeneratedNotesStale("meet_1"));
    }

    [Fact]
    public void AnInterruptedMeetingStopsSayingItIsRecording()
    {
        using var directory = new TestDirectory();
        using var library = new WinUiLibraryContext(MuesliProfilePaths.Isolated(directory.Path));
        library.History.SaveMeetings(
        [
            new PersistedMeeting { Id = "lost", ManualNotes = "my notes", SessionState = MeetingSessionState.Recording },
            new PersistedMeeting { Id = "recoverable", SessionState = MeetingSessionState.Recording },
            new PersistedMeeting { Id = "done", SessionState = MeetingSessionState.Completed }
        ]);

        library.SettleInterruptedMeetings(() => ["recoverable"]);

        Assert.Equal(MeetingSessionState.NoteOnly, library.FindMeeting("lost")!.SessionState);
        Assert.Equal("my notes", library.FindMeeting("lost")!.ManualNotes);
        Assert.Equal(MeetingSessionState.RecoverableInterruption, library.FindMeeting("recoverable")!.SessionState);
        Assert.Equal(MeetingSessionState.Completed, library.FindMeeting("done")!.SessionState);
    }

    [Fact]
    public void ResumingAMeetingKeepsItsNotesUntilNewOnesExist()
    {
        var prior = new PersistedMeeting { Id = "old", Transcript = "Prior", Summary = "## Actions\n- [x] Send the plan\n- [ ] Call Ben" };
        var resumed = MeetingContinuation.AppendRecording(prior, new PersistedMeeting { Transcript = "New", SessionState = MeetingSessionState.Completed });
        Assert.Equal(prior.Summary, resumed.Summary);

        var failed = MeetingNotesComposer.ApplyRecordingNotes(resumed, new("local fallback", "openai", true, "timeout"), "", "Title");
        Assert.Equal(prior.Summary, failed.Summary);
        Assert.Contains(failed.HealthWarnings, warning => warning.Contains("earlier notes were kept", StringComparison.Ordinal));

        var written = MeetingNotesComposer.ApplyRecordingNotes(
            resumed, new("## Actions\n- [ ] Send the plan\n- [ ] Book a room", "openai", false, null), "", "Title");
        Assert.Contains("- [x] Send the plan", written.Summary, StringComparison.Ordinal);
        Assert.Contains("- [ ] Book a room", written.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTwoPartsOfAJoinedRecordingAreKnownAndMustBeCompleteBeforeTheyGo()
    {
        using var directory = new TestDirectory();
        var earlier = Wave(directory.File("first_mic.wav"), seconds: 4);
        var part = Wave(directory.File("second_mic.wav"), seconds: 3);
        var joined = directory.File("second_mic-combined.wav");
        var prior = new PersistedMeeting { MicrophoneAudioPath = earlier };
        var saved = new PersistedMeeting { MicrophoneAudioPath = joined };

        var track = Assert.Single(MeetingRecordingCapture.JoinedTracks(saved, prior));
        Assert.Equal((joined, earlier, part), (track.Joined, track.Parts[0], track.Parts[1]));
        Assert.Empty(MeetingRecordingCapture.JoinedTracks(prior, prior));
        Assert.Equal(joined, MeetingRecordingCapture.WithoutParts($"{earlier}; {joined}; {part}", track.Parts));

        Assert.False(MeetingRecordingCompression.HoldsAll(joined, track.Parts));
        Wave(joined, seconds: 5);
        Assert.False(MeetingRecordingCompression.HoldsAll(joined, track.Parts));
        Wave(joined, seconds: 7);
        Assert.True(MeetingRecordingCompression.HoldsAll(joined, track.Parts));
    }

    [Fact]
    public void ADamagedImportListIsSetAsideBeforeItIsWrittenAgain()
    {
        using var directory = new TestDirectory();
        var path = MeetingImports.PathFor(directory.Path);
        File.WriteAllText(path, "{ damaged");

        MeetingImports.Record(directory.Path, [("m", new MeetingImportProvenance("granola", "d", "Team", "a@example.com", DateTimeOffset.UnixEpoch))]);

        Assert.Equal("Team", MeetingImports.Find(directory.Path, "m")!.WorkspaceName);
        Assert.Equal("{ damaged", File.ReadAllText(path + ".damaged"));
    }

    [Fact]
    public void AnImportListThatCannotBeReadIsNotReplaced()
    {
        using var directory = new TestDirectory();
        var path = MeetingImports.PathFor(directory.Path);
        MeetingImports.Record(directory.Path, [("m", new MeetingImportProvenance("granola", "d", "Team", "a@example.com", DateTimeOffset.UnixEpoch))]);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Throws<IOException>(() => MeetingImports.Record(
                directory.Path, [("n", new MeetingImportProvenance("granola", "e", "Other", "b@example.com", DateTimeOffset.UnixEpoch))]));

        Assert.NotNull(MeetingImports.Find(directory.Path, "m"));
    }

    private static string Wave(string path, int seconds)
    {
        using var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1));
        writer.Write(new byte[seconds * 32000]);
        return path;
    }
}
