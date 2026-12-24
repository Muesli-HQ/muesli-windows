using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.Tests;

public sealed class DictationRecordingsTests : IDisposable
{
    private static readonly DateTimeOffset StartedAt = new(2026, 12, 20, 9, 30, 0, TimeSpan.Zero);
    private readonly TestDirectory _directory = new();
    private readonly WinUiLibraryContext _library;
    private readonly string _latestCopy;

    public DictationRecordingsTests()
    {
        _library = new WinUiLibraryContext(MuesliProfilePaths.Isolated(_directory.Path));
        _latestCopy = Path.Combine(_library.Profile.CaptureDirectory, "last-dictation.wav");
    }

    public void Dispose()
    {
        _library.Dispose();
        _directory.Dispose();
    }

    [Fact]
    public void DeletingADictationRemovesItsKeptRecordingAndTheLatestCopy()
    {
        Save("dict_1", "dict_2");
        Keep("dict_1");
        Keep("dict_2");
        Audio(_latestCopy);

        Assert.True(_library.DeleteDictation("dict_1"));

        Assert.Null(_library.Recordings.Kept.Find("dict_1"));
        Assert.NotNull(_library.Recordings.Kept.Find("dict_2"));
        Assert.False(File.Exists(_latestCopy));
    }

    [Fact]
    public void DeletingARecoveredDictationRemovesTheFailedRecordingItCameFrom()
    {
        var recovered = Fail(StartedAt);
        var other = Fail(StartedAt.AddHours(1));
        Save(recovered.HistoryId);

        Assert.True(_library.DeleteDictation(recovered.HistoryId));

        Assert.Equal([other.Id], _library.Recordings.Failed.Recordings().Select(record => record.Id));
        Assert.False(File.Exists(_library.Recordings.Failed.AudioPath(recovered.Id)));
    }

    [Fact]
    public void DeletingAnUnknownDictationLeavesEveryRecording()
    {
        Keep("dict_1");
        Audio(_latestCopy);

        Assert.False(_library.DeleteDictation("dict_9"));

        Assert.NotNull(_library.Recordings.Kept.Find("dict_1"));
        Assert.True(File.Exists(_latestCopy));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ClearingDictationsRemovesEveryRecordingEvenWithoutHistory(bool withHistory)
    {
        if (withHistory) Save("dict_1");
        Keep("dict_1");
        Fail(StartedAt);
        Audio(_latestCopy);
        var rescuedCapture = Audio(Path.Combine(_library.Profile.CaptureDirectory, "failed-dictation-1.wav"));
        var rescuedRecording = Audio(Path.Combine(_library.Recordings.Kept.Directory, "failed-dictation-2.wav"));
        var meeting = Audio(Path.Combine(_library.Profile.CaptureDirectory, "recordings", "meeting", "microphone.wav"));

        Assert.Equal(withHistory ? 1 : 0, _library.ClearDictations(out var recordingsRemain));

        Assert.False(recordingsRemain);
        Assert.Empty(_library.History.LoadDictations());
        Assert.Empty(_library.Recordings.Kept.Files());
        Assert.Empty(_library.Recordings.Failed.Recordings());
        Assert.False(Directory.Exists(_library.Recordings.Failed.Directory));
        Assert.All(new[] { _latestCopy, rescuedCapture, rescuedRecording }, path => Assert.False(File.Exists(path)));
        Assert.True(File.Exists(meeting));
    }

    [Fact]
    public void ARecordingThatCannotBeRemovedIsReportedAndDoesNotKeepTheOthers()
    {
        Save("dict_1", "dict_2");
        var locked = Keep("dict_1");
        Keep("dict_2");
        Fail(StartedAt);
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(2, _library.ClearDictations(out var recordingsRemain));
            Assert.True(recordingsRemain);
        }

        Assert.Empty(_library.History.LoadDictations());
        Assert.Empty(_library.Recordings.Failed.Recordings());
        Assert.Equal([locked], _library.Recordings.Kept.Files());

        _library.ClearDictations(out var stillRemain);
        Assert.False(stillRemain);
        Assert.False(File.Exists(locked));
    }

    [Fact]
    public void ARecordingOpenForPlaybackIsStillRemoved()
    {
        Save("dict_1");
        var kept = Keep("dict_1");
        var failed = _library.Recordings.Failed.AudioPath(Fail(StartedAt).Id);
        using var keptPlayer = Player(kept);
        using var failedPlayer = Player(failed);

        _library.ClearDictations(out var recordingsRemain);

        Assert.False(recordingsRemain);
        Assert.False(File.Exists(kept));
        Assert.False(File.Exists(failed));

        static FileStream Player(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    }

    [Fact]
    public void WorkOnASavedRecordingIsToldBeforeTheRecordingIsRemoved()
    {
        var kept = Keep("dict_1");
        var existedWhenTold = false;
        _library.DictationsClearing += () => existedWhenTold = File.Exists(kept);

        _library.ClearDictations(out _);

        Assert.True(existedWhenTold);
        Assert.False(File.Exists(kept));
    }

    [Fact]
    public void ANewTranscriptReplacesTheTextOfTheSameDictation()
    {
        Save("dict_1", "dict_2");
        var changes = 0;
        _library.HistoryChanged += () => changes++;

        _library.UpdateDictation(Dictation("dict_1") with { Text = "transcribed again", ModelProfile = "whisper" });

        var saved = _library.History.LoadDictations();
        Assert.Equal(2, saved.Count);
        Assert.Equal("transcribed again", saved.Single(item => item.Id == "dict_1").Text);
        Assert.Equal("dict_2 text", saved.Single(item => item.Id == "dict_2").Text);
        Assert.Equal(1, changes);
    }

    [Fact]
    public void TimelineSearchFindsDictationsAndMeetingsByTheirText()
    {
        Save("dict_1", "dict_2");
        var meetings = new[]
        {
            Meeting("title", title: "Launch DICT_1 review"),
            Meeting("transcript", transcript: "we read dict_1 aloud"),
            Meeting("notes", notes: "see dict_1"),
            Meeting("other")
        };
        foreach (var meeting in meetings) _library.SaveMeeting(meeting);

        var found = TimelineSearch.MatchingIds(_library.ReadSnapshot(), [], "dict_1");

        Assert.Equal(["dict_1", "notes", "title", "transcript"], found.Order(StringComparer.Ordinal));
        Assert.Empty(TimelineSearch.MatchingIds(_library.ReadSnapshot(), [], "nothing like this"));
    }

    private static PersistedMeeting Meeting(string id, string title = "Weekly", string transcript = "", string? notes = null) =>
        new() { Id = id, CreatedAt = StartedAt.UtcDateTime, Title = title, Transcript = transcript, ManualNotes = notes ?? "" };

    private static PersistedDictation Dictation(string id) =>
        new(id, StartedAt.LocalDateTime, $"{id} text", 1_000, TranscriptionModelCatalog.DefaultModelId);

    private void Save(params string[] ids) => _library.History.SaveDictations(ids.Select(Dictation));

    private string Keep(string id) => _library.Recordings.Kept.Keep(id, Capture());

    private FailedDictation Fail(DateTimeOffset startedAt) =>
        _library.Recordings.Failed.Save(Capture(), startedAt, 2, "Parakeet", "The model stopped.");

    private string Capture() => Audio(Path.Combine(_directory.Path, "source", $"{Guid.NewGuid():N}.wav"));

    private static string Audio(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[2_000]);
        return path;
    }
}
