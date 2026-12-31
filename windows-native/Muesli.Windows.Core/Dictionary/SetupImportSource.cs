using Microsoft.Data.Sqlite;

namespace Muesli.Windows.Services;

/// <summary>A local dictionary setup can bring over. It names a place; nothing in it has been read.</summary>
public sealed record SetupImportSource(string Id, string Name, string Path, DateTimeOffset ModifiedAt)
{
    public const string WisprFlow = "wispr-flow";

    private const long LargestJson = 20 * 1024 * 1024;

    /// <summary>
    /// The apps whose dictionary is a local file muesli can read (macOS
    /// <c>ExternalAppMigrationDiscovery</c>). Only looks whether the file exists; never opens it.
    /// Willow Voice keeps its dictionary online and muesli for Windows cannot import Granola's
    /// meeting export, so neither is offered.
    /// </summary>
    /// <param name="roamingAppData">The user's %APPDATA% folder.</param>
    public static IReadOnlyList<SetupImportSource> Detect(string roamingAppData)
    {
        if (string.IsNullOrWhiteSpace(roamingAppData)) return [];
        try
        {
            var database = new FileInfo(System.IO.Path.Combine(roamingAppData, "Wispr Flow", "flow.sqlite"));
            return database is { Exists: true, Length: > 0 }
                ? [new SetupImportSource(WisprFlow, "Wispr Flow", database.FullName, database.LastWriteTimeUtc)]
                : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    /// <summary>A file the user chose.</summary>
    public static SetupImportSource FromFile(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        return new SetupImportSource($"file:{full.ToUpperInvariant()}", System.IO.Path.GetFileName(full), full, File.GetLastWriteTimeUtc(full));
    }

    /// <summary>
    /// Reads the dictionary without changing the source: the words and voice shortcuts, with each
    /// correction attached to the word it stands for.
    /// </summary>
    /// <exception cref="SetupImportException">Says in plain words why there is nothing to import.</exception>
    public IReadOnlyList<DictionaryEntryRecord> Read()
    {
        try
        {
            var entries = IsSqlite(Path) ? WisprFlowDictionary.Read(Path) : ReadJson(Path);
            return AttachCorrections(entries);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException)
        {
            throw new SetupImportException($"Couldn't read the dictionary from {Name}. Close the app that uses it, then try again.", exception);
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
        const string unsupported = "This isn't a dictionary muesli can read. Choose a muesli dictionary (.json) or Wispr Flow's flow.sqlite.";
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
