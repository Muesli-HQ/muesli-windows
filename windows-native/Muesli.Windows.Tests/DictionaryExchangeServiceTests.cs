using System.Text;
using System.Text.Json;
using Muesli.Windows.Services;
using static Muesli.Windows.Tests.CustomWordMatcherTests;

namespace Muesli.Windows.Tests;

public sealed class DictionaryExchangeServiceTests
{
    [Fact]
    public void ExportAndImportKeepEveryFieldExceptTheId()
    {
        using var directory = new TestDirectory();
        var path = Path.Combine(directory.Path, "dictionary.json");
        DictionaryEntryRecord[] entries =
        [
            Word("Muesli", threshold: .73, aliases: ["musli", "newzly"]) with { ImportSource = "Backup" },
            Shortcut("signature", "\tThanks,\n  Team\n", "sign off") with { IsEnabled = false },
            Shortcut("omit", "")
        ];

        DictionaryExchangeService.Export(path, entries);
        var read = DictionaryExchangeService.Read(path);

        Assert.Equal(entries.Select(entry => entry with { Id = "" }), read.Select(entry => entry with { Id = "" }));
        Assert.DoesNotContain("\"id\"", File.ReadAllText(path), StringComparison.OrdinalIgnoreCase);
        Assert.Equal([path], Directory.GetFiles(directory.Path));
    }

    [Fact]
    public void ReadsTheMacConfigShapeAndGroupsPairsUnderTheirPreferredWord()
    {
        var decoded = Decode("""{"custom_words":[{"word":"kubernete","replacement":"Kubernetes"}],"other_config_key":true}""");
        var word = Assert.Single(DictionaryExchangeService.GroupSpellingPairs(decoded));
        Assert.Equal("Kubernetes", word.Phrase);
        Assert.Equal(["kubernete"], word.Aliases);
    }

    [Fact]
    public void ReadsADictionaryExportedByAnEarlierWindowsVersion()
    {
        using var directory = new TestDirectory();
        var path = Path.Combine(directory.Path, "dictionary.json");
        new AtomicJsonFile().Save(path, new
        {
            Version = 1,
            ExportedAtUtc = DateTimeOffset.UnixEpoch,
            Entries = new[] { new { Id = "one", Phrase = "museli", Replacement = "Muesli", MatchingThreshold = .91 } }
        });

        var merged = DictionaryExchangeService.Merge(DictionaryExchangeService.Read(path), []);

        var entry = Assert.Single(merged.Entries);
        Assert.Equal(("Muesli", .91), (entry.Phrase, entry.MatchingThreshold));
        Assert.Equal(["museli"], entry.Aliases);
    }

    [Theory]
    [InlineData("""{"version":99,"entries":[]}""", "version 99")]
    [InlineData("""{"unrelated":true}""", "not a valid Muesli dictionary")]
    [InlineData("not json", "not a valid Muesli dictionary")]
    [InlineData("""[{"replacement":"Muesli"}]""", "not a valid Muesli dictionary")]
    public void AnUnreadableFileIsRefusedAndLeftWhereItIs(string content, string message)
    {
        using var directory = new TestDirectory();
        var path = Path.Combine(directory.Path, "notes.json");
        File.WriteAllText(path, content);

        var error = Assert.Throws<InvalidDataException>(() => DictionaryExchangeService.Read(path));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal(content, File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFiles(directory.Path));
    }

    [Fact]
    public void RepeatedAndOutOfRangeEntriesAreMergedAndClamped()
    {
        var imported = Decode("""[{"word":"same","matching_threshold":0.8},{"word":"SAME","matching_threshold":1.4}]""");
        var result = DictionaryExchangeService.Merge(imported, []);
        var entry = Assert.Single(result.Entries);
        Assert.Equal(("SAME", DictionaryCorrectionService.MaximumThreshold), (entry.Phrase, entry.MatchingThreshold));
        Assert.Equal((1, 1, 0), (result.Added, result.Updated, result.Skipped));
    }

    [Fact]
    public void MalformedAliasesDoNotDiscardOtherWords()
    {
        var words = Decode("""[{"word":"muesli","aliases":"musli"},{"word":"TypeScript","aliases":["type script",4]}]""");
        Assert.Equal(["muesli", "TypeScript"], words.Select(word => word.Phrase));
        Assert.Empty(words[0].Aliases);
        Assert.Equal(["type script"], words[1].Aliases);
    }

    [Fact]
    public void MergeUpdatesMatchingWordsKeepsTheirIdsAndReportsCounts()
    {
        var existing = Word("Muesli", "Muesli");
        var result = DictionaryExchangeService.Merge(
            [Word(" muesli ", "Muesli", .9), Word("kubernete", "Kubernetes"), Word("   ", "ignored")], [existing]);

        Assert.Equal((1, 1, 1), (result.Added, result.Updated, result.Skipped));
        Assert.Equal((existing.Id, "muesli", .9), (result.Entries[0].Id, result.Entries[0].Phrase, result.Entries[0].MatchingThreshold));
        Assert.Equal("Kubernetes", result.Entries[1].TargetWord);
    }

    [Fact]
    public void PairsAttachToASavedWordAndASecondImportChangesNothing()
    {
        var imported = Decode("""
            [{"word":"newzly","replacement":"muesli"},{"word":"musley","replacement":"Muesli"},
             {"kind":"shortcut","word":"muesli","replacement":"my saved phrase"}]
            """);
        var saved = Word("muesli", threshold: .92, aliases: "muselee");

        var result = DictionaryExchangeService.Merge(imported, [saved]);

        Assert.Equal((saved.Id, .92), (result.Entries[0].Id, result.Entries[0].MatchingThreshold));
        Assert.Equal(["muselee", "newzly", "musley"], result.Entries[0].Aliases);
        Assert.True(result.Entries[1].IsShortcut);
        var again = DictionaryExchangeService.Merge(imported, result.Entries);
        Assert.Equal(result.Entries, again.Entries);
        Assert.Equal((0, 0), (again.Added, again.Updated));
    }

    [Fact]
    public void AMixedDictionaryKeepsShortcutsAndEmptyReplacements()
    {
        var imported = Decode("""
            {"custom_words":[{"word":"TypeScript","aliases":["type script","tea ess"]},
             {"kind":"shortcut","word":"my email","replacement":"person@example.org"},{"word":"omit","replacement":""}]}
            """);
        var original = Word("TypeScript", aliases: "old alias");

        var merged = DictionaryExchangeService.Merge(imported, [original]).Entries;

        Assert.Equal(original.Id, merged[0].Id);
        Assert.Equal(["type script", "tea ess"], merged[0].Aliases);
        Assert.Equal([false, true, true], merged.Select(entry => entry.IsShortcut));
        Assert.Equal(
            "TypeScript via person@example.org",
            DictionaryCorrectionService.Apply("type script via my email", merged));
    }

    [Theory]
    [InlineData("two words", true)]
    [InlineData("person@example.org", true)]
    [InlineData("example.org/api", true)]
    [InlineData("https://localhost", true)]
    [InlineData("mail:me", false)]
    [InlineData("Node.js", true)]
    [InlineData("v1.2", false)]
    [InlineData("Kubernetes", false)]
    public void RecognisesTextThatLooksLikeAnExpansion(string text, bool expected) =>
        Assert.Equal(expected, DictionaryExchangeService.IsShortcutReviewCandidate(text));

    [Fact]
    public void TheSavedDictionaryKeepsNewFieldsAndReadsOldOnes()
    {
        using var directory = new TestDirectory();
        var path = Path.Combine(directory.Path, "windows-dictionary.json");
        File.WriteAllText(path, """
            {"schemaVersion":1,"data":[
              {"id":"old","phrase":"museli","replacement":"Muesli","matchingThreshold":0.9},
              {"id":"odd","phrase":"Kvex","replacement":"","matchingThreshold":0.85,"kind":"something else"}]}
            """);
        var store = new AppDataStore(directory.Path);

        var old = store.LoadDictionary();
        Assert.Equal(["museli", "Kvex"], old.Select(entry => entry.Phrase));
        Assert.All(old, entry => Assert.True(entry is { IsShortcut: false, IsEnabled: true, Aliases.Count: 0 }));

        DictionaryEntryRecord[] saved = [.. old, Shortcut("my email", "me@example.org", "my address")];
        store.SaveDictionary(saved);
        Assert.Equal(saved, new AppDataStore(directory.Path).LoadDictionary());
    }

    private static IReadOnlyList<DictionaryEntryRecord> Decode(string json) =>
        DictionaryExchangeService.Decode(Encoding.UTF8.GetBytes(json));
}
