using System.Globalization;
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
    Bodhan,
    CohereNano,
    CohereTranscribe2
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
    public string DownloadLabel => SizeLabel.Split('·')[0].Trim();
    public bool NeedsGpu => Id.EndsWith("-fp16", StringComparison.OrdinalIgnoreCase);
    public string GraphPrecision => NeedsGpu ? "fp16" : "int8";
    public bool IsQualificationComplete =>
        string.Equals(QualificationStatus, "qualified", StringComparison.OrdinalIgnoreCase);
    public string ModelPath => Kind == NativeAsrModelKind.Parakeet
        ? NativeParakeetClient.ModelPath
        : Path.Combine(TranscriptionModelCatalog.ModelCacheDirectory, DirectoryName);
    /// <summary>Where a paused or unfinished download keeps its bytes: ".{model folder}.resume" beside the model.</summary>
    public string ResumePath => Path.Combine(Path.GetDirectoryName(ModelPath)!, $".{Path.GetFileName(ModelPath)}.resume");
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
    private const string NanoLiteId = "cohere-nano-int8";
    private const string NanoProId = "cohere-nano-fp16";

    /// <summary>The model offered first in setup and selected on a new install.</summary>
    public const string RecommendedModelId = "cohere-transcribe-2-nano-q4";

    public static string ModelCacheDirectory =>
        Environment.GetEnvironmentVariable("MUESLI_NATIVE_ASR_CACHE") ??
        Path.Combine(MuesliPathService.UserProfileDirectory, ".cache", "muesli", "native-asr");

    public static IReadOnlyList<TranscriptionModelDefinition> Models { get; } =
    [
        new(
            DefaultModelId,
            "Parakeet v3",
            "Fast, reliable dictation in 25 languages.",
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
            "Parakeet Unified",
            "Accurate English dictation with the newest Parakeet architecture. For other languages, choose Parakeet v3.",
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
            "Parakeet v2",
            "A quick, dependable English-only option. Choose it if you mainly dictate in English and prefer the older Parakeet model.",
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
            "The quickest Whisper download and lightest multilingual option for occasional notes. It gives up some accuracy on accents, noise, and longer speech. Auto-detect language by default, or choose one yourself.",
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
            "The quickest English-only Whisper option for lightweight notes. Choose it when you always speak English and do not need automatic language detection.",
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
            "A balanced multilingual Whisper option for everyday notes. It handles accents and background noise better than Tiny. Auto-detect language by default, or choose one yourself.",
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
            "A balanced English-only Whisper option for everyday dictation. It handles accents and background noise better than Tiny when you do not need other languages.",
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
            "A larger English-only Whisper option for difficult accents and noisier recordings. It favors accuracy over download size and speed.",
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
            "Whisper's strongest multilingual option. Better for mixed languages and difficult audio, with more processing time than Small. Auto-detect language by default, or pin a language.",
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
            "SenseVoice Small",
            "A compact option for Mandarin, Cantonese, English, Japanese, and Korean, with punctuation included in the result. Quality varies by language and accent, so try it with your own voice before relying on it.",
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
            "Qwen3 ASR",
            "Experimental multilingual transcription across 30 languages and 22 Chinese dialects. Accuracy can vary noticeably for accented English, so try it with your own voice before relying on it.",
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
            "Cohere Transcribe",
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
            "Keeps every word as you said it and knows when each was spoken. Runs on the CPU on any PC.",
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
        new(
            NanoLiteId,
            "Cohere Nano Lite",
            "Leaves out filler words. Runs on the CPU on any PC.",
            "14 languages · automatic",
            "692 MB download · ~692 MB installed",
            NativeAsrModelKind.CohereNano,
            "cohere-transcribe-2.0-nano-int8",
            "https://huggingface.co/Mvkd2k06/cohere-transcribe-2.0-nano-onnx/resolve/main/variants/int8/cohere-transcribe-2.0-nano-int8.tar",
            "DD1967A929A004BA09F4737CC23D28819F2BDAAFD41F0D55DB01AB161531AD85",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["encoder.int8.onnx"] = "05E61C5E44FFEFF4760D98B57C9E64CBA347188EE8419CC638EE33C3FB9783B3",
                ["encoder.int8.onnx.data"] = "22BE3CE741BA3273447D14A76FAB62D7F682ACB1FB9A38459AABD50234A59F6F",
                ["decoder.int8.onnx"] = "E81D53E55D8E7C3A748FA4FCD8BC68FEA24C5645CE9D1C33237D3180798BD494",
                ["decoder.int8.onnx.data"] = "8ED89221BBCB0975F52B4631B3E1D02A0D4C8EB63818CB977AEDD032EEF3F575",
                ["tokenizer.json"] = "68E4279F6018DCCB9771EE38A818B6984C8CD8E17F234575E869B3AC721E3C67"
            }),
        new(
            NanoProId,
            "Cohere Nano Pro",
            "Leaves out filler words. Fastest, on an NVIDIA GPU with the CUDA pack.",
            "14 languages · automatic",
            "921 MB download · ~921 MB installed",
            NativeAsrModelKind.CohereNano,
            "cohere-transcribe-2.0-nano-fp16",
            "https://huggingface.co/Mvkd2k06/cohere-transcribe-2.0-nano-onnx/resolve/main/cohere-transcribe-2.0-nano-fp16.tar",
            "EE31305922A30E4EDCEEB2DBA341D68B88E9C3FD4145F707164CD5626158D3B5",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["encoder.fp16.onnx"] = "07E39F140F21E891FCFA51551E45D47160DB4BBE3432EC78FDF251715710EC3C",
                ["encoder.fp16.onnx.data"] = "BBE39E97FCED800163CB85C8C6F3CFB92009CD679FD568800DBCF88A7F21A707",
                ["decoder.fp16.onnx"] = "B1D5C22D701F46D911D457BC0642D17B973C40A7529BEE2797276874BBE68403",
                ["decoder.fp16.onnx.data"] = "238C4B484F687E7F2A255DC442676EFFBBC196BED2EE895F0F73FE33007CD22C",
                ["tokenizer.json"] = "68E4279F6018DCCB9771EE38A818B6984C8CD8E17F234575E869B3AC721E3C67"
            }),
        // Bodhan (Indic-Transcribe) ONNX ports, exported from the official PyTorch models by
        // muesli-bodhan tools; FP16 at the repo root runs on CUDA, the 8-bit variant on the CPU.
        new(
            "bodhan-core-int8",
            "Bodhan Core Lite",
            "Runs on the CPU on any PC.",
            "25 Indian languages · automatic",
            "1.7 GB download · ~1.7 GB installed",
            NativeAsrModelKind.Bodhan,
            "indic-transcribe-core-int8",
            "https://huggingface.co/Mvkd2k06/indic-transcribe-core-onnx/resolve/main/variants/int8/indic-transcribe-core-int8.tar",
            "CFB31255807DF2CEF1AB75A7ED9D31AAAA2105451B2E9A88E8F0CF41F4A8C6D3",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["encoder.int8.onnx"] = "41063CB8BCB001802231BADA7DB6E6FCE7C7013980B6E4861542B0B2055869C1",
                ["encoder.int8.onnx.data"] = "033A3DB4E7389423C8A8FFCE8C4477CBDCA32EF9E2901FE50928F56ADA405F26",
                ["decoder.int8.onnx"] = "1D893261BF22A6C7A3F96A5283143236301653F35E565CFE3841BE478306477E",
                ["decoder.int8.onnx.data"] = "4444A21819421CB93653DC22A2F9028DAB0C3770825EB173C43F158488B0CF95",
                ["tokenizer.json"] = "F2D3799B8F4104C2D36F92CF0DA32AC7A55BF46D82B9CD5563C13505BB4D1404"
            },
            "hi"),
        new(
            "bodhan-core-fp16",
            "Bodhan Core Pro",
            "Faster; needs an NVIDIA GPU with the CUDA pack.",
            "25 Indian languages · automatic",
            "2.5 GB download · ~2.5 GB installed",
            NativeAsrModelKind.Bodhan,
            "indic-transcribe-core-fp16",
            "https://huggingface.co/Mvkd2k06/indic-transcribe-core-onnx/resolve/main/indic-transcribe-core-fp16.tar",
            "31F24AD80E1DA4AA307B4B935F3B8D33D04EF8713ECF53807A1B00D272C7BF19",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["encoder.fp16.onnx"] = "137FD04AFD208601F027F9B9D17F541EA9B852A1B43C131EFBAB0793B75DD026",
                ["encoder.fp16.onnx.data"] = "7D5323D2F5FBC04213068BDA3CED314AFC5269DF38D3C228CF39494D62754536",
                ["decoder.fp16.onnx"] = "0383311BEB7FB983389DA5AD3F1642059161224F755BF519CAC710B5E34B035C",
                ["decoder.fp16.onnx.data"] = "9036D310E16F12EBC5E4CE681FB8F8A1682DD0FC90F0A8EAE7F293717238E689",
                ["tokenizer.json"] = "F2D3799B8F4104C2D36F92CF0DA32AC7A55BF46D82B9CD5563C13505BB4D1404"
            },
            "hi"),
        new(
            "bodhan-flex-int8",
            "Bodhan Flex Lite",
            "Runs on the CPU on any PC.",
            "27 Indian languages · automatic",
            "1.7 GB download · ~1.7 GB installed",
            NativeAsrModelKind.Bodhan,
            "indic-transcribe-flex-int8",
            "https://huggingface.co/Mvkd2k06/indic-transcribe-flex-onnx/resolve/main/variants/int8/indic-transcribe-flex-int8.tar",
            "4C3B35D413C70D388604D51001D8011AAAB7565A09F5E36F78512375478B7DF0",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["encoder.int8.onnx"] = "41063CB8BCB001802231BADA7DB6E6FCE7C7013980B6E4861542B0B2055869C1",
                ["encoder.int8.onnx.data"] = "2437DA2E912A5DE62E90079C9444B80CCA291410C8CD63A05FC7BE31CBCE5DC1",
                ["decoder.int8.onnx"] = "1D893261BF22A6C7A3F96A5283143236301653F35E565CFE3841BE478306477E",
                ["decoder.int8.onnx.data"] = "80963270D3C5A8AD4CAEB0EA0CA2F51C832CA09736E259343088BA34217EEAB2",
                ["tokenizer.json"] = "505ADBC3D4802D3FACF343CB59419BC568871EF87C7ACB3A09D36DEEEE50DA62"
            },
            "hi"),
        new(
            "bodhan-flex-fp16",
            "Bodhan Flex Pro",
            "Faster; needs an NVIDIA GPU with the CUDA pack.",
            "27 Indian languages · automatic",
            "2.5 GB download · ~2.5 GB installed",
            NativeAsrModelKind.Bodhan,
            "indic-transcribe-flex-fp16",
            "https://huggingface.co/Mvkd2k06/indic-transcribe-flex-onnx/resolve/main/indic-transcribe-flex-fp16.tar",
            "750958B469D9A2E0A07F01867FD79AE65E5909D185F57D494DA035DA8456BA2D",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["encoder.fp16.onnx"] = "37A9537847454F98E960B511BEF813F923A50FFE5920E7C5DDC94AFF0A1E00C8",
                ["encoder.fp16.onnx.data"] = "FBE69AB66D5A54FB09589453D9F972848E325B54BE3BAA8AD0173E13EC8F3AC7",
                ["decoder.fp16.onnx"] = "80AD73B20CCDD5601ABD7D22D8DCFD9CC72B0670C209AB33321131686BE44266",
                ["decoder.fp16.onnx.data"] = "29D065C501E498D0697970189F59584ADCCFCE9E9DFFE4DC666BFDA30B3A94F7",
                ["tokenizer.json"] = "505ADBC3D4802D3FACF343CB59419BC568871EF87C7ACB3A09D36DEEEE50DA62"
            },
            "hi")
    ];

    /// <summary>The CPU-runnable models: the qualification inventory. Bodhan FP16 needs CUDA.</summary>
    public static IReadOnlyList<TranscriptionModelDefinition> CpuModels { get; } =
        Models.Where(model => !model.NeedsGpu).ToArray();

    public static TranscriptionModelDefinition RecommendedOnThisPc =>
        Recommended(IsSupportedOnThisPc(GetRequired(NanoProId)), CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);

    internal static TranscriptionModelDefinition Recommended(bool canRunNanoPro, string language)
    {
        var nano = GetRequired(canRunNanoPro ? NanoProId : RecommendedModelId);
        return ModelLanguageSupport.OptionsFor(nano).Any(option => option.Code == language) ? nano : GetRequired(DefaultModelId);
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

    /// <summary>
    /// MAC-36: on Windows a model's support depends on the hardware, not the OS version. Bodhan Pro
    /// (FP16) runs only on CUDA, so it can't be activated when the provider policy offers no GPU.
    /// </summary>
    public static bool IsSupportedOnThisPc(TranscriptionModelDefinition model) =>
        !model.NeedsGpu ||
        ExecutionProviderService.ConfiguredProviders(ExecutionProviderRole.OfflineTranscription, model.Kind).Any(request => request.IsGpu);

    public const string UnsupportedOnThisPcMessage =
        "needs an NVIDIA GPU with the CUDA acceleration pack, and Transcription acceleration on the Models page must not be CPU only. The Lite variant runs on any PC.";

    public static TranscriptionModelDefinition GetRequired(string? modelId)
    {
        return TryGet(modelId, out var model)
            ? model
            : throw new ArgumentOutOfRangeException(nameof(modelId), modelId, "Unknown Windows transcription model ID.");
    }

    public static string NormalizeId(string? modelId) => Get(modelId).Id;

    /// <summary>
    /// A readable name for a model id stored on a dictation, including the ids older builds
    /// recorded: the sherpa folder name ("parakeet-tdt-0.6b-v3-int8") or a bare Whisper size
    /// ("base", "medium.en"). Anything else is shown as stored.
    /// </summary>
    public static string DisplayNameFor(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return "";
        if (TryGet(modelId, out var model)) return model.DisplayName;
        var byFolder = Models.FirstOrDefault(candidate => candidate.DirectoryName.EndsWith(modelId, StringComparison.OrdinalIgnoreCase));
        if (byFolder is not null) return byFolder.DisplayName;
        var size = modelId.Trim().ToLowerInvariant();
        var english = size.EndsWith(".en", StringComparison.Ordinal);
        if (english) size = size[..^3];
        if (size is "large-v3-turbo" or "turbo") return "Whisper Large-v3 Turbo";
        return size is "tiny" or "base" or "small" or "medium" or "large" or "large-v2" or "large-v3"
            ? $"Whisper {char.ToUpperInvariant(size[0])}{size[1..]}{(english ? " English" : "")}"
            : modelId;
    }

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
