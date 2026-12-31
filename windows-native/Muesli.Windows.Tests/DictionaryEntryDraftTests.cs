using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

/// <summary>What the word and shortcut editor may save, and that it never loses what it does not show.</summary>
public sealed class DictionaryEntryDraftTests
{
    private static readonly DictionaryEntryRecord Correction = new()
    {
        Id = "old", Phrase = "museli", Replacement = "Muesli", MatchingThreshold = .73
    };

    private static readonly DictionaryEntryRecord Signature = new()
    {
        Id = "sig", Kind = DictionaryEntryKind.Shortcut, Phrase = "my signature", Replacement = "Sam\r\n  O'Neil ",
        Aliases = ["sign off"], MatchingThreshold = .9, ImportSource = "Another app"
    };

    public static TheoryData<DictionaryEntryRecord> StoredRows() => new(
        Correction,
        Signature,
        Signature with { IsEnabled = false, Replacement = "" },
        Correction with { Aliases = ["mew slee"], ImportSource = "Another app", IsEnabled = false },
        // Older rows: a word that repeats itself, one without a replacement, and untrimmed text.
        new DictionaryEntryRecord { Id = "same", Phrase = "Raheja", Replacement = "Raheja", MatchingThreshold = .99 },
        new DictionaryEntryRecord { Id = "plain", Phrase = " Raheja ", Replacement = "" },
        new DictionaryEntryRecord { Id = "long", Phrase = "my address", Replacement = "1 High Street\r\nTown" });

    [Theory]
    [MemberData(nameof(StoredRows))]
    public void SavingAnUntouchedRowChangesNothing(DictionaryEntryRecord row)
    {
        var (entries, error) = DictionaryEntryDraft.From(row).Save([row], row);
        Assert.Null(error);
        Assert.Equal(row, Assert.Single(entries!));
    }

    [Fact]
    public void AnOlderCorrectionIsShownSpellingFirstAndKeepsItsShape()
    {
        var draft = DictionaryEntryDraft.From(Correction);
        Assert.Equal("Muesli", draft.Phrase);
        Assert.Equal(["museli"], draft.Aliases);
        Assert.Equal(DictionaryEntryKind.Vocabulary, draft.Kind);

        var saved = Assert.Single((draft with { Phrase = "Müsli", Aliases = ["museli", " mew slee "] }).Save([Correction], Correction).Entries!);
        Assert.Equal(Correction with { Replacement = "Müsli", Aliases = ["mew slee"] }, saved);

        // Without any mishearing left it is a plain word.
        saved = Assert.Single((draft with { Aliases = [] }).Save([Correction], Correction).Entries!);
        Assert.Equal(Correction with { Phrase = "Muesli", Replacement = "" }, saved);
    }

    [Fact]
    public void EditingAShortcutKeepsItsMetadataAndSavesTextLiterally()
    {
        var draft = DictionaryEntryDraft.From(Signature) with { Replacement = "  $1\r\rLine two\r\n ", Aliases = ["bye"] };
        var saved = Assert.Single(draft.Save([Signature], Signature).Entries!);
        Assert.Equal(Signature with { Replacement = "  $1\n\nLine two\n ", Aliases = ["bye"] }, saved);
    }

    [Fact]
    public void NewEntriesGetTheirKindAndAnId()
    {
        var (entries, _) = new DictionaryEntryDraft { Kind = DictionaryEntryKind.Shortcut, Phrase = " my email ", Replacement = "a@example.com" }.Save([Correction], null);
        Assert.Equal(2, entries!.Count);
        Assert.Equal(Correction, entries[0]);
        Assert.Equal((DictionaryEntryKind.Shortcut, "my email", "a@example.com"), (entries[1].Kind, entries[1].Phrase, entries[1].Replacement));
        Assert.NotEmpty(entries[1].Id);
        Assert.NotEqual(Correction.Id, entries[1].Id);
    }

    [Theory]
    [InlineData(DictionaryEntryKind.Shortcut, " ", "x", "", "Enter the phrase")]
    [InlineData(DictionaryEntryKind.Vocabulary, "", "", "", "Enter the spelling")]
    [InlineData(DictionaryEntryKind.Shortcut, "my email", "", "", "Enter the text")]
    [InlineData(DictionaryEntryKind.Shortcut, "...", "x", "", "cannot be spoken")]
    [InlineData(DictionaryEntryKind.Vocabulary, "Kiwi", "", "?!", "cannot be spoken")]
    [InlineData(DictionaryEntryKind.Shortcut, "my email", "x", "My  Email", "listed twice")]
    [InlineData(DictionaryEntryKind.Shortcut, "my\nemail", "x", "", "one line")]
    // Clashes with what is already stored, by phrase and by alias, within a section and across both.
    [InlineData(DictionaryEntryKind.Shortcut, "My Signature", "x", "", "already a voice shortcut")]
    [InlineData(DictionaryEntryKind.Shortcut, "Sign off", "x", "", "already triggers")]
    [InlineData(DictionaryEntryKind.Shortcut, "my email", "x", "sign off", "already triggers")]
    [InlineData(DictionaryEntryKind.Shortcut, "MUSELI", "x", "", "already in Words")]
    [InlineData(DictionaryEntryKind.Vocabulary, "museli", "", "", "already in Words")]
    [InlineData(DictionaryEntryKind.Vocabulary, "Kiwi", "", "museli", "already in Words")]
    [InlineData(DictionaryEntryKind.Vocabulary, "Kiwi", "", "my signature", "already a voice shortcut")]
    public void InvalidOrClashingEntriesAreRefusedWithAReason(DictionaryEntryKind kind, string phrase, string text, string alias, string reason)
    {
        var draft = new DictionaryEntryDraft { Kind = kind, Phrase = phrase, Replacement = text, Aliases = [alias] };
        var (entries, error) = draft.Save([Correction, Signature], null);
        Assert.Null(entries);
        Assert.Contains(reason, error, StringComparison.Ordinal);
    }

    [Fact]
    public void AClashThatWasAlreadyStoredDoesNotBlockOtherEdits()
    {
        var twin = Signature with { Id = "twin", Replacement = "other" };
        var (entries, error) = (DictionaryEntryDraft.From(Signature) with { Replacement = "changed" }).Save([Signature, twin], Signature);
        Assert.Null(error);
        Assert.Equal(["changed", "other"], entries!.Select(entry => entry.Replacement));
    }

    [Fact]
    public void ARowChangedOrDeletedMeanwhileIsNotOverwritten()
    {
        var draft = DictionaryEntryDraft.From(Correction) with { Phrase = "Müsli" };
        Assert.Contains("changed while", draft.Save([Correction with { Replacement = "Newer" }], Correction).Error, StringComparison.Ordinal);
        Assert.Contains("changed while", draft.Save([], Correction).Error, StringComparison.Ordinal);
    }

    [Fact]
    public void MovingBetweenSectionsIsTheUsersChoiceAndKeepsEverythingElse()
    {
        var asShortcut = Assert.Single(DictionaryEntryDraft.Move([Correction], "old").Entries!);
        Assert.Equal(Correction with { Kind = DictionaryEntryKind.Shortcut }, asShortcut);
        Assert.Equal(Correction, Assert.Single(DictionaryEntryDraft.Move([asShortcut], "old").Entries!));

        // A plain word has no text to insert, and several lines are not a spelling.
        Assert.False(DictionaryEntryDraft.CanMove(Correction with { Replacement = "" }));
        Assert.False(DictionaryEntryDraft.CanMove(Signature));
        Assert.NotNull(DictionaryEntryDraft.Move([Signature], "sig").Error);
        Assert.NotNull(DictionaryEntryDraft.Move([Correction, Signature with { Aliases = ["museli"] }], "old").Error);
        Assert.NotNull(DictionaryEntryDraft.Move([], "old").Error);
    }
}
