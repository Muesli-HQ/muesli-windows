using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class DictationAudioArchiveTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("muesli-dictation-audio-").FullName;
    private readonly DictationAudioArchive _archive;

    public DictationAudioArchiveTests() => _archive = new DictationAudioArchive(Path.Combine(_root, "kept"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void RecordingsAreKeptOnlyWhenChosenAndLongerThanTheLimit()
    {
        var settings = new MuesliSettings();
        Assert.False(DictationAudioArchive.ShouldKeep(settings, 3_600_000));
        var on = settings with { RetainLongDictationAudio = true, DictationAudioThresholdMinutes = 2 };
        Assert.False(DictationAudioArchive.ShouldKeep(on, 120_000));
        Assert.True(DictationAudioArchive.ShouldKeep(on, 120_001));
    }

    [Fact]
    public void AKeptRecordingOutlivesTheCaptureAndGoesWithItsDictation()
    {
        var capture = Capture();
        _archive.Keep("dict_1_a", capture);
        File.Delete(capture);

        Assert.NotNull(_archive.Find("dict_1_a"));
        _archive.Discard("dict_1_a");
        Assert.Null(_archive.Find("dict_1_a"));
        _archive.Discard("dict_1_a");
    }

    [Fact]
    public void RecordingsWithoutADictationAreRemoved()
    {
        _archive.Keep("dict_1", Capture());
        _archive.Keep("dict_2", Capture());
        var rescued = Path.Combine(_archive.Directory, "failed-dictation-1.wav");
        File.WriteAllBytes(rescued, new byte[2_000]);

        Assert.Equal(1, _archive.DiscardOrphans([Dictation("dict_2", DateTime.UtcNow.AddMinutes(-1))]));

        Assert.Equal(["dict_2"], _archive.KeptIds());
        Assert.True(File.Exists(rescued));
    }

    [Fact]
    public void RecordingsOfALibraryThatWasMovedAwayAreKept()
    {
        _archive.Keep("dict_1", Capture());
        File.SetLastWriteTimeUtc(_archive.Find("dict_1")!, DateTime.UtcNow.AddDays(-1));

        Assert.Equal(0, _archive.DiscardOrphans([]));
        Assert.Equal(0, _archive.DiscardOrphans([Dictation("dict_2", DateTime.UtcNow)]));

        Assert.Equal(["dict_1"], _archive.KeptIds());
    }

    [Theory]
    [InlineData("")]
    [InlineData("..\\..\\outside")]
    [InlineData("C:/outside")]
    public void AnIdCannotReachOutsideTheFolder(string id)
    {
        Assert.Null(_archive.Find(id));
        Assert.Throws<ArgumentException>(() => _archive.Keep(id, Capture()));
    }

    private static PersistedDictation Dictation(string id, DateTime timestamp) => new(id, timestamp, "text", 1_000, "model");

    private string Capture()
    {
        var path = Path.Combine(_root, $"{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(path, new byte[2_000]);
        return path;
    }
}
