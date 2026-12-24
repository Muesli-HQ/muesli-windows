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

    [Fact]
    public void AShortLanguageListIsOneLineAndALongOneOpens()
    {
        var english = Coverage("parakeet-v2-en-int8");
        Assert.Equal("Languages: English", english.Inline);
        Assert.Equal("", english.ListTitle);
        Assert.Equal("", english.DialectsTitle);

        var european = Coverage("parakeet-v3");
        Assert.Equal("", european.Inline);
        Assert.Equal("Languages (25)", european.ListTitle);
        Assert.Contains("Ukrainian", european.List);
    }

    [Fact]
    public void DialectsAreListedApartFromLanguages()
    {
        var qwen = Coverage("qwen3-asr-0.6b-int8");
        Assert.Equal("Dialects and accents (22)", qwen.DialectsTitle);
        Assert.Contains("Sichuan", qwen.Dialects);
        Assert.DoesNotContain("Sichuan", qwen.List);
    }

    [Theory]
    [InlineData(0, "No matching models on this PC.")]
    [InlineData(1, "1 matching model")]
    [InlineData(7, "7 matching models")]
    public void TheResultCountReadsAsASentence(int matches, string expected) =>
        Assert.Equal(expected, ModelLanguageSearch.CountLabel(matches));

    private static ModelLanguageCoverage Coverage(string id) => ModelLanguageCoverage.For(TranscriptionModelCatalog.GetRequired(id));
}
