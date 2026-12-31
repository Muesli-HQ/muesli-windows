using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

/// <summary>What the Models search may claim about each catalog model.</summary>
public sealed class ModelSearchTests
{
    private static TranscriptionModelDefinition Only(NativeAsrModelKind kind) => TranscriptionModelCatalog.Models.Single(model => model.Kind == kind);

    private static bool Finds(string query, string family, TranscriptionModelDefinition model) => new ModelSearch(query).Matches(family, model);

    [Theory]
    [InlineData("sensevoice")]
    [InlineData("SENSE voice")]
    [InlineData("Cantonese")]
    [InlineData("yue")]
    [InlineData("korean ja")]
    [InlineData("  sénsé  ")]
    public void SenseVoiceIsFoundByTheLanguagesItsArchiveNames(string query) =>
        Assert.True(Finds(query, "SenseVoice", Only(NativeAsrModelKind.SenseVoice)));

    [Theory]
    [InlineData("French")]
    [InlineData("sensevoice french")]
    [InlineData("fr")]
    public void SenseVoiceClaimsNoOtherLanguage(string query) =>
        Assert.False(Finds(query, "SenseVoice", Only(NativeAsrModelKind.SenseVoice)));

    [Fact]
    public void TheNamedSenseVoiceLanguagesAreTheOnesInItsCatalogEntry()
    {
        var model = Only(NativeAsrModelKind.SenseVoice);
        var catalog = System.Text.Json.JsonSerializer.Serialize(model).ToLowerInvariant();
        Assert.Contains("zh-en-ja-ko-yue", catalog);
        Assert.Equal(["zh", "en", "ja", "ko", "yue"], ModelSearch.KnownLanguages(model).Select(language => language.Code));
    }

    [Theory]
    [InlineData("parakeet-v3", "bg hr cs da nl en et fi fr de el hu it lv lt mt pl pt ro sk sl es sv ru uk")]
    [InlineData("qwen3-asr-0.6b-int8", "zh en yue ar de fr es pt id it ko ru th vi ja tr hi ms nl sv da fi pl cs fil fa el hu mk ro")]
    public void AnAutomaticModelHasExactlyTheLanguagesOfItsModelCard(string id, string codes)
    {
        var model = TranscriptionModelCatalog.GetRequired(id);
        var languages = ModelSearch.KnownLanguages(model);

        Assert.Equal(codes.Split(' ').Order(), languages.Select(language => language.Code).Order());
        // The catalog states the same number: "25 European languages", "30 languages plus Chinese dialects".
        Assert.StartsWith($"{languages.Count} ", model.Languages);
        // Names agree with codes; the runtime's cultures are an independent list. "Filipino" is all of "fil".
        Assert.All(languages, language => Assert.Equal(
            System.Globalization.CultureInfo.GetCultureInfo(language.Code).EnglishName.Split(' ')[0], language.Label));

        // Search coverage is not a choice: Automatic stays the only one, and a saved language is still ignored.
        Assert.Equal([ModelLanguageSupport.AutomaticCode], ModelLanguageSupport.OptionsFor(model).Select(option => option.Code));
        Assert.False(ModelLanguageSupport.IsSelectable(model));
        Assert.Equal(ModelLanguageSupport.AutomaticCode, ModelLanguageSupport.Normalize(model, "ru"));
    }

    [Theory]
    [InlineData("Ukrainian", "uk", true, false)]
    [InlineData("Russian", "ru", true, true)]
    [InlineData("Hindi", "hi", false, true)]
    [InlineData("Bulgarian", "bg", true, false)]
    [InlineData("Turkish", "tr", false, true)]
    [InlineData("Persian", "fa", false, true)]
    [InlineData("Kazakh", "kk", false, false)]
    [InlineData("Klingon", "tlh", false, false)]
    public void ALanguageFindsOnlyTheAutomaticModelsThatHaveIt(string name, string code, bool parakeet, bool qwen)
    {
        foreach (var query in new[] { name, name.ToUpperInvariant(), code, code.ToUpperInvariant() })
        {
            Assert.Equal(parakeet, Finds(query, "Parakeet Family", TranscriptionModelCatalog.GetRequired("parakeet-v3")));
            Assert.Equal(qwen, Finds(query, "Qwen3-ASR", TranscriptionModelCatalog.GetRequired("qwen3-asr-0.6b-int8")));
        }
    }

    [Theory]
    [InlineData("parakeet-unified-en-int8", "Parakeet Family")]
    [InlineData("parakeet-v2-en-int8", "Parakeet Family")]
    [InlineData("whisper-small-en", "Whisper")]
    public void AnEnglishOnlyModelIsFoundByNoOtherLanguage(string id, string family)
    {
        var model = TranscriptionModelCatalog.GetRequired(id);
        Assert.Equal([new ModelLanguageOption("en", "English")], ModelSearch.KnownLanguages(model));
        Assert.True(Finds("en", family, model));
        Assert.True(Finds("English", family, model));
        foreach (var query in new[] { "Ukrainian", "uk", "Russian", "ru", "Hindi", "hi", "fa", "tr", "automatic", "European", $"{family} Russian" })
            Assert.False(Finds(query, family, model), query);
    }

    [Fact]
    public void EveryLanguageFindsExactlyTheModelsThatHaveIt()
    {
        var models = TranscriptionModelCatalog.Models;
        foreach (var language in models.SelectMany(ModelSearch.KnownLanguages).Distinct())
        foreach (var model in models)
        {
            // With the card's own title, so "fa" would show up if it still matched "Parakeet Family".
            var family = Muesli.Windows.WinUI.ViewModels.ModelFamilyCatalog.Describe(
                Muesli.Windows.WinUI.ViewModels.ModelFamilyCatalog.KeyFor(model), model).Label;
            var known = ModelSearch.KnownLanguages(model);
            Assert.NotEmpty(known);
            Assert.True(known.Any(item => item.Code == language.Code || item.Code.StartsWith(language.Code + "-", StringComparison.Ordinal)) ==
                        Finds(language.Code, family, model), $"{language.Code}: {model.Id}");
            Assert.True(known.Any(item => item.Label.StartsWith(language.Label, StringComparison.Ordinal)) ==
                        Finds(language.Label, family, model), $"{language.Label}: {model.Id}");
        }
    }

    [Fact]
    public void AShortCodeIsNotTheStartOfAnUnrelatedWord()
    {
        Assert.False(Finds("fa", "Parakeet Family", TranscriptionModelCatalog.GetRequired("parakeet-v3")));
        Assert.False(Finds("tr", "Cohere Transcribe", TranscriptionModelCatalog.GetRequired(TranscriptionModelCatalog.RecommendedModelId)));
        Assert.False(Finds("tr", "TinyASR", TranscriptionModelCatalog.GetRequired("tinyasr-zh-hant")));
        // Typing on still finds the word.
        Assert.True(Finds("fam", "Parakeet Family", TranscriptionModelCatalog.GetRequired("parakeet-v3")));
        Assert.True(Finds("tra", "Cohere Transcribe", TranscriptionModelCatalog.GetRequired(TranscriptionModelCatalog.RecommendedModelId)));

        var english = TranscriptionModelCatalog.GetRequired("tinyasr-en");
        Assert.True(Finds("en", "TinyASR", english));
        // "de" is not the inside of a word such as "model".
        Assert.False(Finds("de", "TinyASR", english));
        Assert.True(Finds("de", "TinyASR", TranscriptionModelCatalog.GetRequired("tinyasr-de")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("--")]
    public void ASearchWithoutWordsShowsEverything(string? query)
    {
        var search = new ModelSearch(query);
        Assert.True(search.IsEmpty);
        Assert.All(TranscriptionModelCatalog.Models, model => Assert.True(search.Matches("", model)));
    }

    [Fact]
    public void HalfAnEmojiDoesNotStopTheSearch() => Assert.False(Finds("whisper\ud83d", "", TranscriptionModelCatalog.GetRequired("tinyasr-en")));
}
