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
