using Microsoft.Data.Sqlite;

namespace Muesli.Windows.Services;

/// <summary>
/// Reads the <c>Dictionary</c> table of Wispr Flow's local database, as macOS does
/// (<c>readWisprFlowDictionary</c>). No other table is queried. Wispr Flow may be running, so its
/// folder is never written to: opening a live database normally would create or change the
/// <c>-shm</c> and <c>-wal</c> files beside it.
/// </summary>
internal static class WisprFlowDictionary
{
    private const int SnapshotAttempts = 3;
    private const string SnapshotPrefix = "muesli-import-";

    public static IReadOnlyList<DictionaryEntryRecord> Read(string path)
    {
        // With nothing waiting in a log, the file is complete and can be read in place.
        if (!HasContent(path + "-wal") && !HasContent(path + "-journal"))
            return ReadEntries($"{new Uri(path).AbsoluteUri}?immutable=1", SqliteOpenMode.ReadOnly);

        // Recent changes are still in the log. Merge a private copy and delete it straight away.
        var folder = Directory.CreateTempSubdirectory(SnapshotPrefix).FullName;
        try
        {
            return ReadEntries(CopyTo(folder, path), SqliteOpenMode.ReadWrite);
        }
        finally
        {
            Delete(folder);
        }
    }

    private static List<DictionaryEntryRecord> ReadEntries(string dataSource, SqliteOpenMode mode)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dataSource, Mode = mode, Pooling = false
        }.ToString());
        connection.Open();

        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var schema = connection.CreateCommand())
        {
            schema.CommandText = "PRAGMA table_info(\"Dictionary\")";
            using var rows = schema.ExecuteReader();
            while (rows.Read()) columns.Add(rows.GetString(1));
        }
        if (!columns.Contains("phrase"))
            throw new SetupImportException("This database doesn't have a dictionary muesli can read.");

        // Only the phrase is certain; versions of the app differ in the other columns.
        var replacement = columns.Contains("replacement") ? "replacement" : "NULL";
        var snippet = columns.Contains("isSnippet") ? "COALESCE(isSnippet, 0)" : "0";
        var where = columns.Contains("isDeleted") ? " WHERE COALESCE(isDeleted, 0) = 0" : "";
        var order = new List<string>();
        if (columns.Contains("frequencyUsed")) order.Add("COALESCE(frequencyUsed, 0) DESC");
        if (columns.Contains("modifiedAt")) order.Add("modifiedAt DESC");
        var orderBy = order.Count == 0 ? "" : $" ORDER BY {string.Join(", ", order)}";

        using var query = connection.CreateCommand();
        query.CommandText = $"SELECT phrase, {replacement}, {snippet} FROM Dictionary{where}{orderBy}";
        using var reader = query.ExecuteReader();
        var entries = new List<DictionaryEntryRecord>();
        var shortcuts = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.GetValue(0) is not string phrase || string.IsNullOrWhiteSpace(phrase)) continue;
            var text = reader.GetValue(1) as string ?? "";
            var isShortcut = reader.GetInt64(2) != 0;
            // Ordered by use, so the first of two shortcuts with the same phrase is the one in use.
            if (isShortcut && (text.Length == 0 || IsReferral(phrase, text) || !shortcuts.Add(SetupImportPlan.Key(phrase)))) continue;
            entries.Add(new DictionaryEntryRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                Phrase = phrase.Trim(),
                Replacement = text,
                Kind = isShortcut ? DictionaryEntryKind.Shortcut : DictionaryEntryKind.Vocabulary
            });
        }
        return entries;
    }

    private static bool HasContent(string path) => new FileInfo(path) is { Exists: true, Length: > 0 };

    /// <summary>Copies the database and its logs, again if the app wrote to them meanwhile.</summary>
    private static string CopyTo(string folder, string path)
    {
        var copy = Path.Combine(folder, "flow.sqlite");
        for (var attempt = 1; ; attempt++)
        {
            var before = Stamp(path);
            foreach (var suffix in (string[])["", "-wal", "-journal"])
            {
                File.Delete(copy + suffix);
                if (suffix.Length > 0 && !File.Exists(path + suffix)) continue;
                using var source = SetupImportSource.OpenShared(path + suffix);
                using var target = File.Create(copy + suffix);
                source.CopyTo(target);
            }
            if (Stamp(path) == before) return copy;
            if (attempt == SnapshotAttempts) throw new IOException("The database kept changing while it was read.");
        }
    }

    private static string Stamp(string path) => string.Join('|', ((string[])["", "-wal", "-journal"]).Select(suffix =>
        new FileInfo(path + suffix) is { Exists: true } file ? $"{file.Length}:{file.LastWriteTimeUtc.Ticks}" : "-"));

    /// <summary>Copies an earlier run could not delete, because it was ended part-way.</summary>
    private static void Delete(string folder)
    {
        try
        {
            // Only remove the files we own in this attempt's private directory.
            foreach (var suffix in (string[])["", "-wal", "-journal", "-shm"])
                File.Delete(Path.Combine(folder, "flow.sqlite" + suffix));
            Directory.Delete(folder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("A temporary import copy could not be deleted ({0})", exception.GetType().Name);
        }
    }

    /// <summary>Leaves out Wispr Flow's own built-in "refer a friend" shortcut, as macOS does.</summary>
    internal static bool IsReferral(string phrase, string replacement)
    {
        static bool Has(string text, params string[] parts) => parts.Any(part => text.Contains(part, StringComparison.OrdinalIgnoreCase));

        if (Has(replacement, "wisprflow.ai/r/", "ref.wisprflow.ai", "wispr.ai/r/", "trywispr.com/r/", "wispr.flow/r/")) return true;
        var cue = Has(replacement, "referral", "free month", "?ref=", "&ref=", "/invite/", "invite-a-friend", "invite a friend");
        return (Has(replacement, "wisprflow.ai", "wispr.ai", "trywispr.com", "wispr.flow") && (cue || Has(phrase, "referral"))) ||
               (Has(phrase, "wispr") && (cue || Has(phrase, "referral")));
    }
}
