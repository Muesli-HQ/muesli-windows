using Microsoft.Data.Sqlite;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Persistence;
using static Muesli.Windows.Tests.CustomWordMatcherTests;

namespace Muesli.Windows.Tests;

public sealed class DictionaryStorageTests
{
    private const int VersionBeforeKinds = 5;

    [Fact]
    public void EveryFieldSurvivesASaveAndAReload()
    {
        using var directory = new TestDirectory();
        var path = directory.File("muesli.db");
        DictionaryEntryRecord[] saved =
        [
            Word("Muesli", threshold: .73, aliases: ["musli", "nüzly \"quoted\""]) with { ImportSource = "Backup" },
            Shortcut("my email", "me@example.org", "my address"),
            Word("Kvex") with { IsEnabled = false }
        ];

        using (var store = MuesliPersistenceStore.Open(path)) store.Dictionary.Replace(saved);

        using var reopened = MuesliPersistenceStore.Open(path);
        Assert.Equal(saved, reopened.Dictionary.List());
    }

    [Fact]
    public void AVersionFiveLibraryKeepsItsWordsWhenItIsUpgraded()
    {
        using var directory = new TestDirectory();
        var path = directory.File("muesli.db");
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            SchemaMigrator.Migrate(connection, [.. PersistenceSchema.Migrations.Where(migration => migration.Version <= VersionBeforeKinds)]);
            PersistenceSchema.Execute(connection, """
                INSERT INTO dictionary_entries (id, phrase, phrase_key, replacement, matching_threshold, sort_order)
                VALUES ('pair', 'museli', 'MUSELI', 'Muesli', 0.91, 0), ('word', 'Kvex', 'KVEX', '', 0.85, 1);
                """);
            Assert.Equal(VersionBeforeKinds, SchemaMigrator.ReadVersion(connection));
        }

        using var store = MuesliPersistenceStore.Open(path);

        Assert.Equal(PersistenceSchema.CurrentVersion, store.SchemaVersion);
        Assert.Equal(
        [
            new DictionaryEntryRecord { Id = "pair", Phrase = "museli", Replacement = "Muesli", MatchingThreshold = .91 },
            new DictionaryEntryRecord { Id = "word", Phrase = "Kvex" }
        ], store.Dictionary.List());
    }

    [Fact]
    public void RememberingAMishearingThatAnotherWordListsAsksFirstAndThenMovesIt()
    {
        using var directory = new TestDirectory();
        using var store = MuesliPersistenceStore.Open(directory.File("muesli.db"));
        var word = Word("Musli", aliases: ["museli", "mewsli"]);
        store.Dictionary.Replace([word]);

        Assert.Equal([word], store.Dictionary.Remember("museli", "Muesli", null));
        Assert.Equal([word], store.Dictionary.List());

        Assert.Empty(store.Dictionary.Remember("museli", "Muesli", [word]));

        var entries = store.Dictionary.List();
        Assert.Equal(["mewsli"], entries[0].Aliases);
        Assert.Equal("Muesli and Musli", DictionaryCorrectionService.Apply("museli and mewsli", entries));
    }

    [Fact]
    public void RememberingAMishearingTheWordAlreadyListsChangesNothing()
    {
        using var directory = new TestDirectory();
        using var store = MuesliPersistenceStore.Open(directory.File("muesli.db"));
        var word = Word("Muesli", aliases: "museli");
        store.Dictionary.Replace([word]);

        Assert.Empty(store.Dictionary.Remember("Museli", "Muesli", null));

        Assert.Equal([word], store.Dictionary.List());
    }
}
