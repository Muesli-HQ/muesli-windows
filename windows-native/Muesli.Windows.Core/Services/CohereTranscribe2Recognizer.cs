using System.Globalization;
using System.IO;
using System.Numerics.Tensors;
using System.Text;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;

namespace Muesli.Windows.Services;

/// <param name="Words">The text's words with their times; null when not asked for or not found.</param>
internal sealed record CohereTranscript(string Text, IReadOnlyList<TimedWord>? Words);

internal interface ICohereNanoRecognizer : IDisposable
{
    CohereTranscript Transcribe(ReadOnlySpan<float> audio, string language, bool timeWords = false);
}

/// <summary>
/// Runs Cohere Transcribe 2 Nano on the CPU through the ONNX Runtime library the app already ships.
/// No released sherpa-onnx build can load this model (support was merged after 2.0.4), so the
/// onnx-community export is driven directly: log-mel features, one encoder pass, then greedy decoding
/// with a key/value cache. The steps match sherpa-onnx's reference script,
/// <c>scripts/cohere_transcribe/v2/test_onnx.py</c>.
/// </summary>
internal sealed class CohereTranscribe2Recognizer : ICohereNanoRecognizer
{
    private const int Layers = 4;
    private const int VocabularySize = 16384;

    // Upstream's decoding limits, which stop a decoder that never emits the end token.
    private const int MaximumTokensPerSecond = 12;
    private const int MinimumTokenBudget = 32;

    // Given less than a tenth of a second, the model invents a sentence.
    private const int MinimumFrames = 10;

    private static readonly string[] DecoderCache = CacheNames("decoder");
    private static readonly string[] EncoderCache = CacheNames("encoder");
    private static readonly string[] DecoderInputs =
        ["input_ids", "encoder_hidden_states", .. DecoderCache.Concat(EncoderCache).Select(name => $"past_key_values.{name}")];
    private static readonly string[] StepOutputs = ["logits", .. DecoderCache.Select(name => $"present.{name}")];
    private static readonly string[] FirstOutputs = [.. StepOutputs, .. EncoderCache.Select(name => $"present.{name}")];

    private readonly InferenceSession _encoder;
    private readonly InferenceSession _decoder;
    private readonly RunOptions _runOptions;
    private readonly string[] _tokens;
    private readonly long _endOfText;
    private readonly Lazy<CohereWordAligner> _aligner;

    public CohereTranscribe2Recognizer(
        string encoderPath, string decoderPath, string tokenizerPath, string alignmentTokenizerPath, int threads)
    {
        _tokens = ReadTokens(tokenizerPath);
        // Dictation never needs it, so it is read for the first recording that wants word times.
        _aligner = new Lazy<CohereWordAligner>(() => new CohereWordAligner(alignmentTokenizerPath));
        _endOfText = TokenId(_tokens, "<|endoftext|>");

        // Before any ONNX Runtime object exists, including in a field initializer.
        NativeSherpaRuntime.UseLoadedOnnxRuntime();
        _runOptions = new RunOptions();
        // No execution provider is appended, so every node runs on ONNX Runtime's CPU provider.
        using var options = new SessionOptions { IntraOpNumThreads = threads, InterOpNumThreads = 1 };
        // Loaded side by side: the encoder takes seconds, and the decoder fits inside that time.
        var decoder = Task.Run(() => new InferenceSession(decoderPath, options));
        try
        {
            _encoder = new InferenceSession(encoderPath, options);
            _decoder = decoder.GetAwaiter().GetResult();
        }
        catch
        {
            _encoder?.Dispose();
            // Never leave a load running: it still uses the options disposed on the way out.
            ((IAsyncResult)decoder).AsyncWaitHandle.WaitOne();
            if (decoder.IsCompletedSuccessfully)
            {
                decoder.Result.Dispose();
            }

            _runOptions.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Transcribes one chunk of 16 kHz mono audio, at most the model's 35 seconds. Digital silence
    /// returns an empty string. The language is part of the prompt, so changing it needs no reload.
    /// </summary>
    public CohereTranscript Transcribe(ReadOnlySpan<float> samples, string language, bool timeWords = false)
    {
        var prompt = BuildPrompt(_tokens, language);
        var features = NemoLogMelFeatures.Compute(samples, out var frames);
        // Like upstream: the decoder can invent a sentence for digital silence, whose normalized
        // features stay near zero while any real recording peaks above 3.
        if (frames < MinimumFrames || TensorPrimitives.MaxMagnitude<float>(features) is < 1f and > -1f)
        {
            return new CohereTranscript("", null);
        }

        using var input = OrtValue.CreateTensorValueFromMemory(features, [1, frames, NemoLogMelFeatures.MelBins]);
        // The model computes only the outputs asked for, so the word-timing branch costs dictation nothing.
        string[] outputs = timeWords ? ["last_hidden_state", "word_timestamp_logits"] : ["last_hidden_state"];
        using var encoded = _encoder.Run(_runOptions, ["input_features"], [input], outputs);
        var ids = Generate(encoded[0], prompt, frames);
        var text = DecodeText(_tokens, ids);
        if (!timeWords || text.Length == 0)
        {
            return new CohereTranscript(text, null);
        }

        var words = SplitWords(_tokens, ids, wordPerToken: IsMostlyChineseOrJapanese(text));
        var labelCount = (int)encoded[1].GetTensorTypeAndShape().Shape[^1];
        return new CohereTranscript(text, _aligner.Value.Align(words, encoded[1].GetTensorDataAsSpan<float>(), labelCount));
    }

    private List<int> Generate(OrtValue encoded, long[] prompt, int frames)
    {
        var budget = Math.Max(MinimumTokenBudget, frames * MaximumTokensPerSecond / 100);
        var result = new List<int>();
        var input = prompt;
        using var emptyDecoder = OrtValue.CreateTensorValueFromMemory(Array.Empty<float>(), [1, 4, 0, 128]);
        using var emptyEncoder = OrtValue.CreateTensorValueFromMemory(Array.Empty<float>(), [1, 8, 0, 128]);

        // The decoder's own cache grows with every token. The encoder's is computed by the first call
        // and reused after that, so the first call's outputs live until the end.
        IDisposableReadOnlyCollection<OrtValue>? first = null;
        IDisposableReadOnlyCollection<OrtValue>? previous = null;
        try
        {
            while (true)
            {
                using var tokens = OrtValue.CreateTensorValueFromMemory(input, [1, input.Length]);
                var latest = previous ?? first;
                OrtValue[] values =
                [
                    tokens,
                    encoded,
                    .. DecoderCache.Select((_, i) => latest?[1 + i] ?? emptyDecoder),
                    .. EncoderCache.Select((_, i) => first?[1 + DecoderCache.Length + i] ?? emptyEncoder)
                ];
                var next = _decoder.Run(_runOptions, DecoderInputs, values, first is null ? FirstOutputs : StepOutputs);
                previous?.Dispose();
                if (first is null)
                {
                    first = next;
                }
                else
                {
                    previous = next;
                }

                var token = TensorPrimitives.IndexOfMax(next[0].GetTensorDataAsSpan<float>()[^VocabularySize..]);
                if (token == _endOfText || result.Count >= budget)
                {
                    return result;
                }

                result.Add(token);
                input = [token];
            }
        }
        finally
        {
            previous?.Dispose();
            first?.Dispose();
        }
    }

    private static string[] CacheNames(string owner) =>
        [.. Enumerable.Range(0, Layers).SelectMany(layer => new[] { $"{layer}.{owner}.key", $"{layer}.{owner}.value" })];

    /// <summary>The model's fixed six-token prompt. "auto" asks the model to detect the language.</summary>
    internal static long[] BuildPrompt(string[] tokens, string language)
    {
        var spoken = language.Equals(ModelLanguageSupport.AutomaticCode, StringComparison.OrdinalIgnoreCase)
            ? "unklang"
            : language.ToLowerInvariant();
        // Verbatim is the model's default; Muesli's own filler-word setting decides what to remove.
        return new[] { "\u2581", "<|startofcontext|>", "<|startoftranscript|>", "<|pnc|>", "<|verbatim|>", $"<|{spoken}|>" }
            .Select(token => TokenId(tokens, token))
            .ToArray();
    }

    private static long TokenId(string[] tokens, string token)
    {
        var id = Array.IndexOf(tokens, token);
        return id >= 0 ? id : throw new InvalidDataException($"The Cohere Transcribe vocabulary has no '{token}' token.");
    }

    /// <summary>Reads the vocabulary of a Hugging Face tokenizer.json into an array indexed by ID.</summary>
    private static string[] ReadTokens(string path)
    {
        using var stream = File.OpenRead(path);
        using var document = JsonDocument.Parse(stream);
        var tokens = new string[VocabularySize];
        foreach (var entry in document.RootElement.GetProperty("model").GetProperty("vocab").EnumerateObject())
        {
            tokens[entry.Value.GetInt32()] = entry.Name;
        }

        return tokens;
    }

    /// <summary>
    /// Joins pieces into text. A character outside the vocabulary arrives as several single-byte
    /// pieces such as &lt;0xE4&gt;, so the bytes are collected before they are read as UTF-8.
    /// </summary>
    internal static string DecodeText(string[] tokens, IEnumerable<int> ids) =>
        string.Concat(SplitWords(tokens, ids, wordPerToken: false)).Trim();

    /// <summary>
    /// The words of the text, each with the space before it. Chinese and Japanese have no spaces, so
    /// there every piece is a word of its own.
    /// </summary>
    internal static List<string> SplitWords(string[] tokens, IEnumerable<int> ids, bool wordPerToken)
    {
        var words = new List<string>();
        var bytes = new List<byte>();
        var afterByte = false;
        foreach (var id in ids)
        {
            var piece = tokens[id];
            if (piece.StartsWith("<|", StringComparison.Ordinal) && piece.EndsWith("|>", StringComparison.Ordinal))
            {
                continue;
            }

            byte value = 0;
            var isByte = piece.Length == 6 && piece.StartsWith("<0x", StringComparison.Ordinal) && piece[5] == '>' &&
                byte.TryParse(piece.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
            if (piece[0] == '\u2581' || (wordPerToken && !(isByte && afterByte)))
            {
                EndWord();
            }

            afterByte = isByte;
            bytes.AddRange(isByte ? [value] : Encoding.UTF8.GetBytes(piece));
        }

        EndWord();
        return words;

        void EndWord()
        {
            if (bytes.Count > 0)
            {
                words.Add(Encoding.UTF8.GetString(bytes.ToArray()).Replace('\u2581', ' '));
                bytes.Clear();
            }
        }
    }

    /// <summary>
    /// Whether most letters are Chinese characters or kana. With automatic detection the model never
    /// says which language it heard, so the text decides, as in Cohere's own processor.
    /// </summary>
    internal static bool IsMostlyChineseOrJapanese(string text)
    {
        var letters = text.EnumerateRunes().Where(Rune.IsLetter).ToArray();
        return 2 * letters.Count(rune => rune.Value is
            (>= 0x4E00 and <= 0x9FFF) or (>= 0x3400 and <= 0x4DBF) or (>= 0x20000 and <= 0x2CEAF) or
            (>= 0xF900 and <= 0xFAFF) or (>= 0x2F800 and <= 0x2FA1F) or (>= 0x3040 and <= 0x30FF) or
            (>= 0x31F0 and <= 0x31FF) or (>= 0xFF66 and <= 0xFF9F)) > letters.Length;
    }

    public void Dispose()
    {
        _runOptions.Dispose();
        _decoder.Dispose();
        _encoder.Dispose();
    }
}
