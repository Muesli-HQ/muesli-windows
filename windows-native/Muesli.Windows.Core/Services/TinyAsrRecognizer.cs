using System.Globalization;
using System.Numerics.Tensors;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;

namespace Muesli.Windows.Services;

/// <summary>The parts of a pack's config.json that decoding depends on.</summary>
/// <param name="LanguageSlots">Language code to its ID, which is also the position of its vocabulary block.</param>
/// <param name="DecoderHiddenSize">Zero when the decoder keeps no state beyond the last tokens.</param>
/// <param name="FirstBlockAll">Whether every language may also use the first language's block.</param>
/// <param name="LanguageCharacters">Letters that only the given language may write.</param>
internal sealed record TinyAsrConfig(
    string ModelType,
    int MaxAudioSamples,
    IReadOnlyDictionary<string, int> LanguageSlots,
    int SharedVocabSize,
    int LanguageVocabSize,
    int ContextSize,
    int DecoderHiddenSize,
    int BlankIdx,
    int EouIdx,
    int SubsamplingFactor,
    int MaxTokensPerStep,
    bool FirstBlockAll,
    IReadOnlyDictionary<string, string> LanguageCharacters)
{
    public int VocabularySize => SharedVocabSize + LanguageSlots.Count * LanguageVocabSize;

    public static TinyAsrConfig Read(string path)
    {
        var config = JsonSerializer.Deserialize<TinyAsrConfig>(File.ReadAllText(path), new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            RespectRequiredConstructorParameters = true
        });
        return config is { ModelType: "tinyasr", ContextSize: > 0, SubsamplingFactor: > 0, MaxTokensPerStep: > 0 }
            ? config
            : throw new InvalidDataException("The file is not a TinyASR configuration.");
    }

    /// <summary>
    /// The same facts for a sherpa-onnx export, which has one language, described in its graphs' metadata.
    /// Its joiner already rules out other languages' tokens, so the whole vocabulary counts as shared. The
    /// values the metadata leaves out are those of the checkpoints both kinds of export come from.
    /// </summary>
    public static TinyAsrConfig ForSingleLanguage(
        IReadOnlyDictionary<string, string> encoderMetadata, int vocabularySize, int contextSize, int stateSize, bool predictsDurations)
    {
        if (encoderMetadata.GetValueOrDefault("model_type") != "tiny_asr" ||
            encoderMetadata.GetValueOrDefault("language") is not { Length: > 0 } language)
        {
            throw new InvalidDataException("The encoder is not a TinyASR export.");
        }

        return new TinyAsrConfig(
            "tinyasr", MaxAudioSamples: 640_000,
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [language] = 0 },
            SharedVocabSize: vocabularySize, LanguageVocabSize: 0, contextSize, stateSize,
            BlankIdx: 0, EouIdx: 12, SubsamplingFactor: 4, MaxTokensPerStep: predictsDurations ? 5 : 3,
            FirstBlockAll: false, new Dictionary<string, string>());
    }

    /// <summary>
    /// Reads a sherpa-onnx token table: one "symbol ID" line per token, in order. A symbol that several
    /// languages have is written <c>&lt;dup:ja:.&gt;</c> after its first appearance.
    /// </summary>
    public static string[] ReadTokenTable(string path) =>
        [.. File.ReadLines(path).Select((line, index) =>
        {
            var separator = line.LastIndexOf(' ');
            if (separator < 1 || line[(separator + 1)..] != index.ToString(CultureInfo.InvariantCulture))
            {
                throw new InvalidDataException("The TinyASR token table is not in order.");
            }

            var symbol = line[..separator];
            const string repeated = "<dup:";
            return symbol.StartsWith(repeated, StringComparison.Ordinal)
                ? symbol[(symbol.IndexOf(':', repeated.Length) + 1)..^1]
                : symbol;
        })];

    /// <summary>
    /// The tokens the decoder may choose for a language: the shared ones, the language's own block and,
    /// in packs that start with English, the English block, without which English words spoken in Russian
    /// or Ukrainian come out empty. With every block allowed, languages misspell each other's words.
    /// </summary>
    public int[] AllowedTokens(string language, IReadOnlyList<string> tokens)
    {
        if (!LanguageSlots.TryGetValue(language, out var slot))
        {
            throw new InvalidDataException($"This TinyASR pack does not support the language '{language}'.");
        }

        var foreignLetters = string.Concat(LanguageCharacters.Where(entry => entry.Key != language).Select(entry => entry.Value));
        return [.. Enumerable.Range(0, SharedVocabSize)
            .Concat(FirstBlockAll && slot != 0 ? Block(0) : [])
            .Concat(Block(slot))
            .Where(id => tokens[id].AsSpan().IndexOfAny(foreignLetters) < 0)];

        IEnumerable<int> Block(int index) => Enumerable.Range(SharedVocabSize + index * LanguageVocabSize, LanguageVocabSize);
    }
}

/// <summary>A recognized piece, the encoder frame it starts at and how many frames it lasts (0 when unknown).</summary>
internal readonly record struct TinyAsrToken(int Id, int Frame, int Duration);

/// <summary>
/// Runs Telegram's TinyASR on the CPU: filterbank features, one encoder pass, then greedy transducer
/// decoding. Reads sherpa-onnx's exports, which have one language each, and the community export that
/// takes the language as an input. Models of both kinds differ in two more ways, read from their graphs:
/// whether the decoder is recurrent, and whether the model predicts how many frames each step covers.
/// </summary>
internal sealed class TinyAsrRecognizer : IDisposable
{
    private const float SecondsPerFeature = 0.01f;

    // Less than a tenth of a second holds no word.
    private const int MinimumFrames = 10;

    // What a recurrent decoder carries from one token to the next, in either kind of export.
    private static readonly (string Input, string Output)[] DecoderStates = [("h", "h_out"), ("c", "c_out"), ("state", "next_state")];

    private readonly TinyAsrConfig _config;
    private readonly string[] _tokens;
    private readonly Dictionary<string, int[]> _allowedTokens;
    private readonly bool _multilingual;
    private readonly string _featuresName;
    private readonly string _lengthName;
    private readonly string _historyName;
    private readonly (string Input, string Output)[] _states;
    private readonly int _encoderSize;
    private readonly int _durations;
    private readonly bool _separateDurations;
    private readonly RunOptions _runOptions;
    private readonly InferenceSession _encoder;
    private readonly InferenceSession _decoder;
    private readonly InferenceSession _joiner;

    /// <summary>
    /// Scores one encoder frame against the current text. Durations are empty when the model has none.
    /// The spans are read before the next call.
    /// </summary>
    internal delegate void Join(int frame, out ReadOnlySpan<float> logits, out ReadOnlySpan<float> durations);

    public TinyAsrRecognizer(string modelPath, IReadOnlyList<string> requiredFiles, int threads)
    {
        // Only the decoder named by the verified catalog entry is trusted. A cache can also
        // contain the other decoder from an older export.
        var decoder = requiredFiles.Single(file => Path.GetFileName(file) is "decoder.onnx" or "decoder.int8.onnx");
        var decoderPath = Path.Combine(modelPath, decoder);
        var packDirectory = Path.GetDirectoryName(decoderPath)!;
        string FilePath(string name) => Path.Combine(packDirectory, name);

        // Before any ONNX Runtime object exists. No execution provider is appended, so this is CPU only.
        NativeSherpaRuntime.UseLoadedOnnxRuntime();
        using var options = new SessionOptions { IntraOpNumThreads = threads, InterOpNumThreads = 1 };
        _runOptions = new RunOptions();
        try
        {
            _encoder = new InferenceSession(FilePath("encoder.int8.onnx"), options);
            _decoder = new InferenceSession(decoderPath, options);
            _joiner = new InferenceSession(FilePath("joiner.int8.onnx"), options);

            _multilingual = _encoder.InputMetadata.ContainsKey("language_id");
            (_featuresName, _lengthName, _historyName) = _multilingual ? ("features", "features_lens", "tokens") : ("x", "x_lens", "y");
            _states = [.. DecoderStates.Where(state => _decoder.InputMetadata.ContainsKey(state.Input))];
            var stateSize = _states is [var first, ..] ? Require(_decoder.InputMetadata, first.Input) : 0;
            var scores = Require(_joiner.OutputMetadata, "logits");
            if (_multilingual)
            {
                _config = TinyAsrConfig.Read(FilePath("config.json"));
                _tokens = JsonSerializer.Deserialize<string[]>(File.ReadAllText(FilePath("tokens.json"))) ?? [];
                _separateDurations = _joiner.OutputMetadata.ContainsKey("durations");
                _durations = _separateDurations ? Require(_joiner.OutputMetadata, "durations") : 0;
            }
            else
            {
                // One output holds the token scores and, behind them, the duration scores.
                _tokens = TinyAsrConfig.ReadTokenTable(FilePath("tokens.txt"));
                _durations = int.Parse(
                    _joiner.ModelMetadata.CustomMetadataMap.GetValueOrDefault("num_durations", ""), CultureInfo.InvariantCulture);
                _config = TinyAsrConfig.ForSingleLanguage(
                    _encoder.ModelMetadata.CustomMetadataMap, _tokens.Length,
                    Require(_decoder.InputMetadata, _historyName), stateSize, _durations > 0);
            }

            // A different export fails here and not as wrong text.
            if (_tokens.Length != _config.VocabularySize || stateSize != _config.DecoderHiddenSize ||
                scores != _tokens.Length + (_separateDurations ? 0 : _durations))
            {
                throw new InvalidDataException("The TinyASR graphs do not match their vocabulary or configuration.");
            }

            Require(_encoder.InputMetadata, _featuresName, KaldiFbankFeatures.MelBins);
            Require(_decoder.InputMetadata, _historyName, _config.ContextSize);
            _encoderSize = Require(_joiner.InputMetadata, "encoder_out");
            Require(_joiner.InputMetadata, "decoder_out", Require(_decoder.OutputMetadata, "decoder_out"));
            _allowedTokens = _config.LanguageSlots.Keys.ToDictionary(
                language => language, language => _config.AllowedTokens(language, _tokens), StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public int MaximumSamples => _config.MaxAudioSamples;

    /// <summary>
    /// Transcribes one chunk of 16 kHz mono audio, at most <see cref="MaximumSamples"/>. Returns the text
    /// in timed pieces, each with the space before it. Changing between a model's languages needs no
    /// reload: the language is an input of every run.
    /// </summary>
    public IReadOnlyList<TimedWord> Transcribe(ReadOnlySpan<float> samples, string language)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(samples.Length, MaximumSamples);
        if (!_allowedTokens.TryGetValue(language, out var allowed))
        {
            throw new InvalidOperationException($"This TinyASR model does not support the language '{language}'.");
        }

        var features = KaldiFbankFeatures.Compute(samples, out var frames);
        if (frames < MinimumFrames)
        {
            return [];
        }

        using var input = OrtValue.CreateTensorValueFromMemory(features, [1, frames, KaldiFbankFeatures.MelBins]);
        using var length = OrtValue.CreateTensorValueFromMemory(new long[] { frames }, [1]);
        using var slot = OrtValue.CreateTensorValueFromMemory(new long[] { _config.LanguageSlots[language] }, [1]);
        using var encoded = _encoder.Run(
            _runOptions,
            _multilingual ? [_featuresName, _lengthName, "language_id"] : [_featuresName, _lengthName],
            _multilingual ? [input, length, slot] : [input, length],
            ["encoder_out", "encoder_out_lens"]);

        // Not every export declares this size. Warming up checks it before any speech arrives.
        if (encoded[0].GetTensorTypeAndShape().Shape[^1] != _encoderSize)
        {
            throw new InvalidDataException("The TinyASR encoder does not match its joiner.");
        }

        var recognized = Search(encoded[0], (int)encoded[1].GetTensorDataAsSpan<long>()[0], allowed);
        return ToPieces(_tokens, recognized, _config.EouIdx, _config.SubsamplingFactor * SecondsPerFeature);
    }

    private List<TinyAsrToken> Search(OrtValue encoded, int frames, int[] allowed)
    {
        // Every step writes into the same buffers.
        var history = Enumerable.Repeat((long)_config.BlankIdx, _config.ContextSize).ToArray();
        var frameBuffer = new float[_encoderSize];
        var logits = new float[_joiner.OutputMetadata["logits"].Dimensions[^1]];
        var durations = new float[_separateDurations ? _durations : 0];
        var predicted = new float[_decoder.OutputMetadata["decoder_out"].Dimensions[^1]];
        using var historyValue = OrtValue.CreateTensorValueFromMemory(history, [1, history.Length]);
        using var frameValue = OrtValue.CreateTensorValueFromMemory(frameBuffer, [1, frameBuffer.Length]);
        using var predictedValue = OrtValue.CreateTensorValueFromMemory(predicted, [1, predicted.Length]);
        using var logitsValue = OrtValue.CreateTensorValueFromMemory(logits, [1, logits.Length]);
        using var durationsValue = OrtValue.CreateTensorValueFromMemory(durations, [1, durations.Length]);

        using var state = new DecoderState(_decoder, _states);

        string[] decoderInputs = [_historyName, .. _states.Select(item => item.Input)];
        OrtValue[] decoderInputValues = [historyValue, .. state.Current];
        string[] decoderOutputs = ["decoder_out", .. _states.Select(item => item.Output)];
        OrtValue[] decoderOutputValues = [predictedValue, .. state.Next];
        string[] joinerOutputs = _separateDurations ? ["logits", "durations"] : ["logits"];
        OrtValue[] joinerOutputValues = _separateDurations ? [logitsValue, durationsValue] : [logitsValue];

        Predict();
        return GreedySearch(allowed, _config.BlankIdx, _config.MaxTokensPerStep, frames, JoinFrame, token =>
        {
            history.AsSpan(1).CopyTo(history);
            history[^1] = token;
            state.Advance();
            Predict();
        });

        void Predict() => _decoder.Run(_runOptions, decoderInputs, decoderInputValues, decoderOutputs, decoderOutputValues);

        void JoinFrame(int frame, out ReadOnlySpan<float> tokenScores, out ReadOnlySpan<float> durationScores)
        {
            encoded.GetTensorDataAsSpan<float>().Slice(frame * _encoderSize, _encoderSize).CopyTo(frameBuffer);
            _joiner.Run(_runOptions, ["encoder_out", "decoder_out"], [frameValue, predictedValue], joinerOutputs, joinerOutputValues);
            tokenScores = logits.AsSpan(0, _tokens.Length);
            durationScores = _separateDurations ? durations : logits.AsSpan(_tokens.Length);
        }
    }

    /// <summary>
    /// Greedy decoding over the allowed tokens. A blank always moves on. A token moves by its predicted
    /// duration, or stays on its frame when there is none, and a frame never yields more than
    /// <paramref name="maximumPerFrame"/> tokens.
    /// </summary>
    internal static List<TinyAsrToken> GreedySearch(
        int[] allowed, int blank, int maximumPerFrame, int frames, Join join, Action<int> emit)
    {
        var result = new List<TinyAsrToken>();
        var onThisFrame = 0;
        for (var frame = 0; frame < frames;)
        {
            join(frame, out var logits, out var durations);
            var token = allowed[0];
            foreach (var candidate in allowed)
            {
                if (logits[candidate] > logits[token])
                {
                    token = candidate;
                }
            }

            int advance;
            if (token == blank)
            {
                advance = durations.IsEmpty ? 1 : 1 + TensorPrimitives.IndexOfMax(durations[1..]);
            }
            else
            {
                advance = durations.IsEmpty ? 0 : TensorPrimitives.IndexOfMax(durations);
                result.Add(new TinyAsrToken(token, frame, advance));
                emit(token);
                if (++onThisFrame >= maximumPerFrame)
                {
                    advance = Math.Max(1, advance);
                }
            }

            if (advance > 0)
            {
                frame += advance;
                onThisFrame = 0;
            }
        }

        return result;
    }

    /// <summary>
    /// The end-of-utterance marker borrows a real piece's ID, and control pieces such as &lt;unk&gt; are not
    /// speech, so neither becomes text.
    /// </summary>
    internal static List<TimedWord> ToPieces(
        string[] tokens, IEnumerable<TinyAsrToken> recognized, int endOfUtterance, float frameSeconds) =>
        [.. recognized
            .Where(item => item.Id != endOfUtterance && !(tokens[item.Id] is ['<', _, .., '>']))
            .Select(item => new TimedWord(
                tokens[item.Id].Replace('\u2581', ' '), item.Frame * frameSeconds, item.Duration * frameSeconds))];

    /// <summary>Checks and returns a tensor's last dimension.</summary>
    private static int Require(IReadOnlyDictionary<string, NodeMetadata> nodes, string name, int? size = null)
    {
        if (!nodes.TryGetValue(name, out var node) || node.Dimensions is not [.., > 0 and var actual] ||
            (size is not null && actual != size))
        {
            throw new InvalidDataException($"The TinyASR graph does not have the expected '{name}' tensor.");
        }

        return actual;
    }

    public void Dispose()
    {
        _joiner?.Dispose();
        _decoder?.Dispose();
        _encoder?.Dispose();
        _runOptions.Dispose();
    }

    /// <summary>A recurrent decoder's state, zero at first. Empty for a decoder without one.</summary>
    private sealed class DecoderState(InferenceSession decoder, (string Input, string Output)[] names) : IDisposable
    {
        public OrtValue[] Current { get; } = Zeros(decoder, names);
        public OrtValue[] Next { get; } = Zeros(decoder, names);

        public void Advance()
        {
            foreach (var (current, next) in Current.Zip(Next))
            {
                next.GetTensorDataAsSpan<float>().CopyTo(current.GetTensorMutableDataAsSpan<float>());
            }
        }

        public void Dispose()
        {
            foreach (var value in Current.Concat(Next))
            {
                value.Dispose();
            }
        }

        private static OrtValue[] Zeros(InferenceSession decoder, (string Input, string Output)[] names) =>
            [.. names.Select(name =>
            {
                // The only free dimension is the batch.
                var shape = decoder.InputMetadata[name.Input].Dimensions.Select(size => Math.Max(1L, size)).ToArray();
                return OrtValue.CreateTensorValueFromMemory(new float[shape.Aggregate((left, right) => left * right)], shape);
            })];
    }
}
