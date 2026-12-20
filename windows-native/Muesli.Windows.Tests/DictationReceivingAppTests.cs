using Microsoft.Data.Sqlite;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Tests;

/// <summary>Schema 2: dictations record the app they were pasted into.</summary>
public sealed class DictationReceivingAppTests
{
    [Fact]
    public void A_version_1_library_upgrades_and_keeps_its_dictations_without_an_app()
    {
        using var directory = new TestDirectory();
        var path = directory.File("muesli.db");
        // A library exactly as v0.1.0 and v0.1.1 left it.
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            SchemaMigrator.Migrate(connection, PersistenceSchema.Migrations.Where(migration => migration.Version == 1).ToList());
            PersistenceSchema.Execute(connection, """
                INSERT INTO dictations (id, created_at_utc, updated_at_utc, text, word_count)
                VALUES ('old', 638000000000000000, 638000000000000000, 'Written before schema 2', 4);
                """);
            Assert.Equal(1, SchemaMigrator.ReadVersion(connection));
        }

        using var store = MuesliPersistenceStore.Open(path);

        Assert.Equal(PersistenceSchema.Migrations[^1].Version, store.SchemaVersion);
        var old = store.Dictations.Find("old");
        Assert.NotNull(old);
        Assert.Equal("Written before schema 2", old.Text);
        Assert.Null(old.AppId);
        Assert.Null(old.AppName);
    }

    [Fact]
    public void The_receiving_app_round_trips_and_survives_a_text_correction()
    {
        using var directory = new TestDirectory();
        using var store = MuesliPersistenceStore.Open(directory.File("muesli.db"));
        var adapter = new SqliteLibraryHistoryAdapter(store);

        adapter.AppendDictation(new PersistedDictation("d1", DateTime.Now, "Ship it", 900, "parakeet", "Slack.exe", " Slack "));
        adapter.AppendDictation(new PersistedDictation("d2", DateTime.Now, "A voice note", 900, "parakeet"));

        var saved = store.Dictations.Find("d1")!;
        Assert.Equal("slack", saved.AppId);
        Assert.Equal("Slack", saved.AppName);
        Assert.Null(store.Dictations.Find("d2")!.AppId);

        Assert.True(adapter.TryUpdateDictationText("d1", "Ship it", "Ship it today"));
        var corrected = adapter.RecentDictations(5).Single(dictation => dictation.Id == "d1");
        Assert.Equal("Ship it today", corrected.Text);
        Assert.Equal("slack", corrected.AppId);
        Assert.Equal("Slack", corrected.AppName);
    }

    [Fact]
    public void Saving_the_dictation_list_keeps_each_app()
    {
        using var directory = new TestDirectory();
        using var store = MuesliPersistenceStore.Open(directory.File("muesli.db"));
        var adapter = new SqliteLibraryHistoryAdapter(store);
        adapter.AppendDictation(new PersistedDictation("d1", DateTime.Now, "First", 900, "parakeet", "code", "Visual Studio Code"));

        // A page that edits the list hands back what it read, possibly without the app.
        adapter.SaveDictations([new PersistedDictation("d1", DateTime.Now, "First, edited", 900, "parakeet")]);

        var saved = store.Dictations.Find("d1")!;
        Assert.Equal("First, edited", saved.Text);
        Assert.Equal("code", saved.AppId);
        Assert.Equal("Visual Studio Code", saved.AppName);
    }

    [Fact]
    public void The_app_is_added_to_a_saved_dictation_once_it_was_delivered()
    {
        using var directory = new TestDirectory();
        using var store = MuesliPersistenceStore.Open(directory.File("muesli.db"));
        var adapter = new SqliteLibraryHistoryAdapter(store);
        adapter.AppendDictation(new PersistedDictation("d1", DateTime.Now, "Pasted later", 900, "parakeet"));
        Assert.Null(store.Dictations.Find("d1")!.AppId);

        Assert.True(adapter.TrySetDictationApp("d1", "WhatsApp.exe", "WhatsApp"));
        Assert.False(adapter.TrySetDictationApp("deleted", "slack", "Slack"));

        var saved = store.Dictations.Find("d1")!;
        Assert.Equal("Pasted later", saved.Text);
        Assert.Equal("whatsapp", saved.AppId);
        Assert.Equal("WhatsApp", saved.AppName);
    }

    [Fact]
    public void The_apps_in_use_are_read_without_loading_dictations()
    {
        using var directory = new TestDirectory();
        using var store = MuesliPersistenceStore.Open(directory.File("muesli.db"));
        var adapter = new SqliteLibraryHistoryAdapter(store);
        adapter.AppendDictation(new PersistedDictation("d1", DateTime.Now, "One", 900, "parakeet", "slack", "Slack"));
        adapter.AppendDictation(new PersistedDictation("d2", DateTime.Now, "Two", 900, "parakeet", "slack", "Slack"));
        adapter.AppendDictation(new PersistedDictation("d3", DateTime.Now, "Three", 900, "parakeet", "code", "Visual Studio Code"));
        adapter.AppendDictation(new PersistedDictation("d4", DateTime.Now, "Voice note", 900, "parakeet"));

        Assert.Equal(["code", "slack"], store.Dictations.AppIds().Order(StringComparer.Ordinal));
        Assert.True(store.Dictations.HasApp("code"));
        Assert.True(adapter.DeleteDictation("d3"));
        Assert.False(store.Dictations.HasApp("code"));
        Assert.Equal(["slack"], store.Dictations.AppIds());
    }

    [Theory]
    [InlineData(@"C:\Program Files\Google\Chrome\Application\chrome.exe", "Google Chrome", "Google Chrome", "chrome", "Google Chrome")]
    [InlineData(@"C:\Users\me\AppData\Local\slack\app-4.41\slack.exe", "", "Slack", "slack", "Slack")]
    [InlineData(@"C:\Tools\NOTEPAD.EXE", null, null, "notepad", "NOTEPAD")]
    public void An_executable_is_named_from_its_version_resource(
        string path, string? description, string? product, string expectedId, string expectedName)
    {
        var app = DictationApps.FromExecutable(path, description, product);

        Assert.NotNull(app);
        Assert.Equal(expectedId, app.Id);
        Assert.Equal(expectedName, app.Name);
    }

    [Fact]
    public void A_missing_executable_names_no_app()
    {
        Assert.Null(DictationApps.FromExecutable(null, "Slack", "Slack"));
        Assert.Null(DictationApps.FromExecutable("  ", "Slack", "Slack"));
        Assert.Null(DictationApps.NormalizeId(".exe"));
    }
}
