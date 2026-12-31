using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class DictionaryReviewTests
{
    [Fact]
    public void ConfirmationUsesOnlyTheReviewedDefinitionsAndLibrary()
    {
        var path = Path.GetTempFileName();
        try
        {
            var exchange = new DictionaryExchangeService();
            var known = new DictionaryEntryRecord { Id = "word", Phrase = "Muesli", Aliases = ["meus lee"] };
            var entry = new DictionaryEntryRecord
            {
                Id = "shortcut", Kind = DictionaryEntryKind.Shortcut, Phrase = "sign off", Replacement = "Thank you"
            };
            exchange.Export(path, [entry]);
            var reviewed = exchange.PreviewImport(path, [known]);
            exchange.Export(path, [entry with { Replacement = "Unreviewed" }]);

            var merged = DictionaryExchangeService.MergeReviewed([known], [known with { Aliases = ["meus lee"] }], reviewed);
            Assert.NotNull(merged);
            Assert.Equal("Thank you", merged.Single(item => item.Kind == DictionaryEntryKind.Shortcut).Replacement);
            Assert.Null(DictionaryExchangeService.MergeReviewed([known], [known with { Aliases = ["new alias"] }], reviewed));
            Assert.Null(DictionaryExchangeService.MergeReviewed([known], [known, entry], reviewed));
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".bak");
        }
    }
}
