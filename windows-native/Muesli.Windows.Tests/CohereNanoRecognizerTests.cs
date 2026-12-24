using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Xunit.Abstractions;

namespace Muesli.Windows.Tests;

public sealed class CohereNanoRecognizerTests(ITestOutputHelper output)
{
    private const int Second = CohereNanoRecognizer.SampleRate;

    [Fact]
    public void Byte_pieces_join_into_one_character_and_control_tokens_are_dropped()
    {
        var vocabulary = new CohereNanoVocabulary
        {
            Pieces = ["<pad>", "▁Hi", "▁", "<0xE2>", "<0x82>", "<0xAC>", "5"],
            SpecialIds = [0]
        };

        Assert.Equal("Hi €5", vocabulary.Text([0, 1, 2, 3, 4, 5, 6, 0]));
    }

    [Fact]
    public void Audio_up_to_thirty_seconds_is_one_chunk()
    {
        Assert.Empty(CohereNanoChunker.Split([]));
        Assert.Equal([(0, 30 * Second)], CohereNanoChunker.Split(new float[30 * Second]));
    }

    [Fact]
    public void Long_audio_is_cut_at_the_quietest_point_before_thirty_five_seconds()
    {
        var samples = Enumerable.Repeat(0.5f, 60 * Second).ToArray();
        Array.Clear(samples, 32 * Second, Second / 10);

        Assert.Equal([(0, 32 * Second), (32 * Second, 28 * Second)], CohereNanoChunker.Split(samples));
    }

    [Fact]
    public void Chunks_join_with_a_space_except_between_unspaced_scripts()
    {
        Assert.Equal("One. Two.", CohereNanoChunker.Join(["One.", " ", "Two."]));
        Assert.Equal("今天天气很好。我们走吧。", CohereNanoChunker.Join(["今天天气很好。", "我们走吧。"]));
        Assert.Equal("안녕하세요. 반갑습니다.", CohereNanoChunker.Join(["안녕하세요.", "반갑습니다."]));
    }

    [Fact]
    public void Other_models_keep_their_fixed_windows()
    {
        Assert.Equal([(0, 25), (25, 25), (50, 10)], NativeOfflineAsrClient.FixedChunks(60, 25, 25));
        Assert.Equal([(0, 28), (27, 28)], NativeOfflineAsrClient.FixedChunks(55, 28, 27));
        Assert.Equal([(0, 25)], NativeOfflineAsrClient.FixedChunks(25, 25, 25));
        Assert.Empty(NativeOfflineAsrClient.FixedChunks(0, 25, 25));
    }

    [NanoModelFact]
    public void ExportedGraphsMatchTheOfficialTranscripts()
    {
        var refsPath = Environment.GetEnvironmentVariable("MUESLI_NANO_REFS")!;
        var precision = Environment.GetEnvironmentVariable("MUESLI_NANO_PRECISION") ?? "int8";
        var forcedLanguage = Environment.GetEnvironmentVariable("MUESLI_NANO_LANGUAGE");
        var cuda = precision == "fp16";
        Assert.True(cuda ? NativeSherpaRuntime.IsCudaCapable : NativeSherpaRuntime.IsAvailable, NativeSherpaRuntime.Diagnostic);
        using var options = new SessionOptions();
        if (cuda) CohereNanoRecognizer.UseCuda(options);
        using var recognizer = new CohereNanoRecognizer(
            Environment.GetEnvironmentVariable("MUESLI_NANO_MODEL_DIR")!, precision, options, cuda);

        Assert.Equal("", recognizer.Recognize(new float[Second / 2], ModelLanguageSupport.AutomaticCode).Text);

        using var refs = JsonDocument.Parse(File.ReadAllText(refsPath));
        var root = Path.GetDirectoryName(Path.GetFullPath(refsPath))!;
        int characters = 0, edits = 0;
        double audioSeconds = 0, decodeSeconds = 0;
        foreach (var clip in refs.RootElement.EnumerateArray())
        {
            var chunks = clip.GetProperty("chunks").EnumerateArray().ToArray();
            var audio = chunks.Select(chunk => ReadNpy(Path.Combine(root, chunk.GetProperty("npy").GetString()!))).ToArray();
            var samples = audio.SelectMany(part => part).ToArray();
            var split = CohereNanoChunker.Split(samples);
            Assert.Equal(audio.Select(part => part.Length), split.Select(chunk => chunk.Length));

            for (var index = 0; index < chunks.Length; index++)
            {
                var want = chunks[index].GetProperty("clean").GetProperty("text").GetString()!;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var got = recognizer.Recognize(audio[index], forcedLanguage ?? clip.GetProperty("lang").GetString()!);
                decodeSeconds += clock.Elapsed.TotalSeconds;
                audioSeconds += audio[index].Length / (double)Second;
                Assert.False(got.ReachedTokenLimit);
                var distance = BodhanRecognizerTests.Distance(want, got.Text);
                characters += want.Length;
                edits += distance;
                if (distance > 0) output.WriteLine($"{clip.GetProperty("name").GetString()} #{index}: {distance}/{want.Length}");
            }
        }

        output.WriteLine($"{precision} {forcedLanguage ?? "named"}: {edits}/{characters} character edits, RTF {decodeSeconds / audioSeconds:F4}");
        Assert.True(edits <= characters * 0.005, $"{edits}/{characters} character edits");
    }

    private static float[] ReadNpy(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return MemoryMarshal.Cast<byte, float>(bytes.AsSpan(10 + BitConverter.ToUInt16(bytes, 8))).ToArray();
    }

    private sealed class NanoModelFactAttribute : FactAttribute
    {
        public NanoModelFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("MUESLI_NANO_MODEL_DIR") is null ||
                Environment.GetEnvironmentVariable("MUESLI_NANO_REFS") is null)
            {
                Skip = "Set MUESLI_NANO_MODEL_DIR and MUESLI_NANO_REFS to an exported Cohere Nano model and its reference transcripts.";
            }
        }
    }
}
