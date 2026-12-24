using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class ModelLanguageSearchTests
{
    private static readonly ModelLanguageSearch Search = new(TranscriptionModelCatalog.Models);

    private static IReadOnlyList<string> Ids(string query) => Search.Search(query).Select(result => result.Model.Id).ToList();

    [Fact]
    public void AnEmptySearchShowsEveryModel() => Assert.Equal(TranscriptionModelCatalog.Models.Count, Search.Search("  ").Count);

    [Theory]
    [InlineData("Tamil")]
    [InlineData("tamil")]
    [InlineData("ta")]
    [InlineData("தமிழ்")]
    public void ALanguageIsFoundByNameCodeOrItsOwnName(string query)
    {
        var ids = Ids(query);
        Assert.Contains("bodhan-core-int8", ids);
        Assert.Contains("whisper-small-multilingual", ids);
        Assert.DoesNotContain("parakeet-v3", ids);
        Assert.DoesNotContain("whisper-small-en", ids);
    }

    [Fact]
    public void AccentsAreOptional() => Assert.Equal(Ids("français"), Ids("francais"));

    [Fact]
    public void ResultsNameTheMatchingLanguages() =>
        Assert.Equal(["Ukrainian"], Search.Search("ukrain").Single(result => result.Model.Id == "parakeet-v3").MatchingLanguages);

    [Fact]
    public void ALanguageCodeDoesNotMatchInsideOtherWords()
    {
        Assert.DoesNotContain("parakeet-v3", Ids("ar"));
        Assert.Contains("cohere-nano-int8", Ids("ar"));
    }

    [Fact]
    public void ModelsAreFoundByNameAndDialect()
    {
        Assert.Contains("parakeet-v3", Ids("parakeet"));
        Assert.Equal(["qwen3-asr-0.6b-int8"], Ids("Sichuan"));
        Assert.Empty(Ids("klingon"));
    }

    [Fact]
    public void EveryModelNamesAtLeastOneSpokenLanguage() =>
        Assert.All(TranscriptionModelCatalog.Models, model => Assert.NotEmpty(ModelInputLanguages.For(model)));
}
