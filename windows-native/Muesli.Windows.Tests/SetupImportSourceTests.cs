using Microsoft.Data.Sqlite;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

/// <summary>Reading another app's dictionary, always from databases and files these tests create.</summary>
public sealed class SetupImportSourceTests : IDisposable
{
    private const string FullSchema =
        "CREATE TABLE Dictionary (id TEXT, phrase TEXT, replacement TEXT, isSnippet INTEGER, isDeleted INTEGER, frequencyUsed INTEGER, modifiedAt TEXT)";

    private readonly TestDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void Only_an_app_with_a_dictionary_on_this_pc_is_found_and_finding_it_does_not_open_it()
    {
        Assert.Empty(SetupImportSource.Detect(""));
        Assert.Empty(SetupImportSource.Detect(_directory.Path));

        var database = WisprDatabasePath();
        File.WriteAllText(database, "");
        Assert.Empty(SetupImportSource.Detect(_directory.Path));

        // Exclusive access: detection would fail if it tried to read.
        File.WriteAllText(database, "x");
        using var held = new FileStream(database, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var found = Assert.Single(SetupImportSource.Detect(_directory.Path));
        Assert.Equal((SetupImportSource.WisprFlow, "Wispr Flow", database), (found.Id, found.Name, found.Path));
    }

    [Fact]
    public void Words_corrections_and_exact_shortcuts_are_read()
    {
        var database = WisprDatabasePath();
        Create(database, FullSchema,
            "('1','Kubernetes',NULL,0,0,5,'2026-01-01')",
            "('2','cube','kube',0,0,4,'2026-01-01')",
            "('3','coob','kube',0,NULL,3,'2026-01-01')",
            "('4','my address','1 Synthetic Way' || char(10) || '  Suite 2  ',1,0,9,'2026-01-01')",
            "('5','deleted word',NULL,0,1,9,'2026-01-01')",
            "('6','  ',NULL,0,0,9,'2026-01-01')",
            "('7','empty shortcut','',1,0,9,'2026-01-01')");

        var entries = Read(database);

        Assert.Equal(["my address", "Kubernetes", "kube"], entries.Select(entry => entry.Phrase));
        var shortcut = entries[0];
        Assert.Equal((DictionaryEntryKind.Shortcut, "1 Synthetic Way\n  Suite 2  "), (shortcut.Kind, shortcut.Replacement));
        Assert.All(entries.Skip(1), word => Assert.Equal((DictionaryEntryKind.Vocabulary, ""), (word.Kind, word.Replacement)));
        Assert.Empty(entries[1].Aliases);
        Assert.Equal(["cube", "coob"], entries[2].Aliases);
    }

    [Fact]
    public void The_most_used_of_two_shortcuts_with_the_same_phrase_is_read()
    {
        var database = WisprDatabasePath();
        Create(database, FullSchema, "('1','sign off','old',1,0,1,'2026-01-02')", "('2','Sign  Off','current',1,0,8,'2026-01-01')");
        Assert.Equal("current", Assert.Single(Read(database)).Replacement);
    }

    [Fact]
    public void The_apps_own_referral_shortcut_is_left_out()
    {
        var database = WisprDatabasePath();
        Create(database, FullSchema,
            "('1','wispr referral','https://wisprflow.ai/r/SYNTHETIC',1,0,1,'')",
            "('2','my site','https://example.com/?ref=blog',1,0,1,'')");
        Assert.Equal("my site", Assert.Single(Read(database)).Phrase);
    }

    [Fact]
    public void An_older_table_with_only_phrases_is_read_as_words()
    {
        var database = WisprDatabasePath();
        Create(database, "CREATE TABLE Dictionary (phrase TEXT)", "('Anthropic')");
        Assert.Equal(("Anthropic", DictionaryEntryKind.Vocabulary), Assert.Single(Read(database)) is var word ? (word.Phrase, word.Kind) : default);
    }

    [Fact]
    public void Reading_a_closed_database_leaves_its_folder_as_it_was()
    {
        var database = WisprDatabasePath();
        // The header still says WAL after the app closed, which makes an ordinary open add files beside it.
        Create(database, "PRAGMA journal_mode=WAL; " + FullSchema, "('1','Muesli',NULL,0,0,1,'')");
        var folder = Path.GetDirectoryName(database)!;
        Assert.Equal(["flow.sqlite"], Directory.GetFiles(folder).Select(Path.GetFileName));
        var (bytes, written) = (File.ReadAllBytes(database), File.GetLastWriteTimeUtc(database));

        Assert.Single(Read(database));

        Assert.Equal(["flow.sqlite"], Directory.GetFiles(folder).Select(Path.GetFileName));
        Assert.Equal(bytes, File.ReadAllBytes(database));
        Assert.Equal(written, File.GetLastWriteTimeUtc(database));
    }

    [Fact]
    public void Changes_a_running_app_has_not_merged_yet_are_read_from_a_private_copy()
    {
        var database = WisprDatabasePath();
        using var app = Open(database, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; " + FullSchema);
        Execute(app, "INSERT INTO Dictionary VALUES ('1','just added',NULL,0,0,1,'')");
        var log = database + "-wal";
        Assert.True(new FileInfo(log).Length > 0);
        var before = (Shared(database), Shared(log), Copies());

        Assert.Equal("just added", Assert.Single(Read(database)).Phrase);

        Assert.Equal(before.Item1, Shared(database));
        Assert.Equal(before.Item2, Shared(log));
        // The copy is deleted straight away. Another test may be reading at the same time, so only ours is checked.
        Assert.DoesNotContain(Copies().Except(before.Item3), folder => File.Exists(Path.Combine(folder, "flow.sqlite")) &&
            Shared(Path.Combine(folder, "flow.sqlite")).SequenceEqual(before.Item1));
        // The app can go on writing.
        Execute(app, "INSERT INTO Dictionary VALUES ('2','later',NULL,0,0,1,'')");
    }

    [Fact]
    public void A_folder_name_with_uri_characters_is_read()
    {
        var folder = Directory.CreateDirectory(_directory.File("a b#c%20&d")).FullName;
        var database = Path.Combine(folder, "flow.sqlite");
        Create(database, FullSchema, "('1','Muesli',NULL,0,0,1,'')");
        Assert.Single(SetupImportSource.FromFile(database).Read());
    }

    [Fact]
    public void Another_apps_database_is_refused_in_plain_words()
    {
        var database = _directory.File("notes.sqlite");
        Create(database, "CREATE TABLE Notes (body TEXT)", "('private')");
        Assert.Equal("No supported dictionary was found in this file.", Failure(database).Message);
    }

    [Fact]
    public void A_damaged_locked_or_missing_source_fails_without_details_from_sqlite()
    {
        var damaged = _directory.File("damaged.sqlite");
        File.WriteAllBytes(damaged, [.. "SQLite format 3\0"u8, .. new byte[4096]]);
        Assert.Contains("Couldn't read the dictionary from the selected file", Failure(damaged).Message);
        Assert.Contains("Couldn't read the dictionary from gone.json", Failure(_directory.File("gone.json")).Message);

        var locked = _directory.File("locked.sqlite");
        Create(locked, FullSchema);
        using var held = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Contains("Close the app that uses it", Failure(locked).Message);
    }

    [Theory]
    [InlineData("""[{"word":"Kubernetes"},{"word":"cube","replacement":"kube"}]""")]
    [InlineData("""{"custom_words":[{"word":"Kubernetes"},{"word":"cube","replacement":"kube"}]}""")]
    public void A_portable_word_list_is_read(string json)
    {
        var entries = ReadJson(json);
        Assert.Equal(["Kubernetes", "kube"], entries.Select(entry => entry.Phrase));
        Assert.Equal(["cube"], entries[1].Aliases);
    }

    [Fact]
    public void An_exported_muesli_dictionary_is_read()
    {
        var path = _directory.File("dictionary.json");
        new DictionaryExchangeService().Export(path, [new DictionaryEntryRecord { Id = "a", Phrase = "cube", Replacement = "kube" }]);
        Assert.Equal("kube", Assert.Single(SetupImportSource.FromFile(path).Read()).Phrase);
    }

    /// <summary>Needs the dictionary exchange to carry the kind and aliases of an entry.</summary>
    [Fact]
    public void A_portable_list_keeps_shortcuts_exact_and_aliases_with_their_word()
    {
        var entries = ReadJson("""
            [{"word":"my address","replacement":"1 Synthetic Way\n  Suite 2","kind":"shortcut"},
             {"word":"Muesli","aliases":["mew slee","Muesli"]}]
            """);
        Assert.Equal((DictionaryEntryKind.Shortcut, "1 Synthetic Way\n  Suite 2"), (entries[0].Kind, entries[0].Replacement));
        Assert.Equal(["mew slee"], entries[1].Aliases);
    }

    [Theory]
    [InlineData("phrase,replacement\ncube,kube")]
    [InlineData("""{"snippets":[{"trigger":"a","text":"b"}]}""")]
    [InlineData("""["just","words"]""")]
    [InlineData("""{"version":99,"entries":[]}""")]
    [InlineData("")]
    public void A_file_in_an_unknown_format_is_refused(string content)
    {
        var path = _directory.File("export.json");
        File.WriteAllText(path, content);
        Assert.StartsWith("This isn't a dictionary muesli can read.", Failure(path).Message);
    }

    [Fact]
    public void An_installed_app_is_distinct_from_a_local_dictionary()
    {
        var local = _directory.Path;
        var wispr = Directory.CreateDirectory(_directory.File("WisprFlow")).FullName;
        var willow = Directory.CreateDirectory(_directory.File(Path.Combine("Programs", "Willow Voice"))).FullName;
        var willowExe = Path.Combine(willow, "Willow Voice.exe");
        var resource = Path.Combine(wispr, "app.ico");
        File.WriteAllBytes(resource, [1]);
        // A stale icon by itself is not an installation.
        Assert.Empty(SetupImportSource.Detect(local, local));
        File.WriteAllBytes(Path.Combine(wispr, "Wispr Flow.exe"), [1]);
        File.WriteAllBytes(willowExe, [1]);
        var installed = SetupImportSource.Detect(local, local);
        Assert.Equal(["Wispr Flow", "Willow Voice"], installed.Select(app => app.Name));
        Assert.Equal([resource, willowExe], installed.Select(app => app.IconPath));
        Assert.All(installed, app =>
        {
            Assert.False(app.HasDictionary);
            Assert.Throws<SetupImportException>(() => app.Read());
        });

        var path = WisprDatabasePath();
        File.WriteAllBytes(path, [1]);
        using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var available = Assert.Single(SetupImportSource.Detect(local, local), app => app.HasDictionary);
        Assert.Equal((path, resource), (available.Path, available.IconPath));
    }

    [Fact]
    public void A_selected_dictionary_does_not_supply_its_own_icon()
    {
        File.WriteAllBytes(_directory.File("app.ico"), [1]);
        var picked = SetupImportSource.FromFile(_directory.File("Flow.SQLite"));
        Assert.Equal("Wispr Flow", picked.Name);
        Assert.True(picked.IsSelectedWisprFile);
        Assert.Null(picked.IconPath);
        Assert.True(picked.HasDictionary);
        Assert.Equal("Dictionary file", SetupImportSource.FromFile(_directory.File("other.sqlite")).Name);
    }

    private string WisprDatabasePath() => Path.Combine(Directory.CreateDirectory(_directory.File("Wispr Flow")).FullName, "flow.sqlite");

    private IReadOnlyList<DictionaryEntryRecord> Read(string database)
    {
        Assert.Equal(database, Assert.Single(SetupImportSource.Detect(_directory.Path)).Path);
        return SetupImportSource.Detect(_directory.Path)[0].Read();
    }

    private IReadOnlyList<DictionaryEntryRecord> ReadJson(string json)
    {
        var path = _directory.File("words.json");
        File.WriteAllText(path, json);
        return SetupImportSource.FromFile(path).Read();
    }

    private static SetupImportException Failure(string path) => Assert.Throws<SetupImportException>(() => SetupImportSource.FromFile(path).Read());

    private static string[] Copies() => Directory.GetDirectories(Path.GetTempPath(), "muesli-import-*");

    private static byte[] Shared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static void Create(string path, string schema, params string[] rows)
    {
        using var connection = Open(path, schema);
        var table = schema.Contains("Notes") ? "Notes" : "Dictionary";
        foreach (var row in rows) Execute(connection, $"INSERT INTO {table} VALUES {row}");
    }

    private static SqliteConnection Open(string path, string schema)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        Execute(connection, schema);
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
