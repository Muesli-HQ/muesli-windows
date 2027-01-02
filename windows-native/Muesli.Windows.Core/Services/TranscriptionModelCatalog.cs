using System.IO;

namespace Muesli.Windows.Services;

public enum NativeAsrModelKind
{
    Parakeet,
    ParakeetTransducer,
    Whisper,
    SenseVoice,
    Qwen3Asr,
    CohereTranscribe,
    CohereTranscribe2,
    TinyAsr
}

/// <summary>
/// The quality contract is deliberately separate from the engine's advertised
/// language metadata. A model may be runnable and have a valid pinned archive
/// without being qualified for release claims on Windows.
/// </summary>
public static class TranscriptionQualificationContract
{
    public const string InventoryStatus = "inventory-not-qualified";
    public const string RequiredProvider = "cpu";
    public const double MaxWordErrorRate = 0.15;
    public const double MaxCharacterErrorRate = 0.08;
    public const double MaxRealtimeFactor = 0.20;
    public const string RequiredEvidenceSummary =
        "Requires human-reviewed speech references for each advertised language claim, CPU real-audio inference, WER ≤0.15, CER ≤0.08, RTF ≤0.20, deterministic output, and model reuse.";

    public static IReadOnlyList<string> RequiredCorpusCategories { get; } =
    [
        "short-command",
        "paragraph",
        "dictionary",
        "numbers-punctuation",
        "accent",
        "silence",
        "background-noise"
    ];
}

public sealed record TranscriptionModelDefinition(
    string Id,
    string DisplayName,
    string Summary,
    string Languages,
    string SizeLabel,
    NativeAsrModelKind Kind,
    string DirectoryName,
    string ArchiveUrl,
    string ArchiveSha256,
    IReadOnlyDictionary<string, string> RequiredFileSha256,
    string Language = "auto",
    string QualificationStatus = TranscriptionQualificationContract.InventoryStatus,
    string QualificationPrerequisites = TranscriptionQualificationContract.RequiredEvidenceSummary,
    // Immutable per-file source (Hugging Face resolve/<commit>). When set, setup downloads the
    // pinned files directly instead of the mutable release archive. ArchiveSha256 stays as the
    // cache identity so existing verified installs are not re-downloaded.
    string? PinnedFileBaseUrl = null)
{
    public IReadOnlyList<string> RequiredFiles => RequiredFileSha256.Keys.ToArray();
    public string PickerLabel => $"{DisplayName} · {SizeLabel}";
    public bool IsQualificationComplete =>
        string.Equals(QualificationStatus, "qualified", StringComparison.OrdinalIgnoreCase);
    public string ModelPath => Kind == NativeAsrModelKind.Parakeet
        ? NativeParakeetClient.ModelPath
        : Path.Combine(TranscriptionModelCatalog.ModelCacheDirectory, DirectoryName);
    /// <summary>Where a paused or unfinished download keeps its bytes: ".{model folder}.resume" beside the model.</summary>
    public string ResumePath => Path.Combine(Path.GetDirectoryName(ModelPath)!, $".{Path.GetFileName(ModelPath)}.resume");
    /// <summary>
    /// Nano's ONNX and GGUF files share one model ID. A session uses one of them, but the size on disk and
    /// a deletion cover both, including on a processor that only runs ONNX.
    /// </summary>
    public bool HasTwoFormats =>
        Id == TranscriptionModelCatalog.RecommendedModelId && Kind == NativeAsrModelKind.CohereTranscribe2;
    public bool IsCached => RequiredFiles.All(relativePath => File.Exists(Path.Combine(ModelPath, relativePath)));
    public override string ToString() => PickerLabel;
}

public static class TranscriptionModelCatalog
{
    /// <summary>
    /// Stands in for a saved model id that is missing or no longer exists. New installs start on
    /// <see cref="RecommendedModelId"/> instead; changing this would move existing users.
    /// </summary>
    public const string DefaultModelId = "parakeet-v3";

    /// <summary>The model offered first in setup and selected on a new install.</summary>
    public const string RecommendedModelId = "cohere-transcribe-2-nano-q4";

    /// <summary>The TinyASR language offered until the user chooses another one.</summary>
    public const string TinyAsrDefaultModelId = "tinyasr-en";

    /// <summary>The one TinyASR model that holds more than one language.</summary>
    public const string TinyAsrRussianUkrainianModelId = "tinyasr-en-ru-uk";

    private const string TinyAsrSummary =
        "Compact on-device transcription with timestamps. Choose the language you speak; it is not detected automatically.";

    public static string ModelCacheDirectory =>
        Environment.GetEnvironmentVariable("MUESLI_NATIVE_ASR_CACHE") ??
        Path.Combine(MuesliPathService.UserProfileDirectory, ".cache", "muesli", "native-asr");

    public static IReadOnlyList<TranscriptionModelDefinition> Models { get; private set; } =
    [
        new(
            DefaultModelId,
            "Parakeet v3",
            "Fast multilingual transcription in 25 European languages, with token timestamps.",
            "25 European languages · automatic",
            "~600 MB",
            NativeAsrModelKind.Parakeet,
            "sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8",
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8.tar.bz2",
            NativeParakeetClient.ModelArchiveSha256,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["encoder.int8.onnx"] = "ACFC2B4456377E15D04F0243AF540B7FE7C992F8D898D751CF134C3A55FD2247",
                ["decoder.int8.onnx"] = "179E50C43D1A9DE79C8A24149A2F9BAC6EB5981823F2A2ED88D655B24248DB4E",
                ["joiner.int8.onnx"] = "3164C13FC2821009440D20FCB5FDC78BFF28B4DB2F8D0F0B329101719C0948B3",
                ["tokens.txt"] = "D58544679EA4BC6AC563D1F545EB7D474BD6CFA467F0A6E2C1DC1C7D37E3C35D"
            },
            PinnedFileBaseUrl: NativeParakeetClient.PinnedFileBaseUrl),
        new(
            "parakeet-unified-en-int8",
            "Parakeet Unified English INT8",
            "Newest Parakeet architecture for accurate English dictation.",
            "English",
            "478 MB download · ~633 MB installed",
            NativeAsrModelKind.ParakeetTransducer,
            "sherpa-onnx-nemo-parakeet-unified-en-0.6b-int8-non-streaming",
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet-unified-en-0.6b-int8-non-streaming.tar.bz2",
            "99F63605B3A85A54C250C0869670A687B7D6598A47BF2421515E1F839A76E150",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["encoder.int8.onnx"] = "6716910B7A0833997FEC7A410494C995D70124001A0E9B66D6370D6ACED577E0",
                ["decoder.int8.onnx"] = "A5E223392C90E75F8144CDB5EB95AF7625DB389E39EDEF2BD1A9C872B3298FE6",
                ["joiner.int8.onnx"] = "869F43F7D24595C55581AD3BF249A935FB8A71389FBDAA7504B9F46F93140F8A",
                ["tokens.txt"] = "DC0B4584AB2E4DDBF888425C076C61B736E7356A015250DB7D307E6F1A8188FF"
            },
            "en"),
        new(
            "parakeet-v2-en-int8",
            "Parakeet v2 English INT8",
            "Older, dependable English-only Parakeet option retained by the current macOS catalog.",
            "English",
            "460 MB download · ~631 MB installed",
            NativeAsrModelKind.ParakeetTransducer,
            "sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8",
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8.tar.bz2",
            "157C157BC51155E03E37D2466522A3A737DD9C72BB25F36EB18912964161E1AD",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["encoder.int8.onnx"] = "A32B12D17BBBC309D0686FBBCC2987B5E9B8333A7DA83FA6B089F0A2ACD651AB",
                ["decoder.int8.onnx"] = "B6BB64963457237B900E496EE9994B59294526439FBCC1FECF705B31A15C6B4E",
                ["joiner.int8.onnx"] = "7946164367946E7F9F29A122407C3252B680DBAE9A51343EB2488D057C3C43D2",
                ["tokens.txt"] = "EC182B70DD42113AFF6C5372C75CAC58C952443EB22322F57BBD7F53977D497D"
            },
            "en",
            // sherpa-onnx re-exported this release archive on 2026-11-07; this revision still holds
            // exactly the pinned files.
            PinnedFileBaseUrl: "https://huggingface.co/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8/resolve/1ab9323565ddb038682214b292f588070a538ce2"),
        new(
            "whisper-tiny-multilingual",
            "Whisper Tiny Multilingual",
            "Lightest multilingual Whisper option with automatic language detection.",
            "Multilingual · automatic",
            "111 MB download · ~100 MB installed",
            NativeAsrModelKind.Whisper,
            "sherpa-onnx-whisper-tiny",
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-whisper-tiny.tar.bz2",
            "C46116994E539AA165266D96B325252728429C12535EB9D8B6A2B10F129E66B1",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["tiny-encoder.int8.onnx"] = "D24FB083AE3B1041FC24E97971D60E280C9342201FBB67B0AB428A8B4A51A434",
                ["tiny-decoder.int8.onnx"] = "D2FECE8DD42771F1DF975C6C0445770D0C292BF7547C2CAE04A6C0CC57540925",
                ["tiny-tokens.txt"] = "B34B360DBB493E781E479794586D661700670D65564001F23024971D1F2FA126"
            },
            ""),
        new(
            "whisper-tiny-en",
            "Whisper Tiny English",
            "Smallest download and lowest memory use. Best for quick English dictation on slower PCs.",
            "English",
            "113 MB download · ~100 MB installed",
            NativeAsrModelKind.Whisper,
            "sherpa-onnx-whisper-tiny.en",
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-whisper-tiny.en.tar.bz2",
            "2BD6CF965C8BB3E068EF9FA2191387EE63A9DFA2A4E37582A8109641C20005DD",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["tiny.en-encoder.int8.onnx"] = "0CE578B827C94A961AACB8FA14B02F096504B337E5C94BE37C36238CBE3E8BC6",
                ["tiny.en-decoder.int8.onnx"] = "06C0E6FF6348D427E51839219D1C886C18CFDF411E629E33F5E1679BFF9C1527",
                ["tiny.en-tokens.txt"] = "306CD27F03C1A714ECA7108E03D66B7DC042ABE8C258B44C199A7ED9838DD930"
            },
            "en"),
        new(
            "whisper-small-multilingual",
            "Whisper Small Multilingual",
            "Balanced multilingual Whisper model with stronger accent and noise handling than Tiny.",
            "Multilingual · automatic",
            "610 MB download · ~359 MB installed",
            NativeAsrModelKind.Whisper,
            "sherpa-onnx-whisper-small",
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-whisper-small.tar.bz2",
            "486A46AFBB7BA798507190FFE02FEA2DD726049AF212E774537EFAC6AFB210A6",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["small-encoder.int8.onnx"] = "4CBE7B22FA9026B843B60A68640C747DE05BAFB1A11B57EDC0E66C232D9F33A9",
                ["small-decoder.int8.onnx"] = "ACAD50B5C782696E91B55914CC5AB4F756F1532F76E22AA6FC615F39FB69A8EE",
                ["small-tokens.txt"] = "B34B360DBB493E781E479794586D661700670D65564001F23024971D1F2FA126"
            },
            ""),
        new(
            "whisper-small-en",
            "Whisper Small English",
            "Balanced English Whisper model with stronger accuracy than Tiny.",
            "English",
            "606 MB download · ~360 MB installed",
            NativeAsrModelKind.Whisper,
            "sherpa-onnx-whisper-small.en",
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-whisper-small.en.tar.bz2",
            "0CDBA2B8AAAB69E04847F3427CC9709574112E67913A1A84B7FEC3A8729FAA9A",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["small.en-encoder.int8.onnx"] = "8BDAC288F369AA94EE2194059238C465ED82EA9D47EE8FA4A8C0A891873E462F",
                ["small.en-decoder.int8.onnx"] = "710CCF890E10F3FAA15F51EC346081A2723C9F3ADB6E4DA81C6573A5A6F877FB",
                ["small.en-tokens.txt"] = "306CD27F03C1A714ECA7108E03D66B7DC042ABE8C258B44C199A7ED9838DD930"
            },
            "en"),
        new(
            "whisper-medium-en",
            "Whisper Medium English",
            "Higher-accuracy English Whisper model for imported recordings and difficult audio.",
            "English",
            "1.8 GB download · ~905 MB installed",
            NativeAsrModelKind.Whisper,
            "sherpa-onnx-whisper-medium.en",
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-whisper-medium.en.tar.bz2",
            "73D95C169A410B5F23A79F8901374B26E0A16A09EA7F02B5E1DB983F4CDFDD67",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["medium.en-encoder.int8.onnx"] = "5A8E3A36619E0B67DB9320EEF3152DB59D4B440F5CE0212D2C162A61B750BF80",
                ["medium.en-decoder.int8.onnx"] = "7303BE339ED4E51F4FFB7AE84F3803B10CF8E67E1DCF8A98CB4D843F0DEA0141",
                ["medium.en-tokens.txt"] = "306CD27F03C1A714ECA7108E03D66B7DC042ABE8C258B44C199A7ED9838DD930"
            },
            "en"),
        new(
            "whisper-large-turbo-multilingual",
            "Whisper Large Turbo Multilingual",
            "Strongest multilingual Whisper option in the current macOS catalog, optimized for difficult audio.",
            "Multilingual · automatic",
            "538 MB download · ~989 MB installed",
            NativeAsrModelKind.Whisper,
            "sherpa-onnx-whisper-turbo",
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-whisper-turbo.tar.bz2",
            "B11ACBBCD660B44A8E0DF33724FEB5AAA709CF65668F2823D59F656312544F22",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["turbo-encoder.int8.onnx"] = "B02DCDF54F348741E93FE732B67D933C8DCB6735655F710640143081DB38878B",
                ["turbo-decoder.int8.onnx"] = "20ACCD02388482EB3A46BD615631ADFDC85E1EB2C7DB9EA3F02A40FFE6B81547",
                ["turbo-tokens.txt"] = "B34B360DBB493E781E479794586D661700670D65564001F23024971D1F2FA126"
            },
            ""),
        new(
            "sensevoice-small-int8",
            "SenseVoice Small INT8",
            "Fast multilingual speech recognition with punctuation and inverse text normalization.",
            "Chinese, English, Japanese, Korean, Cantonese · automatic",
            "156 MB download · ~230 MB installed",
            NativeAsrModelKind.SenseVoice,
            "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2024-07-17",
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2024-07-17.tar.bz2",
            "7D1EFA2138A65B0B488DF37F8B89E3D91A60676E416F515B952358D83DFD347E",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["model.int8.onnx"] = "C71F0CE00BEC95B07744E116345E33D8CBBE08CEF896382CF907BF4B51A2CD51",
                ["tokens.txt"] = "F449EB28DC567533D7FA59BE34E2ABCA8784F771850C78A47FB731A31429A1DC"
            }),
        new(
            "qwen3-asr-0.6b-int8",
            "Qwen3-ASR 0.6B INT8",
            "Modern multilingual recognizer with broad language and accent coverage.",
            "30 languages plus Chinese dialects · automatic",
            "838 MB download · ~954 MB installed",
            NativeAsrModelKind.Qwen3Asr,
            "sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25",
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25.tar.bz2",
            "393F8A14E2F5FB96746AAAB342997A40641001FBD5BF9592A080A8329178EE96",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["conv_frontend.onnx"] = "D22DC4423E0940E49884E903D2EA2F7E5567C14FC1AED97E4E26D6B8F208EF9E",
                ["encoder.int8.onnx"] = "60748D3E6744A57C9C91E1B17424A6C2990567E8ADCEB0783940C03ED98FA9D9",
                ["decoder.int8.onnx"] = "4F6885BE5959AE26AF3089D38EE7972C5FAFBEEB1CF8D5E76EAB6D8B61CA5771",
                ["tokenizer/merges.txt"] = "8831E4F1A044471340F7C0A83D7BD71306A5B867E95FD870F74D0C5308A904D5",
                ["tokenizer/vocab.json"] = "CA10D7E9FB3ED18575DD1E277A2579C16D108E32F27439684AFA0E10B1440910"
            }),
        new(
            "cohere-transcribe-int8-en",
            "Cohere Transcribe INT8",
            "Large multilingual model configured for punctuated English transcription.",
            "English selected (model supports 14 languages)",
            "1.6 GB download · ~2.7 GB installed",
            NativeAsrModelKind.CohereTranscribe,
            "sherpa-onnx-cohere-transcribe-14-lang-int8-2026-04-01",
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-cohere-transcribe-14-lang-int8-2026-04-01.tar.bz2",
            "BD582588D50685A795DCD2807AB77E11361B8312D96C53884682DEF45AB4206D",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["encoder.int8.onnx"] = "CF704F8CFA90E3F0A76F9FFC05998BDF00BA9AE983192C14A85A3A5EB008B367",
                ["encoder.int8.onnx.data"] = "BCF1B7148C8518AE52DF1AD2D2FC2B4E89261EA23E6C874EEF1D9F55BCBAA4A3",
                ["decoder.int8.onnx"] = "8372CA6C8FF4DB8B916CA3592F5C757A715E691B9EDEC751BA19B29FC854BAF9",
                ["tokens.txt"] = "013EDE043AE2480E3A9205CC34550D9686100CC682BACC90F702FACDFBB93035"
            },
            "en"),
        new(
            RecommendedModelId,
            "Cohere Transcribe 2 Nano",
            "Fast, punctuated transcription in 14 languages, with automatic language detection and word timestamps. Recommended for everyday dictation and meetings.",
            "14 languages · automatic",
            "547 MB download · ~547 MB installed",
            NativeAsrModelKind.CohereTranscribe2,
            "cohere-transcribe-2.0-nano-q4",
            // This export is published as separate files, not an archive, so its largest file stands
            // in as the cache identity.
            "https://huggingface.co/onnx-community/cohere-transcribe-2.0-nano-ONNX/resolve/772ddbc4c50b683b944afd58dc48e1bbc9040797/onnx/encoder_model_q4.onnx_data",
            "455BD3E0856F847048A851F46BDBD1AE1B4E270BA2B1F0E9268BFC94A5E4CFAA",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["onnx/encoder_model_q4.onnx"] = "785079B9D128BE0C60875457F9D532D54A3877F9872A508618951C5806341030",
                ["onnx/encoder_model_q4.onnx_data"] = "455BD3E0856F847048A851F46BDBD1AE1B4E270BA2B1F0E9268BFC94A5E4CFAA",
                ["onnx/decoder_model_merged_q4.onnx"] = "4CFEFDA868DE8C21A6DC61F1B02866FA9A6A2A6ADC665F3FA2ED7D7D4AAE2A87",
                ["onnx/decoder_model_merged_q4.onnx_data"] = "F16753BA8F7BE5743B85430768D2F956AEE6CF88BD16CA858E2234488A385A67",
                ["tokenizer.json"] = "E1D0E811976D86979B8D4320D26B52C626B45588B1D9BB39846613BDB054FEE5",
                ["alignment_tokenizer/tokenizer.json"] = "408E25243B93FE1E1BF62EB77BC2DECE0E969F2A9175D95B0B0BA98AAEA40801"
            },
            PinnedFileBaseUrl: "https://huggingface.co/onnx-community/cohere-transcribe-2.0-nano-ONNX/resolve/772ddbc4c50b683b944afd58dc48e1bbc9040797"),
        TinyAsr("en", "English", "zipformer", "52 MB", "66 MB",
            archive: "F14CAA607A675F2E90251B2416630333E4FA08B2B2CE46093DDC4CDBEE1CCDF1",
            encoder: "B946B825B0F9D5DF78D87CE4FFB67707638C268F7AB1934C7F5D8A56D57E6025",
            decoder: "38E6F0C5732A846C1063DD127B2357603693D92200F2FC1BC5A94097AE793EF4",
            joiner: "A06E5673E0348647AFC8B6FDD3E892BDFA5522F6FC9E36F22DBB7C3B4EE56CE9",
            tokens: "B3DCCAD9F3E6F492C76E189DD3D01086126E47AD5D41537BA2C12E6C73243630"),
        TinyAsr("zh-hans", "Chinese (Simplified)", "zipformer", "63 MB", "88 MB",
            archive: "1D191322991702E86088390862D7B6E6E83792D1ABF9A3407D864E08ACCCDA6C",
            encoder: "0E4E6012A77BC08AD0D1E2C3A8C5E2BA34D2390DAAA0699651ED6C5F4C444800",
            decoder: "728495C780EB6F772AA9C0426DFA194F46C11209F282035E4493DF9392D30DD4",
            joiner: "67BC4C10E7F8066C061C4D2D2CD65E62565DE744B8CCB057B1A234894E2CF68D",
            tokens: "8B02FEEB1E4F35B11E37CB4B050EAFA0A024866C9BCCC4DE164596FD3636EBA4",
            recurrentDecoder: true),
        TinyAsr("zh-hant", "Chinese (Traditional)", "zipformer", "63 MB", "88 MB",
            archive: "8D4AF78B6329D905E143DA08BC81BB3DE020057B21D69A18642E1AA66622AB32",
            encoder: "0A692192C9B67F81141B573587925F8542E23160942B372A120A4DF771A521B6",
            decoder: "A701D70ECD3EBFF3ECD996DB13DBB1BD554A2F12A6F38986D489D4DDDA0AE289",
            joiner: "C034A0F23E6060DB36EE665A09391F683E3037E4174FB44AF1731CB73A4EE8FF",
            tokens: "8B02FEEB1E4F35B11E37CB4B050EAFA0A024866C9BCCC4DE164596FD3636EBA4",
            recurrentDecoder: true),
        TinyAsr("fr", "French", "zipformer", "54 MB", "76 MB",
            archive: "074879D10EA227604086CDB28AAA1517AB9FE80E2E0B03D0B0E356910C11B786",
            encoder: "E859AA829A7CBF8BD45265E93A793B6528AE6980050F5AED3C431A6DB7264AE2",
            decoder: "0658E7637E2FF649219771BA575FC07F389506FB8D793CE40F145AAE1A1A67E9",
            joiner: "8E4BD220D89968944B6BC916F4A7180AD0EE4164ED8A795C5F3F032B2C65C152",
            tokens: "F9CF66A227BD4A2A6FE9BC6618DE28FC90DA1AF2513994DCC9A563DB2FF62C2E",
            recurrentDecoder: true),
        TinyAsr("de", "German", "zipformer", "54 MB", "76 MB",
            archive: "F1250161A20D3C8CC84E9689F3D05AACF806820891668693601B2077251659E2",
            encoder: "499D584A054B555B8B69B1B917C9BF6252BCCB35834923C2C7BBD09935957E08",
            decoder: "0658E7637E2FF649219771BA575FC07F389506FB8D793CE40F145AAE1A1A67E9",
            joiner: "485F603CE6ABD47C24D8D1460CD321DF940F8CD19CC9E6FEF7E3143970FF5E47",
            tokens: "F9CF66A227BD4A2A6FE9BC6618DE28FC90DA1AF2513994DCC9A563DB2FF62C2E",
            recurrentDecoder: true),
        TinyAsr("it", "Italian", "zipformer", "52 MB", "66 MB",
            archive: "699CCCA45C8B22E4501BD5612F1D86E8C35FA7F3A72F584AE6C43FC1E1AC3DD7",
            encoder: "9C33AADFC0471B13D0B5F2481B613ED9A453CF05ED748B64040B46E12A6CEA3D",
            decoder: "38E6F0C5732A846C1063DD127B2357603693D92200F2FC1BC5A94097AE793EF4",
            joiner: "8A49CBE72047D770BFF555BA45A4575C86AAC0FB187C751D3D76275302BCD1C4",
            tokens: "B3DCCAD9F3E6F492C76E189DD3D01086126E47AD5D41537BA2C12E6C73243630"),
        TinyAsr("ja", "Japanese", "zapformer", "64 MB", "70 MB",
            archive: "5DF58AE81BF0097756D4B56FE72F26E5F29C169EB6E1B4A4695CC574C4BCD460",
            encoder: "A0AA4C523BE6E4F24EAB24304B464A4DDA1065B70856183B3176D61C2641FC2A",
            decoder: "4FB631083B44972386FF3524FE62549C9C093F8AE245BB438028F24D7D98AB9A",
            joiner: "3AD897E659CE8E1AAAB62F4DEF35746157DF86335F77EF4C0504AD316AD3DA9E",
            tokens: "0AD3852F4ECF833DF0EEB9FB03DA40FCFFEE6C4C3455CC4D795551BE607A5405"),
        TinyAsr("kk", "Kazakh", "zapformer", "63 MB", "69 MB",
            archive: "0E27830E68E6D19A840C10B08F3C4CAD36898894B37BD3E12E78E7C585FFEA0C",
            encoder: "CF64F424A3E40BA4D9DBDE3CC1EC5375DC5A77F84A8BB584E523D9DB1D824A34",
            decoder: "2162B62295246BEFAF363C4D543012B997236B83123E3AF5C53CB095BB676E7E",
            joiner: "9655C9BFDA73B4F365468877BCE13F60DDBF44D34666321E5DF69F6267922DC4",
            tokens: "D09314D58067C1E27CFA73254BFD3A6418AC1A796D5715E3FE761619052D833C"),
        TinyAsr("ko", "Korean", "zapformer", "64 MB", "69 MB",
            archive: "2F686AFC9F6E7BF8D02B17F5CBD0AFFDCB084D8B9633D5E72167E92C7AB61AC3",
            encoder: "F2023EB9254C9B7239D719CE5FF736A81B6203AE21AFA0266DB05C1F8F48F780",
            decoder: "CEA84BFA6A7AF600FD966B5168C4520D0F54832CFDD24EA7C9C4AFDC80B406C9",
            joiner: "9A2524F0AF3B23A81EF7DDEB985E65C4F51E43957C4F9C1713601E6893821FAA",
            tokens: "7F8BAF30184DC58F2A28820D7A23ABE5CB3539EA7D0BE32AA6DA4427E7AD83B8"),
        TinyAsr("ky", "Kyrgyz", "zapformer", "63 MB", "69 MB",
            archive: "067B362176E6AA0FFA5289EB84511D77346517A9F80AEC612935E43BEFA7BFB2",
            encoder: "5D30E01D09D27420EE7F59DCEA540B42927F97CCA2FD285C26AA607DF798FA8E",
            decoder: "EAF977B9AB44E703E7431713A97852C5DA87634EA117CCAF2FBD9992CA8BDF94",
            joiner: "647901ECDB82B2D032A051149105AC822657A3B076A0DC1D21448B757CDBBA94",
            tokens: "D09314D58067C1E27CFA73254BFD3A6418AC1A796D5715E3FE761619052D833C"),
        TinyAsr("lo", "Lao", "zapformer", "63 MB", "68 MB",
            archive: "67095CDD83E5BE630B950F387F4F4D29F7FF02FF279857978F81599DB15252B5",
            encoder: "3776BB29922E7369B284CB9D6F9CA688D0FD6A7ECC1BB6E68C15F3FF559876E5",
            decoder: "9B845A0F8DB3A9C94B94F09DD0C295CAE67CBFF1B33F15638D2C0486C9E3ADA1",
            joiner: "9EF2A80259E522FC463FE5B31EC74F3C0AEDF0C5454133B4093236234699AFE7",
            tokens: "AF04DA19E2A882048AF80930E5496BBD4F852F010C63944FB5706DEA5907BA9A"),
        TinyAsr("lv", "Latvian", "zapformer", "63 MB", "68 MB",
            archive: "91A3D6C3359A149F53BCC349A8B75299DD4629575104E916AB2CFC41311D0548",
            encoder: "C3C8A785E94FE8CCE89635A12AA2447A1AB5A2E7109778B6AA1BF0D21DC5A97C",
            decoder: "A9EBDBA42850BBEF1A933BB57F953D989048B72ECF9F4CC29CC3CBB867388818",
            joiner: "7073CCC5E69541270E7EB4E6DEAB5119DEF2289B9F26BE154851AC8C1F43B263",
            tokens: "414AD9040676DB19C1C48A7661DB1967F89F143DE5F33C4BE16AA6F6F32322FD"),
        TinyAsr("lt", "Lithuanian", "zapformer", "62 MB", "67 MB",
            archive: "4C9B3AF2B201F1A1870D5938AF348FA155E72D5B909FBCED12324FBE08CE82E7",
            encoder: "0763752C840196216F65C0C13EAA1436896283155FEDF7B4C65B1AA3D83C10F4",
            decoder: "73922EFCD04F899C4E0EDF3C1F39884F635770806A4BE7709058159626105519",
            joiner: "A43B0B89B5FBA9C273B617C563E1CB5FAD9D7DBC5CC17F6428190C5ABBC151D6",
            tokens: "414AD9040676DB19C1C48A7661DB1967F89F143DE5F33C4BE16AA6F6F32322FD"),
        TinyAsr("pt", "Portuguese", "zipformer", "53 MB", "66 MB",
            archive: "F15C1BA5D9437A453C914BBC2D52921EEDE3738D6501B088E470298D3F4F45C5",
            encoder: "A12CEE498937F4AB8DD21CE7B41171F46C60E4D78ED201B801D2DEBFA72F613E",
            decoder: "38E6F0C5732A846C1063DD127B2357603693D92200F2FC1BC5A94097AE793EF4",
            joiner: "2DD7AD126475641CC4CFEADD2CA49B80F3FEC6F25ABB5032B501180AB31370EA",
            tokens: "B3DCCAD9F3E6F492C76E189DD3D01086126E47AD5D41537BA2C12E6C73243630"),
        TinyAsr("es", "Spanish", "zipformer", "53 MB", "66 MB",
            archive: "520E6527188048AEB1B4079827CD32EE471A5BF7065D9FDC8DF6808068A92648",
            encoder: "C38D9FFF88EE22E494D4B228EF7BAD869D3838F8DED517F654DF4235D96E8A66",
            decoder: "38E6F0C5732A846C1063DD127B2357603693D92200F2FC1BC5A94097AE793EF4",
            joiner: "85DF9D23A5219FED6BD35452353FAAA6DD1428B2DA1A838AFFDB23CA20999F51",
            tokens: "B3DCCAD9F3E6F492C76E189DD3D01086126E47AD5D41537BA2C12E6C73243630"),
        TinyAsr("th", "Thai", "zapformer", "63 MB", "68 MB",
            archive: "61AFAD2EA909DDE225F37114366BE754F2CC088A05DECB573C7391C11FCC2AC5",
            encoder: "848FCF925E418D8C6C39CBBCA641D543A7B4827F71E83D4E9C0FD66BE7FBD34A",
            decoder: "E74EB1606E1588E31D7EA919A312F25973E3E014CF347C7E2E2F1E63E8D7D2BB",
            joiner: "3BBCD0B42C4B95B89404EAAF152C6402A6A2524DB36B4C72EACFD7857DD45C7D",
            tokens: "AF04DA19E2A882048AF80930E5496BBD4F852F010C63944FB5706DEA5907BA9A"),
        // sherpa-onnx has no export for these two languages. This community export holds both, and English,
        // which is not offered here because English has a model of its own.
        new(
            TinyAsrRussianUkrainianModelId,
            "TinyASR Russian and Ukrainian",
            TinyAsrSummary,
            "Russian, Ukrainian",
            "74 MB download · ~74 MB installed",
            NativeAsrModelKind.TinyAsr,
            "tinyasr-en-ru-uk",
            // Separate files, not an archive, so the largest one stands in as the cache identity.
            "https://huggingface.co/istupakov/tinyasr-onnx/resolve/0581053930cfdbe9fa4b5ba105046b0f258f5e70/en-ru-uk/encoder.int8.onnx",
            "C23500F495482B7F6804DD1F32B1965866CE48DC7674F9BF9A5D2C343B657686",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["en-ru-uk/config.json"] = "B0867DAA581FF96AC12A2130D8E2FDEAFC68BE89049DDC286ECB5450F0289FAE",
                ["en-ru-uk/tokens.json"] = "008F37348AE8075DF2BA0AD6A0772D5A924DFE54DA2C23948D9E34CC4032093D",
                ["en-ru-uk/encoder.int8.onnx"] = "C23500F495482B7F6804DD1F32B1965866CE48DC7674F9BF9A5D2C343B657686",
                ["en-ru-uk/decoder.int8.onnx"] = "DACA3C56F4C2D6807368D39B694FE90F44B900836D1A097E91CEB5DB7C8F0506",
                ["en-ru-uk/joiner.int8.onnx"] = "8553E6E724AE635BB8EF9360FBEA320C79B69F75FBADB8F9830CF3EDB9155CA8"
            },
            Language: "ru",
            PinnedFileBaseUrl: "https://huggingface.co/istupakov/tinyasr-onnx/resolve/0581053930cfdbe9fa4b5ba105046b0f258f5e70")
    ];

    /// <summary>
    /// Nano's original format, still known after <see cref="SelectNanoPack"/> replaces its entry. Keep this
    /// below <see cref="Models"/>: static initializers run in order.
    /// </summary>
    internal static TranscriptionModelDefinition NanoOnnx { get; } = Models.First(model => model.Id == RecommendedModelId);

    /// <summary>
    /// One of sherpa-onnx's TinyASR exports. Each has a single language. The archive's folder is kept
    /// whole, with the license that comes in it.
    /// </summary>
    /// <remarks>
    /// The models declare GPL-3.0. Muesli neither ships nor mirrors these files: they are fetched from
    /// their publisher only when the user downloads the language.
    /// </remarks>
    private static TranscriptionModelDefinition TinyAsr(
        string code, string language, string architecture, string download, string installed,
        string archive, string encoder, string decoder, string joiner, string tokens, bool recurrentDecoder = false)
    {
        var folder = $"sherpa-onnx-tiny-asr-{architecture}-{code}-int8";
        return new(
            $"tinyasr-{code}",
            $"TinyASR {language}",
            TinyAsrSummary,
            language,
            $"{download} download · ~{installed} installed",
            NativeAsrModelKind.TinyAsr,
            folder,
            $"https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/{folder}.tar.bz2",
            archive,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["encoder.int8.onnx"] = encoder,
                [recurrentDecoder ? "decoder.onnx" : "decoder.int8.onnx"] = decoder,
                ["joiner.int8.onnx"] = joiner,
                ["tokens.txt"] = tokens,
                ["LICENSE"] = "3972DC9744F6499F0F9B2DBF76696F2AE7AD8AF9B23DDE66D6AF86C9DFB36986"
            },
            Language: code);
    }

    // Called once on the application thread, before creating any model clients.
    internal static void SelectNanoPack(TranscriptionModelDefinition pack)
    {
        if (!NanoModelPack.IsGguf(pack))
            throw new ArgumentException("Expected the pinned Nano GGUF.", nameof(pack));
        Models = Models.Select(m => m.Id == pack.Id ? pack : m).ToArray();
    }

    public static TranscriptionModelDefinition Get(string? modelId)
    {
        return Models.FirstOrDefault(model => model.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase)) ??
               Models[0];
    }

    public static bool TryGet(string? modelId, out TranscriptionModelDefinition model)
    {
        model = Models.FirstOrDefault(candidate =>
            candidate.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase))!;
        return model is not null;
    }

    public static TranscriptionModelDefinition GetRequired(string? modelId)
    {
        return TryGet(modelId, out var model)
            ? model
            : throw new ArgumentOutOfRangeException(nameof(modelId), modelId, "Unknown Windows transcription model ID.");
    }

    public static string NormalizeId(string? modelId) => Get(modelId).Id;

    public static long CacheSizeBytes()
    {
        var genericBytes = Directory.Exists(ModelCacheDirectory)
            ? Directory.EnumerateFiles(ModelCacheDirectory, "*", SearchOption.AllDirectories)
                .Sum(path => new FileInfo(path).Length)
            : 0;
        return genericBytes + NativeParakeetClient.ModelCacheSizeBytes();
    }

    public static void OpenCacheDirectory()
    {
        Directory.CreateDirectory(ModelCacheDirectory);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = ModelCacheDirectory,
            UseShellExecute = true
        });
    }
}
