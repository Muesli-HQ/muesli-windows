using System.Globalization;
using System.Text;

namespace Muesli.Windows.Services;

public sealed record ModelSearchResult(TranscriptionModelDefinition Model, IReadOnlyList<string> MatchingLanguages);

public static class ModelInputLanguages
{
    private static readonly IReadOnlyList<ModelLanguageOption> ParakeetMultilingual = Named(
        "bg", "hr", "cs", "da", "nl", "en", "et", "fi", "fr", "de", "el", "hu", "it", "lv", "lt", "mt", "pl", "pt", "ro", "sk", "sl", "es", "sv", "ru", "uk");

    private static readonly IReadOnlyList<ModelLanguageOption> SenseVoice =
        [new("zh", "Chinese (Mandarin)"), new("yue", "Cantonese"), .. Named("en", "ja", "ko")];

    private static readonly IReadOnlyList<ModelLanguageOption> Qwen =
    [
        new("zh", "Chinese (Mandarin)"), new("yue", "Cantonese"),
        .. Named("en", "ar", "de", "fr", "es", "pt", "id", "it", "ko", "ru", "th", "vi", "ja", "tr", "hi", "ms", "nl", "sv", "da", "fi", "pl", "cs", "fil", "fa", "el", "hu", "mk", "ro")
    ];

    private static readonly IReadOnlyList<string> QwenDialects =
    [
        "Anhui", "Dongbei", "Fujian", "Gansu", "Guizhou", "Hebei", "Henan", "Hubei", "Hunan", "Jiangxi", "Ningxia", "Shandong", "Shaanxi",
        "Shanxi", "Sichuan", "Tianjin", "Yunnan", "Zhejiang", "Cantonese (Hong Kong)", "Cantonese (Guangdong)", "Wu", "Minnan"
    ];

    public static IReadOnlyList<ModelLanguageOption> For(TranscriptionModelDefinition model) => model.Kind switch
    {
        _ when model.Language.Equals("en", StringComparison.OrdinalIgnoreCase) && !ModelLanguageSupport.IsSelectable(model) => Named("en"),
        NativeAsrModelKind.Parakeet or NativeAsrModelKind.ParakeetTransducer => ParakeetMultilingual,
        NativeAsrModelKind.SenseVoice => SenseVoice,
        NativeAsrModelKind.Qwen3Asr => Qwen,
        _ => ModelLanguageSupport.OptionsFor(model).Where(option => option.Code != ModelLanguageSupport.AutomaticCode).ToList()
    };

    public static IReadOnlyList<string> DialectsFor(TranscriptionModelDefinition model) =>
        model.Kind == NativeAsrModelKind.Qwen3Asr ? QwenDialects : [];

    private static IReadOnlyList<ModelLanguageOption> Named(params string[] codes) =>
        codes.Select(code => new ModelLanguageOption(code, CultureInfo.GetCultureInfo(code).EnglishName)).ToList();
}

public sealed record ModelLanguageCoverage(string Inline, string ListTitle, string List, string DialectsTitle, string Dialects)
{
    private const int LongestInlineList = 5;

    public static ModelLanguageCoverage For(TranscriptionModelDefinition model)
    {
        var languages = ModelInputLanguages.For(model).Select(language => language.Label).ToList();
        var dialects = ModelInputLanguages.DialectsFor(model);
        var names = string.Join(", ", languages);
        var fitsOneLine = languages.Count <= LongestInlineList;
        return new ModelLanguageCoverage(
            fitsOneLine ? $"Languages: {names}" : "",
            fitsOneLine ? "" : $"Languages ({languages.Count})",
            fitsOneLine ? "" : names,
            dialects.Count == 0 ? "" : $"Dialects and accents ({dialects.Count})",
            string.Join(", ", dialects));
    }
}

public sealed class ModelLanguageSearch
{
    private static readonly HashSet<string> LanguageCodes = CultureInfo.GetCultures(CultureTypes.NeutralCultures)
        .SelectMany(culture => new[] { culture.TwoLetterISOLanguageName, culture.ThreeLetterISOLanguageName })
        .Select(Fold)
        .ToHashSet(StringComparer.Ordinal);

    private readonly IReadOnlyList<Entry> _entries;

    public ModelLanguageSearch(IEnumerable<TranscriptionModelDefinition> models) =>
        _entries = models.Select(model => new Entry(
            model,
            Fold(model.DisplayName),
            ModelInputLanguages.For(model).Select(Describe).ToList(),
            ModelInputLanguages.DialectsFor(model).Select(dialect => (dialect, Fold(dialect))).ToList())).ToList();

    public static string CountLabel(int matches) => matches switch
    {
        0 => "No matching models on this PC.",
        1 => "1 matching model",
        _ => $"{matches} matching models"
    };

    public IReadOnlyList<ModelSearchResult> Search(string? text)
    {
        var query = Fold(text?.Trim() ?? "");
        if (query.Length == 0) return _entries.Select(entry => new ModelSearchResult(entry.Model, [])).ToList();
        var isCode = LanguageCodes.Contains(query);
        return _entries.Select(entry => Match(entry, query, isCode)).OfType<ModelSearchResult>().ToList();
    }

    private static ModelSearchResult? Match(Entry entry, string query, bool isCode)
    {
        var languages = entry.Languages
            .Where(language => language.Code == query || !isCode && language.Names.Any(name => name.Contains(query, StringComparison.Ordinal)))
            .Select(language => language.Label);
        var dialects = entry.Dialects
            .Where(dialect => isCode ? dialect.Folded == query : dialect.Folded.Contains(query, StringComparison.Ordinal))
            .Select(dialect => dialect.Label);
        var matches = languages.Concat(dialects).ToList();
        var nameMatches = isCode ? Words(entry.Name).Contains(query) : entry.Name.Contains(query, StringComparison.Ordinal);
        return matches.Count > 0 || nameMatches ? new ModelSearchResult(entry.Model, matches) : null;
    }

    private static Language Describe(ModelLanguageOption option)
    {
        var names = new List<string> { option.Label };
        try
        {
            var culture = CultureInfo.GetCultureInfo(option.Code);
            names.AddRange([culture.EnglishName, culture.NativeName, culture.DisplayName]);
        }
        catch (CultureNotFoundException)
        {
        }

        if (option.Code == "zh") names.Add("Mandarin");
        return new Language(option.Label, Fold(option.Code), names.Select(Fold).Distinct().ToList());
    }

    private static IEnumerable<string> Words(string name) =>
        new string(name.Select(character => char.IsLetterOrDigit(character) ? character : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static string Fold(string value)
    {
        var folded = new StringBuilder(value.Length);
        foreach (var character in value.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark) folded.Append(char.ToLowerInvariant(character));
        }

        return folded.ToString();
    }

    private sealed record Language(string Label, string Code, IReadOnlyList<string> Names);

    private sealed record Entry(
        TranscriptionModelDefinition Model,
        string Name,
        IReadOnlyList<Language> Languages,
        IReadOnlyList<(string Label, string Folded)> Dialects);
}
