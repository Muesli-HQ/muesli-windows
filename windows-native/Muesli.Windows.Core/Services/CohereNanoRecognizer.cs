using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.ML.OnnxRuntime;

namespace Muesli.Windows.Services;

public sealed record CohereNanoRecognition(string Text, bool ReachedTokenLimit);

public sealed class CohereNanoRecognizer : IDisposable
{
    public const int SampleRate = 16000;
    private const int Layers = 4;
    private const int Heads = 4;
    private const int HeadSize = 128;
    private const int CacheRow = Layers * Heads * HeadSize;
    private const int MinimumTokens = 32;
    private const int TokensPerSecond = 12;

    private readonly InferenceSession _encoder;
    private readonly InferenceSession _decoder;
    private readonly CohereNanoVocabulary _vocabulary;
    private readonly RunOptions _run = new();
    private readonly OrtMemoryInfo? _gpuMemory;

    public CohereNanoRecognizer(string modelDirectory, string precision, SessionOptions options, bool usesCuda)
    {
        _vocabulary = CohereNanoVocabulary.Load(Path.Combine(modelDirectory, "tokenizer.json"));
        _encoder = new InferenceSession(Path.Combine(modelDirectory, $"encoder.{precision}.onnx"), options);
        try
        {
            _decoder = new InferenceSession(Path.Combine(modelDirectory, $"decoder.{precision}.onnx"), options);
        }
        catch
        {
            GpuDeviceHealth.Shared.Release(_encoder, usesCuda);
            throw;
        }

        if (usesCuda)
        {
            _gpuMemory = new OrtMemoryInfo("Cuda", OrtAllocatorType.ArenaAllocator, 0, OrtMemType.Default);
        }
    }

    public static void UseCuda(SessionOptions options)
    {
        BodhanRecognizer.AppendCuda(options);
        options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
    }

    public CohereNanoRecognition Recognize(float[] samples, string language)
    {
        var prompt = _vocabulary.Prompt(language);
        var audio = BodhanRecognizer.PadToOneSecond(samples);
        using var audioValue = OrtValue.CreateTensorValueFromMemory(audio, [1, audio.Length]);
        using var encoded = Encode(audioValue);
        var limit = Math.Max(MinimumTokens, audio.Length * TokensPerSecond / SampleRate);
        var (tokens, finished) = Decode(prompt, encoded[0], encoded[1], limit);
        return new CohereNanoRecognition(_vocabulary.Text(tokens), !finished);
    }

    private IDisposableReadOnlyCollection<OrtValue> Encode(OrtValue audio)
    {
        if (_gpuMemory is null) return _encoder.Run(_run, ["audio"], [audio], ["cross_k", "cross_v"]);
        using var binding = _encoder.CreateIoBinding();
        binding.BindInput("audio", audio);
        binding.BindOutputToDevice("cross_k", _gpuMemory);
        binding.BindOutputToDevice("cross_v", _gpuMemory);
        return _encoder.RunWithBoundResults(_run, binding);
    }

    private (List<int> Tokens, bool Finished) Decode(int[] prompt, OrtValue crossK, OrtValue crossV, int limit)
    {
        var pastK = new float[(prompt.Length + limit) * CacheRow];
        var pastV = new float[pastK.Length];
        var tokens = new List<int>();
        var input = prompt;
        var past = 0;
        while (tokens.Count < limit)
        {
            int next;
            using (var step = Step(input, pastK, pastV, past, crossK, crossV))
            {
                step[1].GetTensorDataAsSpan<float>().CopyTo(pastK.AsSpan(past * CacheRow));
                step[2].GetTensorDataAsSpan<float>().CopyTo(pastV.AsSpan(past * CacheRow));
                next = BodhanRecognizer.ArgMax(step[0].GetTensorDataAsSpan<float>());
            }

            past += input.Length;
            if (next == _vocabulary.EosId || next == _vocabulary.PadId) return (tokens, true);
            tokens.Add(next);
            input = [next];
        }

        return (tokens, false);
    }

    private IDisposableReadOnlyCollection<OrtValue> Step(
        int[] input, float[] pastK, float[] pastV, int past, OrtValue crossK, OrtValue crossV)
    {
        var ids = Array.ConvertAll(input, id => (long)id);
        using var idsValue = OrtValue.CreateTensorValueFromMemory(ids, [1, ids.Length]);
        long[] cacheShape = [past, Layers, Heads, HeadSize];
        using var kValue = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, pastK.AsMemory(0, past * CacheRow), cacheShape);
        using var vValue = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, pastV.AsMemory(0, past * CacheRow), cacheShape);
        return _decoder.Run(
            _run,
            ["input_ids", "past_k", "past_v", "cross_k", "cross_v"],
            [idsValue, kValue, vValue, crossK, crossV],
            ["logits", "new_k", "new_v"]);
    }

    public void Dispose()
    {
        _encoder.Dispose();
        _decoder.Dispose();
        _gpuMemory?.Dispose();
        _run.Dispose();
    }
}

public static class CohereNanoChunker
{
    private const int SinglePassSamples = 30 * CohereNanoRecognizer.SampleRate;
    public const int MaximumSeconds = 35;
    private const int MaximumSamples = MaximumSeconds * CohereNanoRecognizer.SampleRate;
    private const int SearchSamples = 5 * CohereNanoRecognizer.SampleRate;
    private const int EnergyWindow = CohereNanoRecognizer.SampleRate / 10;

    public static IReadOnlyList<(int Start, int Length)> Split(ReadOnlySpan<float> samples) =>
        Split(samples, SinglePassSamples, MaximumSamples);

    public static IReadOnlyList<(int Start, int Length)> Split(ReadOnlySpan<float> samples, int singlePassSamples, int maximumSamples)
    {
        if (samples.Length <= singlePassSamples) return samples.IsEmpty ? [] : [(0, samples.Length)];
        var chunks = new List<(int Start, int Length)>();
        var start = 0;
        while (start + maximumSamples < samples.Length)
        {
            var searchStart = start + maximumSamples - SearchSamples;
            var split = searchStart + QuietestWindow(samples.Slice(searchStart, SearchSamples));
            chunks.Add((start, split - start));
            start = split;
        }

        chunks.Add((start, samples.Length - start));
        return chunks;
    }

    private static int QuietestWindow(ReadOnlySpan<float> region)
    {
        var quietest = 0;
        var lowest = double.PositiveInfinity;
        for (var offset = 0; offset < region.Length - EnergyWindow; offset += EnergyWindow)
        {
            var energy = 0.0;
            foreach (var sample in region.Slice(offset, EnergyWindow)) energy += (double)sample * sample;
            if (energy >= lowest) continue;
            lowest = energy;
            quietest = offset;
        }

        return quietest;
    }

    public static string Join(IEnumerable<string> texts)
    {
        var joined = new StringBuilder();
        foreach (var text in texts.Where(text => !string.IsNullOrWhiteSpace(text)))
        {
            if (joined.Length > 0 && !(IsUnspacedScript(joined[^1]) && IsUnspacedScript(text[0]))) joined.Append(' ');
            joined.Append(text);
        }

        return joined.ToString();
    }

    private static bool IsUnspacedScript(char character) =>
        character is >= '\u3000' and <= '\u30FF' or >= '\u3400' and <= '\u9FFF' or >= '\uFF00' and <= '\uFFEF';
}

internal sealed class CohereNanoVocabulary
{
    private const string CleanMode = "clean";

    [JsonPropertyName("pieces")] public string[] Pieces { get; init; } = [];
    [JsonPropertyName("special_ids")] public HashSet<int> SpecialIds { get; init; } = [];
    [JsonPropertyName("eos_id")] public int EosId { get; init; }
    [JsonPropertyName("pad_id")] public int PadId { get; init; }
    [JsonPropertyName("prompt_head")] public int[] PromptHead { get; init; } = [];
    [JsonPropertyName("modes")] public Dictionary<string, int> Modes { get; init; } = [];
    [JsonPropertyName("language_tokens")] public Dictionary<string, int> LanguageTokens { get; init; } = [];

    public static CohereNanoVocabulary Load(string path)
    {
        var vocabulary = JsonSerializer.Deserialize<CohereNanoVocabulary>(File.ReadAllText(path))
            ?? throw new InvalidDataException("Cohere Nano's tokenizer.json is empty.");
        if (vocabulary.Pieces.Length == 0 || vocabulary.SpecialIds.Count == 0 || vocabulary.PromptHead.Length == 0 ||
            !vocabulary.Modes.ContainsKey(CleanMode) || !vocabulary.LanguageTokens.ContainsKey(ModelLanguageSupport.AutomaticCode))
        {
            throw new InvalidDataException("Cohere Nano's tokenizer.json is invalid.");
        }

        return vocabulary;
    }

    public int[] Prompt(string language) => LanguageTokens.TryGetValue(language, out var token)
        ? [.. PromptHead, Modes[CleanMode], token]
        : throw new ArgumentException($"Cohere Nano does not support the language '{language}'.", nameof(language));

    public string Text(IEnumerable<int> tokens)
    {
        var bytes = new List<byte>();
        foreach (var token in tokens.Where(token => token < Pieces.Length && !SpecialIds.Contains(token)))
        {
            var piece = Pieces[token];
            if (piece.Length == 6 && piece.StartsWith("<0x", StringComparison.Ordinal))
            {
                bytes.Add(Convert.ToByte(piece[3..5], 16));
            }
            else
            {
                bytes.AddRange(Encoding.UTF8.GetBytes(piece.Replace('▁', ' ')));
            }
        }

        return Encoding.UTF8.GetString([.. bytes]).Trim();
    }
}
