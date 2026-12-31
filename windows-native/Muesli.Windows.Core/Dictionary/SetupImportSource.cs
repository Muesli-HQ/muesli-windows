using Microsoft.Data.Sqlite;

namespace Muesli.Windows.Services;

/// <summary>A local dictionary setup can bring over. It names a place; nothing in it has been read.</summary>
public sealed record SetupImportSource(string Id, string Name, string Path, DateTimeOffset ModifiedAt)
{
    public const string WisprFlow = "wispr-flow";

    private const long LargestJson = 20 * 1024 * 1024;

    public const string WillowVoice = "willow-voice";

    // Icon paths come only from known install locations, never from the selected file.
    public string? IconPath { get; private init; }
    public bool IsSelectedWisprFile { get; private init; }
    public bool HasDictionary => Path.Length > 0 && Id != WillowVoice;

    /// <summary>
    /// A local install can supply an icon without supplying an importable dictionary.
    /// Check only known files. Never open a dictionary, inspect accounts or start another app.
    /// </summary>
    public static IReadOnlyList<SetupImportSource> Detect(string roamingAppData, string? localAppData = null,
        string? programFiles = null)
    {
        var found = new List<SetupImportSource>();
        var wispr = Existing(localAppData, "WisprFlow", "Wispr Flow.exe") ??
                    Existing(programFiles, "Wispr Flow", "Wispr Flow.exe");
        var icon = Existing(localAppData, "WisprFlow", "app.ico") ?? wispr;
        var database = Existing(roamingAppData, "Wispr Flow", "flow.sqlite");
        if (database is not null)
        {
            try
            {
                var file = new FileInfo(database);
                if (file.Length > 0)
                    found.Add(new(WisprFlow, "Wispr Flow", database, file.LastWriteTimeUtc) { IconPath = icon });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // An inaccessible profile must not hide other installed apps.
            }
        }

        if (wispr is not null && found.Count == 0)
            found.Add(new(WisprFlow, "Wispr Flow", "", DateTimeOffset.MinValue) { IconPath = icon });

        var willow = Existing(localAppData, "Programs", "Willow Voice", "Willow Voice.exe") ??
                     Existing(programFiles, "Willow Voice", "Willow Voice.exe");
        if (willow is not null)
            found.Add(new(WillowVoice, "Willow Voice", "", DateTimeOffset.MinValue) { IconPath = willow });
        return found;
    }

    private static string? Existing(string? root, params string[] parts)
    {
        if (string.IsNullOrWhiteSpace(root) || !System.IO.Path.IsPathFullyQualified(root)) return null;
        var path = System.IO.Path.Combine(root, System.IO.Path.Combine(parts));
        return File.Exists(path) ? path : null;
    }

    /// <summary>A file the user chose.</summary>
    public static SetupImportSource FromFile(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        var name = System.IO.Path.GetFileName(full);
        var isWispr = name.Equals("flow.sqlite", StringComparison.OrdinalIgnoreCase);
        if (isWispr) name = "Wispr Flow";
        else if (name.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase)) name = "Dictionary file";
        return new SetupImportSource($"file:{full.ToUpperInvariant()}", name, full, File.GetLastWriteTimeUtc(full))
        {
            IsSelectedWisprFile = isWispr
        };
    }

    /// <summary>
    /// Reads the dictionary without changing the source: the words and voice shortcuts, with each
    /// correction attached to the word it stands for.
    /// </summary>
    /// <exception cref="SetupImportException">Says in plain words why there is nothing to import.</exception>
    public IReadOnlyList<DictionaryEntryRecord> Read()
    {
        if (!HasDictionary) throw new SetupImportException($"No local dictionary is available from {Name}.");
        try
        {
            var entries = IsSqlite(Path) ? WisprFlowDictionary.Read(Path) : ReadJson(Path);
            return AttachCorrections(entries);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException)
        {
            var source = Id != WisprFlow && Path.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase)
                ? "the selected file" : Name;
            throw new SetupImportException($"Couldn't read the dictionary from {source}. Close the app that uses it, then try again.", exception);
        }
    }

    private static bool IsSqlite(string path)
    {
        Span<byte> header = stackalloc byte[16];
        using var stream = OpenShared(path);
        return stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length &&
               header.SequenceEqual("SQLite format 3\0"u8);
    }

    internal static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>The formats the Dictionary page imports: a portable word list, custom_words, or an exported dictionary.</summary>
    private static IReadOnlyList<DictionaryEntryRecord> ReadJson(string path)
    {
        const string unsupported = "This isn't a dictionary muesli can read. Choose a muesli dictionary or a Wispr Flow dictionary.";
        if (new FileInfo(path).Length > LargestJson) throw new SetupImportException(unsupported);
        var preview = new DictionaryExchangeService().PreviewImport(path, []);
        return preview.IsValid ? preview.Incoming : throw new SetupImportException(unsupported);
    }

    /// <summary>
    /// macOS <c>normalizeSpellingPairs</c>: "cube → kube" becomes the word kube, also heard as cube.
    /// Voice shortcuts keep their exact text.
    /// </summary>
    internal static IReadOnlyList<DictionaryEntryRecord> AttachCorrections(IEnumerable<DictionaryEntryRecord> entries)
    {
        var result = new List<DictionaryEntryRecord>();
        var words = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var phrase = entry.Phrase?.Trim() ?? "";
            if (phrase.Length == 0) continue;
            if (entry.Kind == DictionaryEntryKind.Shortcut)
            {
                if (!string.IsNullOrEmpty(entry.Replacement)) result.Add(entry with { Phrase = phrase });
                continue;
            }

            var word = string.IsNullOrWhiteSpace(entry.Replacement) ? phrase : entry.Replacement.Trim();
            var heard = (entry.Aliases ?? []).Prepend(phrase).Select(alias => alias?.Trim() ?? "");
            if (!words.TryGetValue(word, out var index))
            {
                words[word] = index = result.Count;
                result.Add(entry with { Phrase = word, Replacement = "", Aliases = [] });
            }
            result[index] = result[index] with { Aliases = SetupImportPlan.Combine(word, result[index].Aliases, heard) };
        }
        return result;
    }
}

/// <summary>An import that cannot go on, with a message for the user.</summary>
public sealed class SetupImportException(string message, Exception? inner = null) : Exception(message, inner);
