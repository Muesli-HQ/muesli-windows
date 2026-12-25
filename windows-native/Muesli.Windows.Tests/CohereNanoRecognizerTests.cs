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
    public void Other_models_are_cut_at_a_quiet_point_inside_twenty_five_seconds()
    {
        var samples = Enumerable.Repeat(0.5f, 40 * Second).ToArray();
        Array.Clear(samples, 22 * Second, Second / 10);
        var limit = NativeOfflineAsrClient.MaxChunkSeconds * Second;

        Assert.Equal([(0, 22 * Second), (22 * Second, 18 * Second)], CohereNanoChunker.Split(samples, limit, limit));
        Assert.Equal([(0, limit)], CohereNanoChunker.Split(new float[limit], limit, limit));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(79)]
    [InlineData(1_599)]
    public void A_few_samples_past_the_limit_never_become_a_piece_of_their_own(int extra)
    {
        var limit = NativeOfflineAsrClient.MaxChunkSeconds * Second;
        var samples = Enumerable.Repeat(0.5f, limit + extra).ToArray();

        var pieces = CohereNanoChunker.Split(samples, limit, limit);

        Assert.Equal(samples.Length, pieces.Sum(piece => piece.Length));
        Assert.All(pieces, piece => Assert.InRange(piece.Length, NativeOfflineAsrClient.ShortestClipSamples, limit));
    }

    [Fact]
    public void Bodhan_windows_overlap()
    {
        Assert.Equal([(0, 28), (27, 28)], NativeOfflineAsrClient.OverlappingChunks(55, 28, 27));
        Assert.Equal([(0, 25)], NativeOfflineAsrClient.OverlappingChunks(25, 25, 25));
        Assert.Empty(NativeOfflineAsrClient.OverlappingChunks(0, 25, 25));
    }

    [Theory]
    [InlineData(".", "")]
    [InlineData(" ?? ", "")]
    [InlineData(null, "")]
    [InlineData(" Yes. ", "Yes.")]
    [InlineData("5", "5")]
    [InlineData("好", "好")]
    public void Punctuation_alone_counts_as_nothing_heard(string? recognized, string expected) =>
        Assert.Equal(expected, NativeOfflineAsrClient.SpokenText(recognized));

    [Fact]
    public void Short_live_clips_are_padded_only_for_SenseVoice()
    {
        var clip = Enumerable.Repeat(0.5f, 800).ToArray();

        var padded = NativeOfflineAsrClient.PreviewClip(NativeAsrModelKind.SenseVoice, clip);

        Assert.Equal(3_200, padded.Length);
        Assert.Equal(clip, padded[..800]);
        Assert.All(padded[800..], sample => Assert.Equal(0, sample));
        Assert.Same(clip, NativeOfflineAsrClient.PreviewClip(NativeAsrModelKind.Whisper, clip));
        Assert.Empty(NativeOfflineAsrClient.PreviewClip(NativeAsrModelKind.SenseVoice, []));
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
