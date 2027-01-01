using System.Globalization;
using System.Text;

namespace Muesli.Windows.Services;

/// <summary>
/// The Models page's local search over families, models and languages. It only compares text: it never reads or
/// changes the selected model, a language choice or a download.
/// </summary>
public sealed class ModelSearch
{
    /// <summary>
    /// What the models without a language choice detect by themselves, by model id. It is for search only: their
    /// picker keeps its single Automatic choice (<see cref="ModelLanguageSupport.OptionsFor"/>).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<ModelLanguageOption>> DetectedLanguages =
        new Dictionary<string, IReadOnlyList<ModelLanguageOption>>(StringComparer.OrdinalIgnoreCase)
        {
            // The 25 languages of https://huggingface.co/nvidia/parakeet-tdt-0.6b-v3
            [TranscriptionModelCatalog.DefaultModelId] =
            [
                new("bg", "Bulgarian"), new("hr", "Croatian"), new("cs", "Czech"), new("da", "Danish"), new("nl", "Dutch"),
                new("en", "English"), new("et", "Estonian"), new("fi", "Finnish"), new("fr", "French"), new("de", "German"),
                new("el", "Greek"), new("hu", "Hungarian"), new("it", "Italian"), new("lv", "Latvian"), new("lt", "Lithuanian"),
                new("mt", "Maltese"), new("pl", "Polish"), new("pt", "Portuguese"), new("ro", "Romanian"), new("sk", "Slovak"),
                new("sl", "Slovenian"), new("es", "Spanish"), new("sv", "Swedish"), new("ru", "Russian"), new("uk", "Ukrainian")
            ],
            // The 30 languages of https://huggingface.co/Qwen/Qwen3-ASR-0.6B
            ["qwen3-asr-0.6b-int8"] =
            [
                new("zh", "Chinese"), new("en", "English"), new("yue", "Cantonese"), new("ar", "Arabic"), new("de", "German"),
                new("fr", "French"), new("es", "Spanish"), new("pt", "Portuguese"), new("id", "Indonesian"), new("it", "Italian"),
                new("ko", "Korean"), new("ru", "Russian"), new("th", "Thai"), new("vi", "Vietnamese"), new("ja", "Japanese"),
                new("tr", "Turkish"), new("hi", "Hindi"), new("ms", "Malay"), new("nl", "Dutch"), new("sv", "Swedish"),
                new("da", "Danish"), new("fi", "Finnish"), new("pl", "Polish"), new("cs", "Czech"), new("fil", "Filipino"),
                new("fa", "Persian"), new("el", "Greek"), new("hu", "Hungarian"), new("mk", "Macedonian"), new("ro", "Romanian")
            ],
            // Named in the catalog, with the codes in the archive's name.
            ["sensevoice-small-int8"] =
            [
                new("zh", "Chinese"), new("en", "English"), new("ja", "Japanese"), new("ko", "Korean"), new("yue", "Cantonese")
            ]
        };

    /// <summary>Every language code in the catalog. "zh-hans" is "zh" and "hans".</summary>
    private static readonly IReadOnlySet<string> AllCodes =
        TranscriptionModelCatalog.Models.SelectMany(KnownLanguages).SelectMany(language => Words(language.Code)).ToHashSet(StringComparer.Ordinal);

    private readonly string _compact;
    private readonly IReadOnlyList<string> _terms;

    public ModelSearch(string? query)
    {
        _terms = Split(query).Select(Fold).ToList();
        _compact = string.Concat(_terms);
    }

    public bool IsEmpty => _terms.Count == 0;

    /// <summary>
    /// The languages a model is known to transcribe, by name. For a model with a language picker these are the
    /// picker's own choices.
    /// </summary>
    public static IReadOnlyList<ModelLanguageOption> KnownLanguages(TranscriptionModelDefinition model)
    {
        if (DetectedLanguages.TryGetValue(model.Id, out var detected)) return detected;
        // "Default English" is a picker label, not a language name.
        if (string.Equals(model.Language, "en", StringComparison.OrdinalIgnoreCase) && !ModelLanguageSupport.IsSelectable(model)) return [new("en", "English")];
        return ModelLanguageSupport.OptionsFor(model).Where(option => option.Code != ModelLanguageSupport.AutomaticCode).ToList();
    }

    /// <summary>
    /// True when every word of the search matches the family, the model or one of its languages. A word matches the
    /// start of a word. A language code matches only that language, so "tr" is Turkish and not "Transcribe", and
    /// "fa" is Persian and not "Family".
    /// </summary>
    public bool Matches(string familyLabel, TranscriptionModelDefinition model)
    {
        if (IsEmpty) return true;
        // "tinyasr" and "tiny asr", or "parakeetv3", are the same name.
        if (_compact.Length >= 4 && (Compact(familyLabel).Contains(_compact, StringComparison.Ordinal) || Compact(model.DisplayName).Contains(_compact, StringComparison.Ordinal)))
            return true;

        var languages = KnownLanguages(model);
        var words = Words(familyLabel).Concat(Words(model.DisplayName)).Concat(languages.SelectMany(language => Words(language.Label))).Concat(Coverage(model)).ToList();
        var codes = languages.SelectMany(language => Words(language.Code)).ToHashSet(StringComparer.Ordinal);
        return _terms.All(term => AllCodes.Contains(term) ? codes.Contains(term) : words.Any(word => word.StartsWith(term, StringComparison.Ordinal)));
    }

    /// <summary>The words the catalog uses for a model that detects the language.</summary>
    private static IEnumerable<string> Coverage(TranscriptionModelDefinition model)
    {
        if (ModelLanguageSupport.OptionsFor(model).All(option => option.Code != ModelLanguageSupport.AutomaticCode)) return [];
        var words = new List<string> { "automatic", "multilingual" };
        // "25 European languages" on the Parakeet v3 card.
        words.AddRange(Words(model.Languages).Where(word => word == "european"));
        return words;
    }

    /// <summary>Lower-case words without accents. "SenseVoice" is also "sense" and "voice".</summary>
    private static List<string> Words(string? text)
    {
        var words = new List<string>();
        foreach (var part in Split(text))
        {
            words.Add(Fold(part));
            var start = 0;
            for (var index = 1; index < part.Length; index++)
            {
                if (!char.IsUpper(part[index]) || !char.IsLower(part[index - 1])) continue;
                words.Add(Fold(part[start..index]));
                start = index;
            }
            if (start > 0) words.Add(Fold(part[start..]));
        }
        return words;
    }

    private static string Compact(string text) => string.Concat(Split(text).Select(Fold));

    private static IEnumerable<string> Split(string? text)
    {
        var word = new StringBuilder();
        foreach (var character in Decompose(text ?? ""))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(character))
            {
                word.Append(character);
                continue;
            }
            if (word.Length == 0) continue;
            yield return word.ToString();
            word.Clear();
        }
        if (word.Length > 0) yield return word.ToString();
    }

    /// <summary>Separates accents from their letters. Half of a surrogate pair cannot be normalized, so that text is used as it is.</summary>
    private static string Decompose(string text)
    {
        try { return text.Normalize(NormalizationForm.FormD); }
        catch (ArgumentException) { return text; }
    }

    private static string Fold(string word) => word.ToLowerInvariant();
}
