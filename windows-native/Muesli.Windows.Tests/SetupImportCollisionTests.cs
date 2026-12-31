using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class SetupImportCollisionTests
{
    private static DictionaryEntryRecord Shortcut(string phrase, params string[] aliases) => new()
    {
        Id = Guid.NewGuid().ToString("N"), Kind = DictionaryEntryKind.Shortcut,
        Phrase = phrase, Aliases = aliases, Replacement = "Best wishes"
    };

    [Fact]
    public void DictionaryClaimsAreRespectedInPreviewAndApply()
    {
        DictionaryEntryRecord[] original = [
            Shortcut("my signature", "Alex’s sign off"),
            new() { Id = "word", Phrase = "Muesli" },
            new() { Id = "correction", Phrase = "ocean side", Replacement = "Oceanside" }
        ];
        DictionaryEntryRecord[] incoming = [
            Shortcut("  ALEX'S   SIGN OFF "),
            Shortcut("new phrase", "my signature"),
            Shortcut("muesli"),
            Shortcut("Ocean Side"),
            new() { Id = "incoming", Phrase = "my signature" }
        ];

        var preview = SetupImportPlan.Review(original, [("Other", incoming)])[0];
        Assert.All(preview, item =>
        {
            Assert.False(item.SelectedByDefault);
            Assert.Equal(SetupImportStatus.SpokenConflict, item.Status);
        });
        var merged = SetupImportPlan.Merge(original, incoming);
        Assert.Equal(incoming.Length, merged.Skipped);
        Assert.Equal(original, merged.Entries);
    }

    [Fact]
    public void AnExistingShortcutCanGainAliasesWithoutLosingItsIdOrOtherTriggers()
    {
        var current = Shortcut("my signature", "sign off", "end email");
        var added = Shortcut("my signature", "SIGN OFF", "close email");
        var item = SetupImportPlan.Review([current], [("Export", [added])])[0][0];
        Assert.True(item.SelectedByDefault);
        var merged = SetupImportPlan.Merge([current], [item.Entry]);
        Assert.Equal((0, 1, 0), (merged.Added, merged.Updated, merged.Skipped));
        var result = Assert.Single(merged.Entries);
        Assert.Equal(current.Id, result.Id);
        Assert.Equal(current.Replacement, result.Replacement);
        Assert.Equal(new[] { "sign off", "end email", "close email" }, result.Aliases);
        var again = SetupImportPlan.Review(merged.Entries, [("Export", [added])])[0][0];
        Assert.Equal(SetupImportStatus.AlreadyInMuesli, again.Status);
        Assert.Equal(1, SetupImportPlan.Merge(merged.Entries, [added]).Skipped);
    }

    [Fact]
    public void AnAliasInTheFirstSourcePreventsASecondDefault()
    {
        var first = Shortcut("my signature", "sign off");
        var second = new DictionaryEntryRecord { Id = "word", Phrase = "Sign Off" };
        var preview = SetupImportPlan.Review([], [("Flow", [first]), ("JSON", [second])]);
        Assert.True(preview[0][0].SelectedByDefault);
        Assert.False(preview[1][0].SelectedByDefault);
        Assert.Equal(SetupImportStatus.ConflictsWithSource, preview[1][0].Status);
    }
}
