using Microsoft.Data.Sqlite;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Tests;

/// <summary>Shortcuts, aliases and import details survive a restart, and older libraries upgrade without guesses.</summary>
public sealed class VoiceShortcutStorageTests
{
    private static readonly DictionaryEntryRecord Shortcut = new()
    {
        Id = "sig", Kind = DictionaryEntryKind.Shortcut, Phrase = "my signature", Replacement = "Sam\n  $1 “O'Neil”\n",
        Aliases = ["sign off", "adiós \"amigo\""], MatchingThreshold = .9, ImportSource = "Another app", IsEnabled = false
    };

    private static readonly DictionaryEntryRecord Word = new()
    {
        Id = "word", Phrase = "Muesli", Replacement = "", Aliases = ["museli"], MatchingThreshold = .73
    };

    [Fact]
    public void AVersion3LibraryKeepsEveryRowAsAWord()
    {
        using var directory = new TestDirectory();
        var path = PersistencePaths.DatabasePathFor(directory.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            connection.Open();
            SchemaMigrator.Migrate(connection, [.. PersistenceSchema.Migrations.Where(migration => migration.Version <= 3)]);
            // The last two look like shortcuts. Only the user can say whether they are.
            PersistenceSchema.Execute(connection, """
                INSERT INTO dictionary_entries (id, phrase, phrase_key, replacement, matching_threshold, sort_order) VALUES
                    ('a', 'museli', 'MUSELI', 'Muesli', 0.73, 0),
                    ('b', 'Raheja', 'RAHEJA', '', 0.9, 1),
                    ('c', 'my address', 'MY ADDRESS', '1 High Street' || char(13, 10) || 'Town', 0.85, 2),
                    ('d', 'my signature', 'MY SIGNATURE', 'Kind regards, Sam O''Neil, Acme Limited, 1 High Street', 0.85, 3);
                """);
        }

        Assert.True(LibraryDatabaseStartup.Prepare(directory.Path).IsReady);
        for (var launch = 0; launch < 2; launch++)
        {
            using var history = SqliteLibraryHistoryAdapter.Open(directory.Path);
            Assert.Equal(PersistenceSchema.CurrentVersion, history.Store.SchemaVersion);
            Assert.Equal(
            [
                new DictionaryEntryRecord { Id = "a", Phrase = "museli", Replacement = "Muesli", MatchingThreshold = .73 },
                new DictionaryEntryRecord { Id = "b", Phrase = "Raheja", Replacement = "", MatchingThreshold = .9 },
                new DictionaryEntryRecord { Id = "c", Phrase = "my address", Replacement = "1 High Street\r\nTown", MatchingThreshold = .85 },
                new DictionaryEntryRecord { Id = "d", Phrase = "my signature", Replacement = "Kind regards, Sam O'Neil, Acme Limited, 1 High Street", MatchingThreshold = .85 }
            ], history.LoadDictionary());
        }
    }

    [Fact]
    public void EveryFieldSurvivesRestartsEditsAndMoves()
    {
        using var library = new Library();
        library.History.SaveDictionary([Shortcut, Word]);
        library.Reopen();
        Assert.Equal([Shortcut, Word], library.History.LoadDictionary());

        // Same id: an alias, a switch and a kind on their own must each be written.
        foreach (var changed in new[]
                 {
                     Shortcut with { Aliases = ["bye"] }, Shortcut with { IsEnabled = true },
                     Shortcut with { Kind = DictionaryEntryKind.Vocabulary }, Shortcut with { ImportSource = null }
                 })
        {
            library.History.SaveDictionary([changed, Word]);
            library.Reopen();
            Assert.Equal([changed, Word], library.History.LoadDictionary());
        }

        library.History.SaveDictionary([Word]);
        library.Reopen();
        Assert.Equal(Word, Assert.Single(library.History.LoadDictionary()));
    }

    [Fact]
    public void InvalidRowsAreRefusedAsAWholeAndDamagedAliasesDoNotStopDictation()
    {
        using var library = new Library();
        library.History.SaveDictionary([Shortcut, Word]);
        Assert.Throws<PersistenceException>(() => library.History.SaveDictionary([Word with { Phrase = "new" }, Shortcut with { Kind = (DictionaryEntryKind)7 }]));
        Assert.Throws<PersistenceException>(() => library.History.SaveDictionary([Word with { Aliases = [" "] }]));
        Assert.Equal([Shortcut, Word], library.History.LoadDictionary());

        library.History.Store.Database.Write(connection => PersistenceSchema.Execute(connection,
            "UPDATE dictionary_entries SET aliases_json = '{\"not\":\"a list\"}' WHERE id = 'word';"));
        Assert.Equal([Shortcut, Word with { Aliases = [] }], library.History.LoadDictionary());
        Assert.Throws<SqliteException>(() => library.History.Store.Database.Write(connection => PersistenceSchema.Execute(connection,
            "UPDATE dictionary_entries SET kind = 'other' WHERE id = 'word';")));
    }

    [Theory]
    [InlineData("my signature")]
    [InlineData("sign off")]
    public void DisabledShortcutsDoNotBlockCorrectionsOrSuggestions(string phrase)
    {
        using var library = new Library(phrase);
        var disabled = Shortcut with { IsEnabled = false };
        library.History.SaveDictionary([disabled]);
        var settings = new MuesliSettings { EnableDictionaryCorrectionPrompts = true };
        var suggestion = new DictionarySuggestion(phrase, "Sam");
        Assert.NotNull(DictionarySuggestionLedger.Add(settings, suggestion, [disabled]).Prompt);
        var accepted = DictionarySuggestionLedger.Accept(settings, suggestion, [disabled]).Dictionary;
        Assert.NotNull(accepted);
        Assert.Contains(disabled, accepted);
        Assert.Contains(accepted, entry => entry.Kind == DictionaryEntryKind.Vocabulary &&
            entry.Phrase == phrase && entry.Replacement == "Sam");

        Assert.True(library.Correct(phrase, "Sam").Succeeded);
        var entries = library.History.LoadDictionary();
        Assert.Contains(disabled, entries);
        Assert.Contains(entries, entry => entry.Kind == DictionaryEntryKind.Vocabulary &&
            entry.Phrase == phrase && entry.Replacement == "Sam");
        Assert.Equal("Sam", Assert.Single(library.History.LoadDictations()).Text);
        Assert.NotNull(DictionaryEntryRules.Validate(
            new DictionaryEntryRecord { Id = "draft", Phrase = phrase }, null, [disabled]));
    }

    [Theory]
    [InlineData("Muesli")]
    [InlineData("Musli")]
    public void ADisabledCorrectionMustActuallyApplyOnceRemembered(string previous)
    {
        using var library = new Library("museli");
        var disabled = Word with { Phrase = "museli", Replacement = previous, Aliases = [], IsEnabled = false };
        library.History.SaveDictionary([disabled]);
        var result = library.Correct("museli", "Muesli");
        if (previous != "Muesli")
        {
            Assert.Equal(DictationCorrectionOutcome.Conflict, result.Outcome);
            Assert.Equal(disabled, Assert.Single(library.History.LoadDictionary()));
            result = library.Correct("museli", "Muesli", confirmed: result.Conflicts);
        }
        Assert.True(result.Succeeded);
        var saved = library.History.LoadDictionary();
        Assert.Equal(disabled with { Replacement = "Muesli", IsEnabled = true }, Assert.Single(saved));
        Assert.Equal("Muesli", DictionaryCorrectionService.Apply("museli", saved));
        AssertAcceptedSuggestionApplies(disabled);
    }

    [Fact]
    public void RememberingADisabledAliasLeavesOtherSpellingsOff()
    {
        using var library = new Library("museli");
        var disabled = Word with { IsEnabled = false, Aliases = ["museli", "another spelling"] };
        library.History.SaveDictionary([disabled]);
        Assert.True(library.Correct("museli", "Muesli").Succeeded);
        var saved = library.History.LoadDictionary();
        Assert.Contains(disabled with { Aliases = ["another spelling"] }, saved);
        Assert.Equal("Muesli", DictionaryCorrectionService.Apply("museli", saved));
        AssertAcceptedSuggestionApplies(disabled);
    }

    private static void AssertAcceptedSuggestionApplies(DictionaryEntryRecord disabled)
    {
        var settings = new MuesliSettings { EnableDictionaryCorrectionPrompts = true };
        var suggestion = new DictionarySuggestion("museli", "Muesli");
        Assert.NotNull(DictionarySuggestionLedger.Add(settings, suggestion, [disabled]).Prompt);
        var accepted = DictionarySuggestionLedger.Accept(settings, suggestion, [disabled]).Dictionary;
        Assert.NotNull(accepted);
        Assert.Equal("Muesli", DictionaryCorrectionService.Apply("museli", accepted));
        if (disabled.Aliases.Length != 0)
            Assert.Contains(disabled with { Aliases = ["another spelling"] }, accepted);
    }

    [Fact]
    public void RememberingACorrectionNeverChangesAnEnabledShortcut()
    {
        using var library = new Library("my signature");
        var active = Shortcut with { IsEnabled = true };
        foreach (var shortcut in new[] { active, active with { Phrase = "other", Aliases = ["my signature"] } })
        {
            library.History.SaveDictionary([shortcut]);
            var result = library.Correct("my signature", "Sam");
            Assert.Equal(DictationCorrectionOutcome.Invalid, result.Outcome);
            Assert.Contains("voice shortcut", result.Message, StringComparison.Ordinal);
            Assert.Equal(shortcut, Assert.Single(library.History.LoadDictionary()));
            Assert.Equal("my signature", Assert.Single(library.History.LoadDictations()).Text);
        }
        // Correcting only this dictation is still possible.
        Assert.True(library.Correct("my signature", "Sam", remember: false).Succeeded);
    }

    [Fact]
    public void RememberingAMishearingUsesOrMovesTheWordThatListsIt()
    {
        using var library = new Library("museli museli");
        library.History.SaveDictionary([Word]);
        Assert.True(library.Correct("museli", "Muesli").Succeeded);
        Assert.Equal(Word, Assert.Single(library.History.LoadDictionary()));

        var conflict = library.Correct("museli", "Granola");
        Assert.Equal(DictationCorrectionOutcome.Conflict, conflict.Outcome);
        Assert.Equal(Word, Assert.Single(conflict.Conflicts!));
        Assert.Equal(Word, Assert.Single(library.History.LoadDictionary()));

        Assert.True(library.Correct("museli", "Granola", confirmed: conflict.Conflicts).Succeeded);
        var entries = library.History.LoadDictionary();
        Assert.Equal(Word with { Aliases = [] }, entries[0]);
        Assert.Equal(("museli", "Granola", DictionaryEntryKind.Vocabulary), (entries[1].Phrase, entries[1].Replacement, entries[1].Kind));
        Assert.Equal("Muesli Granola", Assert.Single(library.History.LoadDictations()).Text);
    }

    private sealed class Library : IDisposable
    {
        private readonly TestDirectory _directory = new();

        public Library(string dictation = "text")
        {
            Assert.True(LibraryDatabaseStartup.Prepare(_directory.Path).IsReady);
            History = SqliteLibraryHistoryAdapter.Open(_directory.Path);
            History.AppendDictation(new PersistedDictation("d", new DateTime(2026, 11, 18, 10, 0, 0, DateTimeKind.Utc).ToLocalTime(), dictation, 100, "test-model"));
        }

        public SqliteLibraryHistoryAdapter History { get; private set; }

        public DictationCorrectionResult Correct(string phrase, string replacement, bool remember = true, IReadOnlyList<DictionaryEntryRecord>? confirmed = null)
        {
            var text = Assert.Single(History.LoadDictations()).Text;
            return new DictationCorrectionService(History).Save(
                new DictationCorrectionSelection("d", text, text.IndexOf(phrase, StringComparison.Ordinal), phrase.Length), replacement, remember, confirmed);
        }

        public void Reopen()
        {
            History.Dispose();
            History = SqliteLibraryHistoryAdapter.Open(_directory.Path);
        }

        public void Dispose()
        {
            History.Dispose();
            _directory.Dispose();
        }
    }
}
