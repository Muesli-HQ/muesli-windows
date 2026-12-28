using Muesli.Windows.Services;
using Muesli.Windows.Services.Persistence;
using NAudio.Wave;
using System.Globalization;

namespace Muesli.Windows.Tests;

public sealed class VoiceMemoryTests
{
    private static MuesliDatabase Library(params string[] meetings)
    {
        var database = MuesliDatabase.OpenInMemory();
        database.Write(connection =>
        {
            foreach (var id in meetings)
            {
                using var insert = Db.Command(connection, """
                    INSERT INTO meetings (id, title, created_at_utc, updated_at_utc) VALUES ($id, 'Test', 1, 1);
                    """).Bind("$id", id);
                insert.ExecuteNonQuery();
            }
        });
        return database;
    }

    // A single 16 kHz mono speech.wav with continuous speech between seconds 1 and 6.
    // Reusing a clip verifies compatibility of the three extraction paths, not recognition accuracy.
    [QualificationFact("MUESLI_VOICE_MEMORY_FIXTURE_DIR")]
    public async Task LiveWholeTrackAndSavedRecordingUseCompatibleSpeakerEmbeddings()
    {
        var path = Path.Combine(Environment.GetEnvironmentVariable("MUESLI_VOICE_MEMORY_FIXTURE_DIR")!, "speech.wav");
        Assert.True(NativeDiarizationClient.IsReady && NativeDiarizationClient.IsRuntimeAvailable);
        using var directory = new TestDirectory();
        using var database = Library("live", "saved");
        var memory = new VoiceMemory(directory.Path, database);
        memory.Enable(true);
        using var reader = new AudioFileReader(path);
        Assert.Equal(16000, reader.WaveFormat.SampleRate);
        Assert.Equal(1, reader.WaveFormat.Channels);
        using var client = new NativeDiarizationClient();
        using var live = new LiveMeetingDiarizationSession(client);
        var block = new float[16000];
        int read;
        while ((read = reader.Read(block, 0, block.Length)) > 0)
            live.Feed(block[..read]);
        var completed = await live.CompleteAsync(path, CancellationToken.None);
        Assert.Null(completed.FallbackReason);
        var turns = completed.Result!.Segments;
        Assert.NotEmpty(turns);
        var started = new DateTime(2026, 1, 1, 9, 0, 0);
        var transcript = TranscriptFormatter.Merge(
            [new("m", "You", 7000, 8000, "reply")],
            [new("s", "System", 0, 6000, "speech")], turns, started);
        memory.Capture(new() { SessionId = "live" }, transcript, path, turns, turns, live);
        Assert.True(memory.Remember("live", transcript, "Speaker 1", "Fixture voice"));

        var resumed = new MeetingSessionJournal { SessionId = "continuation", ResumedMeeting = new() { Id = "prior" } };
        memory.Capture(resumed, transcript, path, turns, turns, live);
        Assert.Empty(memory.Suggest(resumed.SessionId, transcript));
        Assert.False(memory.Remember(resumed.SessionId, transcript, "Speaker 1", "Fixture voice"));
        memory.Capture(new() { SessionId = "file" }, transcript, path, turns, turns, null);
        Assert.Equal("Fixture voice", memory.Suggest("file", transcript)["Speaker 1"]);
        reader.Dispose();
        var store = new MeetingSessionJournalStore(directory.Path);
        var journal = store.Create("saved", "Meeting", new DateTimeOffset(started), "", "parakeet-v3", true, null);
        journal = store.AppendPart(journal, MeetingAudioChannel.System, path, startOffsetMs: 20000);
        var savedPath = store.BuildFinalTracks(journal).SystemPath!;
        var timeline = store.BuildTrackTimeline(journal, MeetingAudioChannel.System);
        var historical = TranscriptFormatter.Merge(
            [new("m", "You", 27000, 28000, "reply")],
            [new("s", "System", 20000, 26000, "speech")], MeetingTranscriptTimeline.Normalize(turns, timeline), started);
        SavedTrackTimeline.RecordBounds(savedPath, historical, started, turns, MeetingTranscriptTimeline.Normalize(turns, timeline));
        var reopened = new VoiceMemory(directory.Path, database);
        Assert.Equal(1, await reopened.ReviewRecordingAsync("saved", historical, savedPath));
        Assert.Equal("Fixture voice", reopened.Suggest("saved", historical)["Speaker 1"]);
        Assert.Empty(reopened.Automatic("saved", historical));
        reopened.SetAutomatic(true);
        Assert.Empty(reopened.Automatic("saved", historical));
        Assert.True(reopened.Remember("saved", historical, "Speaker 1", "Fixture voice"));
        reopened.Capture(new() { SessionId = "next" }, transcript, path, turns, turns, null);
        Assert.Equal("Fixture voice", reopened.Automatic("next", transcript)["Speaker 1"]);
    }

    [Fact]
    public void TranscriptTimestampsRemainReadableWithALocalizedTimeSeparator()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            var finnish = new CultureInfo("fi-FI", useUserOverride: false);
            finnish.DateTimeFormat.TimeSeparator = ".";
            CultureInfo.CurrentCulture = finnish;
            var started = new DateTime(2026, 1, 1, 9, 0, 0);
            var transcript = TranscriptFormatter.Merge(
                [new("m", "You", 7000, 8000, "reply")],
                [new("s", "System", 0, 6000, "speech")], [new("a", 0, 6000)], started);
            Assert.Equal("[09:00:00] Speaker 1: speech\n[09:00:07] You: reply", transcript);
            var windows = VoiceMemory.TranscriptWindows(transcript, (int)started.TimeOfDay.TotalMilliseconds, [new(0, 8000)]);
            Assert.Equal(("Speaker 1", 1000L, 5000), Assert.Single(windows));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void CleanupPreservesSamplesOnlyForUnchangedSpeakerTurns()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new TestDirectory();
        using var database = Library("meeting");
        var memory = new VoiceMemory(directory.Path, database);
        memory.Enable(true);
        const string original = "[09:00:00] Speaker 1: Um, hello there.\n[09:00:07] You: Hi.";
        const string cleaned = "[09:00:00] Speaker 1: Hello there.\r\n[09:00:07] You: Hi.";
        const string label = "Speaker 1";
        memory.Cache("meeting", original, new() { [label] = [1, 0] });
        foreach (var changed in new[] { cleaned.Replace("Speaker 1", "Speaker 2"), cleaned.Replace("09:00:07", "09:00:04") })
        {
            memory.RebindAfterCleanup("meeting", original, changed);
            Assert.False(memory.Remember("meeting", changed, label, "A"));
        }
        Assert.False(memory.Remember("meeting", cleaned, label, "A"));
        memory.RebindAfterCleanup("meeting", original, cleaned);
        Assert.False(memory.Remember("meeting", original, label, "A"));
        Assert.True(memory.Remember("meeting", cleaned, label, "A"));
        Assert.Empty(memory.Suggest("meeting", cleaned + " Edited."));
        memory.Drop("meeting");
        memory.RebindAfterCleanup("meeting", cleaned, original);
        Assert.Empty(memory.Suggest("meeting", original));
    }

    [Fact]
    public void AutoRequiresTwoSamplesAndARealLead()
    {
        Assert.Null(VoiceMemory.Choose([1,0], [("A",[1,0])], true));
        Assert.Equal("A", VoiceMemory.Choose([1,0], [("A",[1,0]),("A",[.9f,.436f])], true));
        Assert.Null(VoiceMemory.Choose([1,0], [("A",[1,0]),("A",[1,0]),("B",[.9f,.436f])], true));
    }

    [Fact]
    public void CalendarHintsOnlySupportTheWinner()
    {
        var names = VoiceMemory.Invitees("BEGIN:VEVENT\r\nATTENDEE;CN=\"Ada Lovelace\":mailto:a@b\r\nEND:VEVENT");
        Assert.Contains("Ada Lovelace", names);
        Assert.Equal("Ada Lovelace", VoiceMemory.Choose([1,0], [("Ada Lovelace",[.68f,.733f])], false, names));
        Assert.Null(VoiceMemory.Choose([1,0], [("Ada Lovelace",[.68f,.733f])]));
        Assert.Null(VoiceMemory.Choose([1,0], [("Ada Lovelace",[.68f,.733f]),("B",[.72f,.694f])], false, names));
        Assert.Empty(VoiceMemory.Invitees("BEGIN:VEVENT\nBEGIN:VEVENT"));
    }

    [Fact]
    public void CalendarUsesOnlyNamedAttendeeParametersFromOneCompleteEvent()
    {
        var invitation = "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\n" +
            "ATTENDEE;SENT-BY=\"mailto:assistant@example.org\";cn=Ada Love\r\n lace:mailto:ada@example.org\r\n" +
            "ATTENDEE;CN=\"Grace; Hopper\":mailto:grace@example.org\r\n" +
            "ATTENDEE;ROLE=CHAIR:mailto:other@example.org;CN=Ignore\r\nEND:VEVENT\r\nEND:VCALENDAR";
        var names = VoiceMemory.Invitees(invitation);
        Assert.True(names.SetEquals(["Ada Lovelace", "Grace; Hopper"]));
        Assert.Empty(VoiceMemory.Invitees(invitation + "\r\n" + invitation));
        Assert.Empty(VoiceMemory.Invitees(invitation.Split("END:VEVENT")[0]));
    }

    [Fact]
    public void ResumedMeetingsDoNotMapEarlierSpeakerNumbersOntoLaterAudio()
    {
        const string text = "[10:00:00] Speaker 1: hello\n[10:00:08] You: hi";
        Assert.Empty(VoiceMemory.TranscriptWindows(text + MeetingContinuation.ResumeSeparator + text,
            (int)new TimeSpan(10, 0, 0).TotalMilliseconds, [new(0, 12000)]));
    }

    [Fact]
    public void RecentMeetingsEvictInOrderAndIgnoreResultsStartedBeforeDeletion()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("voice-memory-");
        try
        {
            using var database = Library("meeting-4");
            var memory = new VoiceMemory(root.FullName, database);
            memory.Enable(true);
            const string label = "Speaker 1";
            Dictionary<string, float[]> sample = new() { [label] = [1, 0] };
            for (var i = 0; i < 12; i++) memory.Cache($"meeting-{i}", "text", sample);
            Assert.False(memory.Remember("meeting-3", "text", label, "A"));
            Assert.True(memory.Remember("meeting-4", "text", label, "A"));
            Assert.Equal("A", memory.Suggest("meeting-10", "text")[label]);
            var scan = memory.Generation;
            memory.Drop("meeting-10");
            Assert.False(memory.Cache("meeting-10", "text", sample, scan));
            Assert.Empty(memory.Suggest("meeting-10", "text"));
            Assert.Single(memory.Names());
            scan = memory.Generation;
            memory.Enable(false);
            memory.Enable(true);
            Assert.False(memory.Cache("meeting-4", "text", sample, scan));
            Assert.Empty(memory.Suggest("meeting-11", "text"));
            scan = memory.Generation;
            memory.Clear();
            Assert.False(memory.Cache("meeting-4", "text", sample, scan));
            Assert.Empty(memory.Names());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void HistoryUsesOriginalLabelsAndSkipsShortOrUnboundedTurns()
    {
        var turns = VoiceMemory.TranscriptWindows(
            "[23:59:58] Speaker 2: long\n[00:00:05] You: reply\n[00:00:08] Speaker 1: short\n[00:00:10] Speaker 3: last",
            (int)new TimeSpan(23, 59, 57).TotalMilliseconds, [new(0, 15000)]);
        Assert.Equal(("Speaker 2", 2000L, 5000), Assert.Single(turns));
    }

    [Fact]
    public void SuggestionsRequireOneClearCompatibleMatch()
    {
        Assert.Equal("A", VoiceMemory.Choose([3, 0], [("A", [1, 0]), ("B", [0, 1])]));
        Assert.Null(VoiceMemory.Choose([1, 0], [("A", [1, 0]), ("B", [.96f, .28f])]));
        Assert.Null(VoiceMemory.Choose([1, 0], [("A", [.6f, .8f])]));
        Assert.Null(VoiceMemory.Choose([1, 0], [("A", [1])]));
        Assert.Null(VoiceMemory.Choose([float.NaN], [("A", [1])]));
        Assert.Null(VoiceMemory.Choose([0, 0], [("A", [1, 0])]));
    }

    [Fact]
    public void SnapshotUsesTheSameFirstAppearanceLabelsAsTranscript()
    {
        var linker = new LiveSpeakerLinker();
        linker.AssignBlock([([1f, 0f], 4), ([0f, 1f], 4)]);
        var labels = TranscriptFormatter.Labels([new("speaker_0", 5000, 9000), new("speaker_1", 0, 4000)]);
        Assert.Equal("Speaker 1", labels["speaker_1"]);
        Assert.Equal("Speaker 2", labels["speaker_0"]);
        Assert.Equal("B", VoiceMemory.Choose(linker.Snapshot(1)!, [("A", [1, 0]), ("B", [0, 1])]));
        Assert.Null(linker.Snapshot(99));
    }

    [Fact]
    public void WindowsProfileLifecycle()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            using var database = Library("one", "two");
            var memory = new VoiceMemory(root, database);
            const string label = "Speaker 1";
            const string name = "Test Person";
            Assert.False(memory.Enabled);
            memory.Cache("one", "x", new() { [label] = [1, 0] });
            Assert.False(Directory.Exists(root));
            memory.Enable(true);
            Assert.False(memory.Remember("one", "x", label, name));
            memory.Cache("one", "x", new() { [label] = [1, 0] });
            Assert.Empty(memory.Names());
            Assert.False(memory.Remember("one", "x", "You", name));
            Assert.False(memory.Remember("one", "edited", label, name));
            Assert.True(memory.Remember("one", "x", label, name));
            Assert.False(memory.Remember("one", "x", label, name));
            Assert.False(File.Exists(Path.Combine(root, "profiles.bin")));
            var reopened = new VoiceMemory(root, database);
            Assert.Empty(reopened.Suggest("one", "x"));
            reopened.Cache("two", "y", new() { [label] = [4, 0] });
            Assert.Equal(name, reopened.Suggest("two", "y")[label]);
            reopened.Cache("three", "z", new() { [label] = [1, 0], ["Speaker 2"] = [1, 0] });
            Assert.Empty(reopened.Suggest("three", "z"));
            Assert.Empty(reopened.Automatic("two", "y"));
            reopened.SetAutomatic(true);
            Assert.Empty(reopened.Automatic("two", "y"));
            Assert.True(reopened.Remember("two", "y", label, name));
            reopened.Cache("four", "w", new() { [label] = [1, 0] });
            Assert.Equal(name, reopened.Automatic("four", "w")[label]);
            Assert.True(reopened.Remember("two", "y", label, "Correction"));
            Assert.Empty(reopened.Automatic("four", "w"));
            reopened.Forget("Correction");
            reopened.Enable(false);
            reopened.Enable(true);
            Assert.False(reopened.AutoEnabled);
            Assert.Empty(reopened.Suggest("two", "y"));
            Assert.Single(reopened.Names());
            reopened.Forget(name);
            Assert.Empty(reopened.Names());
            Assert.False(File.Exists(Path.Combine(root, "profiles.bin")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
