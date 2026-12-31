using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class DictionaryExchangeServiceTests
{
    [Fact]
    public void ExportPreviewAndMergePreserveLosslessFieldsAndExposeConflicts()
    {
        using var directory = new TestDirectory();
        var path = Path.Combine(directory.Path, "dictionary.json");
        var service = new DictionaryExchangeService();
        var incoming = new[]
        {
            Entry("incoming-1", "Muesli", "muesli", .73),
            Entry("incoming-2", "Raheja", "Rahija", .91)
        };
        service.Export(path, incoming);

        var existing = new[] { Entry("existing-1", "muesli", "Muesli", .85) };
        var preview = service.PreviewImport(path, existing);

        Assert.True(preview.IsValid);
        Assert.Single(preview.Additions);
        Assert.Single(preview.Conflicts);
        var merged = DictionaryExchangeService.Merge(existing, preview, replaceConflicts: true);
        Assert.Equal(2, merged.Count);
        Assert.Contains(merged, item => item.Id == "incoming-1" && item.MatchingThreshold == .73);
        Assert.Contains(merged, item => item.Id == "incoming-2" && item.Replacement == "Rahija");
    }

    [Fact]
    public void PreviewRejectsUnsupportedVersionDuplicatesAndInvalidThreshold()
    {
        using var directory = new TestDirectory();
        var path = Path.Combine(directory.Path, "dictionary.json");
        var atomic = new AtomicJsonFile();
        atomic.Save(path, new DictionaryExchangeDocument(99, DateTimeOffset.UtcNow, new[]
        {
            Entry("one", "same", "", .8),
            Entry("two", "SAME", "", 1.4)
        }));

        var preview = new DictionaryExchangeService().PreviewImport(path, []);

        Assert.False(preview.IsValid);
        Assert.Contains(preview.Errors, error => error.Contains("version", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(preview.Errors, error => error.Contains("duplicate", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(preview.Errors, error => error.Contains("threshold", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("[{\"word\":\"museli\",\"replacement\":\"Muesli\",\"matching_threshold\":0.9}]")]
    [InlineData("{\"custom_words\":[{\"word\":\"museli\",\"replacement\":\"Muesli\",\"matching_threshold\":0.9}]}")]
    public void PreviewAcceptsMacAndCliDictionaryFormats(string json)
    {
        using var directory = new TestDirectory();
        var path = Path.Combine(directory.Path, "dictionary.json");
        File.WriteAllText(path, json);

        var preview = new DictionaryExchangeService().PreviewImport(path, []);

        Assert.True(preview.IsValid, string.Join(" ", preview.Errors));
        var entry = Assert.Single(preview.Additions);
        Assert.Equal("museli", entry.Phrase);
        Assert.Equal("Muesli", entry.Replacement);
        Assert.Equal(.9, entry.MatchingThreshold);
        Assert.StartsWith("dictentry_", entry.Id, StringComparison.Ordinal);
        Assert.Equal(json, File.ReadAllText(path));
    }

    [Fact]
    public void InvalidImportDoesNotMoveOrRewriteTheSourceFile()
    {
        using var directory = new TestDirectory();
        var path = Path.Combine(directory.Path, "dictionary.json");
        File.WriteAllText(path, "{broken json");

        var preview = new DictionaryExchangeService().PreviewImport(path, []);

        Assert.False(preview.IsValid);
        Assert.Equal("{broken json", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(directory.Path));
    }

    private static readonly DictionaryEntryRecord[] Full =
    [
        new()
        {
            Id = "sig", Kind = DictionaryEntryKind.Shortcut, Phrase = "my signature", Replacement = "  Sam\r\n$1 <b>“O'Neil”</b>\n ",
            Aliases = ["sign off"], MatchingThreshold = .9, ImportSource = "Another app", IsEnabled = false
        },
        new() { Id = "quiet", Kind = DictionaryEntryKind.Shortcut, Phrase = "you know", Replacement = "", MatchingThreshold = .85 },
        new() { Id = "word", Phrase = "Muesli", Replacement = "", Aliases = ["museli", "mew slee"], MatchingThreshold = .73 },
        new() { Id = "old", Phrase = "Rahija", Replacement = "Raheja", MatchingThreshold = .91 },
        // The same phrase may be a word and a shortcut.
        new() { Id = "both", Phrase = "my signature", Replacement = "My Signature", MatchingThreshold = .85 }
    ];

    [Fact]
    public void AnExportHoldsEverythingForWindowsAndForMac()
    {
        using var directory = new TestDirectory();
        var path = directory.File("dictionary.json");
        var service = new DictionaryExchangeService();
        service.Export(path, Full);

        Assert.Equal(Full, service.PreviewImport(path, []).Additions);
        var again = service.PreviewImport(path, Full);
        Assert.True(again.IsValid, string.Join(" ", again.Errors));
        Assert.Empty(again.Additions);
        Assert.Empty(again.Conflicts);

        // What Muesli for macOS reads from the same file, taken on its own.
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        var words = json.RootElement.GetProperty("custom_words");
        var signature = words[0];
        Assert.Equal(("sig", "shortcut", "my signature", Full[0].Replacement), (signature.GetProperty("id").GetString(),
            signature.GetProperty("kind").GetString(), signature.GetProperty("word").GetString(), signature.GetProperty("replacement").GetString()));
        Assert.Equal("sign off", signature.GetProperty("aliases")[0].GetString());
        Assert.Equal("Another app", signature.GetProperty("import_source").GetString());
        Assert.False(signature.GetProperty("is_enabled").GetBoolean());
        Assert.Equal("", words[1].GetProperty("replacement").GetString());
        // macOS takes an empty replacement as "remove the phrase", so a plain word must not carry one.
        Assert.False(words[2].TryGetProperty("replacement", out _));

        var mac = directory.File("mac.json");
        File.WriteAllText(mac, $$"""{"custom_words":{{words.GetRawText()}}}""");
        Assert.Equal(Full.Select(entry => entry with { MatchingThreshold = Math.Clamp(entry.MatchingThreshold, .7, .95) }),
            service.PreviewImport(mac, []).Additions);
    }

    [Fact]
    public void MacEntriesKeepTheirKindAliasesAndOldMeaning()
    {
        var entries = Preview("""
            [
              {"id":"1","kind":"shortcut","word":"my email","aliases":["email me"," ","Email Me"],"replacement":" a@example.com\n","matching_threshold":0.85,"import_source":"Another app","is_enabled":true},
              {"id":"2","kind":"vocabulary","word":"Muesli","aliases":null,"replacement":null},
              {"id":"3","word":"you know","replacement":""},
              {"id":"4","word":"sig","replacement":"Kind regards\nSam"},
              {"id":"5","kind":"shortcut","word":"as spoken"},
              {"id":"6","word":"  "},
              {"id":"7","word":"loose","matching_threshold":0.2,"is_enabled":false}
            ]
            """).Additions;

        Assert.Equal(
        [
            new() { Id = "1", Kind = DictionaryEntryKind.Shortcut, Phrase = "my email", Aliases = ["email me"], Replacement = " a@example.com\n", MatchingThreshold = .85, ImportSource = "Another app" },
            new() { Id = "2", Phrase = "Muesli", Replacement = "", MatchingThreshold = .85 },
            new() { Id = "3", Kind = DictionaryEntryKind.Shortcut, Phrase = "you know", Replacement = "", MatchingThreshold = .85 },
            // No kind and some text: macOS reads it as a word, so it is not guessed to be a shortcut.
            new() { Id = "4", Phrase = "sig", Replacement = "Kind regards\nSam", MatchingThreshold = .85 },
            new() { Id = "5", Kind = DictionaryEntryKind.Shortcut, Phrase = "as spoken", Replacement = "as spoken", MatchingThreshold = .85 },
            new() { Id = "7", Phrase = "loose", Replacement = "", MatchingThreshold = .7, IsEnabled = false }
        ], entries);
    }

    [Fact]
    public void ImportingOverExistingEntriesMergesAliasesAndNeverReusesAnId()
    {
        DictionaryEntryRecord[] existing =
        [
            new() { Id = "a", Kind = DictionaryEntryKind.Shortcut, Phrase = "My  Email", Replacement = "old", Aliases = ["email me"], ImportSource = "Another app" },
            new() { Id = "b", Phrase = "Kiwi" }
        ];
        var preview = Preview("""
            [{"id":"b","kind":"shortcut","word":"my email","aliases":["Email me","my mail"],"replacement":"new"},
             {"id":"a","kind":"vocabulary","word":"my email"},
             {"id":"c","kind":"shortcut","word":"kiwi","replacement":"fruit"}]
            """, existing);

        Assert.Single(preview.Conflicts);
        Assert.Equal(2, preview.Additions.Count);
        Assert.Equal(["my email", "kiwi"], preview.Ambiguous, StringComparer.OrdinalIgnoreCase);

        var merged = DictionaryExchangeService.Merge(existing, preview, replaceConflicts: true);
        Assert.Equal(4, merged.Count);
        Assert.Equal(4, merged.Select(entry => entry.Id).Distinct().Count());
        Assert.Equal(("a", "new", "Another app"), (merged[0].Id, merged[0].Replacement, merged[0].ImportSource));
        Assert.Equal(["email me", "my mail"], merged[0].Aliases);
        Assert.Equal(existing[1], merged[1]);
        Assert.Equal(DictionaryEntryKind.Vocabulary, merged[2].Kind);

        var kept = DictionaryExchangeService.Merge(existing, preview, replaceConflicts: false);
        Assert.Equal(existing, kept.Take(2));
    }

    [Theory]
    [InlineData("""[{"word":"x","kind":"macro"}]""")]
    [InlineData("""[{"word":"x","kind":3}]""")]
    [InlineData("""[{"word":"x","aliases":"y"}]""")]
    [InlineData("""[{"word":"x","aliases":[1]}]""")]
    [InlineData("""[null]""")]
    [InlineData("""{"custom_words":{}}""")]
    [InlineData("""[{"kind":"shortcut","word":"my email","replacement":"1"},{"kind":"shortcut","word":"My  Email","replacement":"2"}]""")]
    [InlineData("""{"schemaVersion":1,"data":{"version":1,"entries":[null]},"custom_words":[]}""")]
    [InlineData("""{"schemaVersion":1,"data":{"version":1,"entries":[{"id":"1","phrase":"x","kind":"Macro"}]}}""")]
    [InlineData("""{"schemaVersion":1,"data":{"version":1,"entries":[{"id":"1","phrase":"x","kind":7}]}}""")]
    [InlineData("""{"schemaVersion":9,"data":{"version":1,"entries":[]},"custom_words":[{"word":"x"}]}""")]
    [InlineData("""{"something":"else"}""")]
    [InlineData("""7""")]
    public void MalformedFilesAreRefusedWithoutAnyEntries(string json)
    {
        var preview = Preview(json);
        Assert.False(preview.IsValid);
        Assert.Throws<InvalidDataException>(() => DictionaryExchangeService.Merge([], preview, true));
    }

    [Fact]
    public void AnExportFromBeforeShortcutsStillImportsAsWords()
    {
        var preview = Preview("""
            {"schemaVersion":1,"data":{"version":1,"exportedAtUtc":"2026-01-01T00:00:00+00:00",
             "entries":[{"id":"1","phrase":"my signature","replacement":"Kind regards","matchingThreshold":0.9}]}}
            """);
        Assert.Equal(new DictionaryEntryRecord { Id = "1", Phrase = "my signature", Replacement = "Kind regards", MatchingThreshold = .9 },
            Assert.Single(preview.Additions));
    }

    private static DictionaryImportPreview Preview(string json, params DictionaryEntryRecord[] existing)
    {
        using var directory = new TestDirectory();
        var path = directory.File("dictionary.json");
        File.WriteAllText(path, json);
        return new DictionaryExchangeService().PreviewImport(path, existing);
    }

    private static DictionaryEntryRecord Entry(string id, string phrase, string replacement, double threshold) => new()
    {
        Id = id,
        Phrase = phrase,
        Replacement = replacement,
        MatchingThreshold = threshold
    };
}
