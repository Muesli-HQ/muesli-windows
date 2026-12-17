using System.Globalization;

namespace Muesli.Windows.Services;

public static class ModelLanguageSearch
{
    private const string Parakeet = "bg hr cs da nl en et fi fr de el hu it lv lt mt pl pt ro sk sl es sv ru uk";
    private const string Qwen = "zh en yue ar de fr es pt id it ko ru th vi ja tr hi ms nl sv da fi pl cs fil fa el hu mk ro";
    private const string Whisper =
        "af sq am ar hy as az ba eu be bn bs br bg my ca zh hr cs da nl en et fo fi fr gl ka de el gu ht ha haw " +
        "he hi hu is id it ja jw kn kk km ko lo la lv ln lt lb mk mg ms ml mt mi mr mn ne no nn oc ps fa pl pt " +
        "pa ro ru sa sr sn sd si sk sl so es su sw sv tl tg ta tt te th bo tr tk uk ur uz vi cy yi yo";

    private static readonly string[] QwenDialects =
    [
        "Anhui", "Dongbei", "Fujian", "Gansu", "Guizhou", "Hebei", "Henan", "Hubei", "Hunan",
        "Jiangxi", "Ningxia", "Shandong", "Shaanxi", "Shanxi", "Sichuan", "Tianjin", "Yunnan",
        "Zhejiang", "Cantonese (Hong Kong)", "Cantonese (Guangdong)", "Wu", "Minnan"
    ];

    private static readonly Dictionary<string, string[]> Coverage = TranscriptionModelCatalog.Models
        .ToDictionary(model => model.Id, model => model.Kind switch
        {
            NativeAsrModelKind.Parakeet => Parakeet.Split(' '),
            NativeAsrModelKind.SenseVoice => ["zh", "yue", "en", "ja", "ko"],
            NativeAsrModelKind.Qwen3Asr => Qwen.Split(' '),
            NativeAsrModelKind.Whisper when model.Language != "en" =>
                (model.Id == "whisper-large-turbo-multilingual" ? Whisper + " yue" : Whisper).Split(' '),
            _ => ModelLanguageSupport.OptionsFor(model)
                .Where(option => option.Code != ModelLanguageSupport.AutomaticCode)
                .Select(option => option.Code).ToArray()
        });

    private static readonly Dictionary<string, CultureInfo> Languages = Coverage.Values
        .SelectMany(codes => codes).Distinct()
        .ToDictionary(code => code, code => CultureInfo.GetCultureInfo(code == "jw" ? "jv" : code),
            StringComparer.OrdinalIgnoreCase);

    public static bool Matches(TranscriptionModelDefinition model, string query)
    {
        query = query.Trim();
        if (query.Length == 0) return true;
        var codes = Coverage[model.Id];
        if (Languages.ContainsKey(query))
            return codes.Contains(query, StringComparer.OrdinalIgnoreCase) ||
                model.DisplayName.Split(' ', '-').Contains(query, StringComparer.OrdinalIgnoreCase);

        bool Contains(string name) => CultureInfo.CurrentCulture.CompareInfo.IndexOf(
            name, query, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

        if (Contains(model.DisplayName) || Contains(model.Id)) return true;
        if (model.Kind == NativeAsrModelKind.Qwen3Asr && QwenDialects.Any(Contains)) return true;
        foreach (var code in codes)
        {
            var language = Languages[code];
            if (Contains(language.EnglishName) || Contains(language.NativeName) || Contains(language.DisplayName) ||
                (code == "zh" && Contains("Mandarin")) || (code == "yue" && Contains("Cantonese")))
                return true;
        }
        return false;
    }
}
