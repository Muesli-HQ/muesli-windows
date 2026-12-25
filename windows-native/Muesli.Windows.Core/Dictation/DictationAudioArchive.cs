using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Services;

public sealed class DictationAudioArchive(string directory)
{
    public const string DirectoryName = "Dictation Recordings";
    private const string Extension = ".wav";
    private const string DictationRecordings = "dict_*" + Extension;

    public string Directory { get; } = Path.GetFullPath(directory);

    public static bool ShouldKeep(MuesliSettings settings, int durationMs) =>
        settings.RetainLongDictationAudio && durationMs > TimeSpan.FromMinutes(settings.DictationAudioThresholdMinutes).TotalMilliseconds;

    public string? Find(string dictationId) =>
        PathFor(dictationId) is { } path && File.Exists(path) ? path : null;

    public IReadOnlySet<string> KeptIds() => System.IO.Directory.Exists(Directory)
        ? System.IO.Directory.EnumerateFiles(Directory, DictationRecordings).Select(path => Path.GetFileNameWithoutExtension(path)).ToHashSet(StringComparer.Ordinal)
        : new HashSet<string>();

    public IReadOnlyList<string> Files() => System.IO.Directory.Exists(Directory)
        ? System.IO.Directory.GetFiles(Directory, "*" + Extension)
        : [];

    public string Keep(string dictationId, string wavPath)
    {
        var path = PathFor(dictationId) ?? throw new ArgumentException("The dictation id cannot name a recording.", nameof(dictationId));
        DictationRecoveryStore.RequireCapturedAudio(wavPath);
        System.IO.Directory.CreateDirectory(Directory);
        DictationRecoveryStore.LinkOrCopy(wavPath, path);
        return path;
    }

    public void Discard(string dictationId)
    {
        if (Find(dictationId) is { } path) File.Delete(path);
    }

    public int DiscardOrphans(IReadOnlyList<PersistedDictation> dictations)
    {
        if (dictations.Count == 0) return 0;
        var ids = dictations.Select(dictation => dictation.Id).ToHashSet(StringComparer.Ordinal);
        var libraryStart = dictations.Min(dictation => PersistenceTime.Normalize(dictation.Timestamp)).UtcDateTime;
        var orphans = KeptIds()
            .Where(id => !ids.Contains(id) && File.GetLastWriteTimeUtc(PathFor(id)!) >= libraryStart)
            .ToList();
        foreach (var id in orphans) Discard(id);
        return orphans.Count;
    }

    private string? PathFor(string dictationId) =>
        dictationId.Length > 0 && dictationId.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-')
            ? Path.Combine(Directory, dictationId + Extension)
            : null;
}
