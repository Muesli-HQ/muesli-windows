using Muesli.Windows.Services;
using static Muesli.Windows.Tests.CustomWordMatcherTests;

namespace Muesli.Windows.Tests;

public sealed class DictionaryBookTests
{
    [Fact]
    public void ANewEntryMustNotRepeatAWordOrATrigger()
    {
        DictionaryEntryRecord[] stored = [Word("Muesli"), Shortcut("my email", "me@example.org")];

        Assert.Contains("already in your words", DictionaryBook.Save(stored, Word("muesli")).Error);
        Assert.Contains("already have a shortcut", DictionaryBook.Save(stored, Shortcut("My  Email", "x")).Error);
        Assert.Equal(3, DictionaryBook.Save(stored, Shortcut("muesli", "a phrase")).Entries.Count);
    }

    [Fact]
    public void AMishearingWithASpellingJoinsTheSavedWord()
    {
        var word = Word("Muesli", threshold: .9);
        var result = DictionaryBook.Save([word], Word("museli", "muesli"));

        var saved = Assert.Single(result.Entries);
        Assert.Equal(result.Saved, saved);
        Assert.Equal((word.Id, "Muesli", .9), (saved.Id, saved.Phrase, saved.MatchingThreshold));
        Assert.Equal(["museli"], saved.Aliases);
    }

    [Fact]
    public void EditingKeepsTheRowAndRefusesAStaleOrDuplicateChange()
    {
        var word = Word("Muesli");
        var shortcut = Shortcut("my email", "me@example.org");
        DictionaryEntryRecord[] stored = [word, shortcut];

        var edited = DictionaryBook.Save(stored, shortcut with { Replacement = "new@example.org", Aliases = ["my address"] }, shortcut);
        Assert.Equal([word.Id, shortcut.Id], edited.Entries.Select(entry => entry.Id));
        Assert.Equal("new@example.org", edited.Entries[1].Replacement);
        Assert.Null(DictionaryBook.Save(stored, word with { Aliases = ["musli"] }, word).Error);

        Assert.Equal(DictionaryBook.ChangedElsewhere, DictionaryBook.Save(edited.Entries, shortcut, shortcut).Error);
        Assert.Equal(DictionaryBook.ChangedElsewhere, DictionaryBook.Save([word], shortcut, shortcut).Error);
        var other = Word("Kvex");
        Assert.Contains("already in your words", DictionaryBook.Save([word, other], other with { Phrase = "muesli" }, other).Error);
    }

    [Fact]
    public void AnEditThatChangesNothingKeepsWordsThatAreOffShortcutsAndAliases()
    {
        DictionaryEntryRecord[] stored =
        [
            Word("Kubernetes", threshold: .754, aliases: "cooper netties") with { IsEnabled = false, ImportSource = "Granola" },
            Shortcut("sign off", " Best regards,\nSam\r\n", "close the mail"),
            Shortcut("um you know", ""),
            Word(" Kvex")
        ];

        foreach (var entry in stored)
        {
            var shown = (entry.IsShortcut ? entry.Replacement : "").Replace("\r\n", "\r").Replace('\n', '\r');
            var draft = DictionaryBook.Draft(
                entry, entry.Kind, entry.IsShortcut ? entry.Phrase : entry.TargetWord, shown, entry.MatchingThreshold, entry.Aliases);
            Assert.Equal(entry, draft);
            Assert.Equal(stored, DictionaryBook.Save(stored, draft, entry).Entries);
        }
    }

    [Fact]
    public void AChangedEntryKeepsWhatTheEditorDoesNotShow()
    {
        var word = Word("Kubernetes") with { IsEnabled = false, ImportSource = "Granola" };
        var draft = DictionaryBook.Draft(word, word.Kind, " Kubernetes 2 ", "ignored", .9, ["cooper netties"]);

        Assert.Equal(word with { Phrase = "Kubernetes 2", MatchingThreshold = .9, Aliases = ["cooper netties"] }, draft);

        var added = DictionaryBook.Draft(null, DictionaryEntryKind.Shortcut, " sign off ", "Best regards,\rSam", .85, []);
        Assert.Equal((true, "sign off", "Best regards,\nSam", true), (added.IsShortcut, added.Phrase, added.Replacement, added.IsEnabled));
        Assert.NotEmpty(added.Id);
    }

    [Fact]
    public void AnOldPairCanBeEditedAndRemovedThroughItsGroupedRow()
    {
        DictionaryEntryRecord[] stored = [Word("newzly", "muesli"), Word("musley", "Muesli"), Word("Kvex")];
        var row = DictionaryExchangeService.GroupSpellingPairs(stored).Single(entry => entry.Phrase == "muesli");

        var saved = DictionaryBook.Save(stored, row with { Aliases = ["newzly"] }, row).Entries;
        Assert.Equal(["newzly"], saved.Single(entry => entry.Phrase == "muesli").Aliases);
        Assert.Equal("Kvex", Assert.Single(DictionaryBook.Remove(stored, row.Id)).Phrase);
        Assert.Same(stored, DictionaryBook.Remove(stored, "missing"));
    }

    [Fact]
    public void AnOldPairThatLooksLikeAnExpansionIsOfferedOnceAsAShortcut()
    {
        var email = Word("my email", "person@example.org");
        DictionaryEntryRecord[] stored = [email, Word("museli", "muesli"), Shortcut("sign off", "Best regards")];

        Assert.Equal(email, Assert.Single(DictionaryBook.Reviews(stored)));

        var shortcuts = DictionaryBook.ResolveReview(stored, email.Id, addShortcut: true);
        Assert.Empty(DictionaryBook.Reviews(shortcuts));
        Assert.Equal((true, "my email", "person@example.org"), Row(shortcuts.Single(entry => entry.Id == email.Id)));

        var words = DictionaryBook.ResolveReview(stored, email.Id, addShortcut: false);
        Assert.Empty(DictionaryBook.Reviews(words));
        var word = words.Single(entry => entry.Id == email.Id);
        Assert.Equal((false, "person@example.org", ""), Row(word));
        Assert.Equal(["my email"], word.Aliases);
    }

    [Fact]
    public void OtherEditsKeepAPendingReview()
    {
        var email = Word("my email", "person@example.org");
        var kvex = Word("Kvex");
        DictionaryEntryRecord[] stored = [email, kvex];

        Assert.Equal(email, Assert.Single(DictionaryBook.Reviews(DictionaryBook.Save(stored, Word("Muesli")).Entries)));
        Assert.Equal(email, Assert.Single(DictionaryBook.Reviews(DictionaryBook.Remove(stored, kvex.Id))));
        Assert.Equal(email, Assert.Single(DictionaryBook.Reviews(DictionaryExchangeService.Merge([Word("Muesli")], stored).Entries)));
    }

    [Fact]
    public void MovingAShortcutToWordsKeepsItsTriggersAndJoinsTheSavedSpelling()
    {
        var email = Shortcut("my email", "name@example.com");
        var correction = Shortcut("Musley", "Muesli", "Muselee");
        var preferred = Word("muesli", threshold: .9, aliases: "musley");

        var moved = DictionaryBook.MoveToWords([email, correction, preferred], correction.Id);
        moved = DictionaryBook.MoveToWords(moved, correction.Id);

        Assert.Equal([email.Id, preferred.Id], moved.Select(entry => entry.Id));
        Assert.Equal(.9, moved[1].MatchingThreshold);
        Assert.Equal(["musley", "Muselee"], moved[1].Aliases);
        Assert.Equal("muesli name@example.com", DictionaryCorrectionService.Apply("Muselee my email", moved));
    }

    [Fact]
    public void AcceptedCorrectionsAreListedUnderThePreferredWord()
    {
        var first = new DictionarySuggestion("newsly", "muesli");
        var second = new DictionarySuggestion("Musley", "Muesli");
        var settings = new MuesliSettings { DictionarySuggestions = [first, second] };
        IReadOnlyList<DictionaryEntryRecord> words = [];

        foreach (var suggestion in new[] { first, second, first })
        {
            var (updated, dictionary) = DictionarySuggestionLedger.Accept(settings, suggestion, words);
            settings = updated;
            words = dictionary ?? words;
        }

        Assert.Empty(settings.DictionarySuggestions);
        var word = Assert.Single(DictionaryExchangeService.GroupSpellingPairs(words));
        Assert.Equal((false, "muesli", ""), Row(word));
        Assert.Equal(["newsly", "Musley"], word.Aliases);
        Assert.Equal("muesli in New Delhi", DictionaryCorrectionService.Apply("newsly in New Delhi", words));
    }

    private static (bool IsShortcut, string Phrase, string Replacement) Row(DictionaryEntryRecord entry) =>
        (entry.IsShortcut, entry.Phrase, entry.Replacement);
}
