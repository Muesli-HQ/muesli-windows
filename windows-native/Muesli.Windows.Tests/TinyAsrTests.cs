namespace Muesli.Windows.Tests;

public sealed class TinyAsrTests
{
    // Tokens 0-3 are shared (0 is blank), 4-5 are English, 6-7 Russian and 8-9 Ukrainian.
    private static readonly string[] Vocabulary = ["<blk>", "<unk>", "\u2581", ".", "a", "\u0491", "\u0431", "\u0491", "\u0432", "\u0491"];
    private static readonly TinyAsrConfig Config = new(
        "tinyasr", 640_000, new Dictionary<string, int> { ["en"] = 0, ["ru"] = 1, ["uk"] = 2 },
        SharedVocabSize: 4, LanguageVocabSize: 2, ContextSize: 2, DecoderHiddenSize: 8,
        BlankIdx: 0, EouIdx: 3, SubsamplingFactor: 4, MaxTokensPerStep: 2,
        FirstBlockAll: true, new Dictionary<string, string> { ["uk"] = "\u0491" });

    private const string SharedPack = TranscriptionModelCatalog.TinyAsrRussianUkrainianModelId;

    private static IEnumerable<TranscriptionModelDefinition> Models =>
        TranscriptionModelCatalog.Models.Where(model => model.Kind == NativeAsrModelKind.TinyAsr);

    [Fact]
    public void Every_language_is_offered_once_by_the_model_that_has_it()
    {
        Assert.Equal(
            [
                "de", "en", "es", "fr", "it", "ja", "kk", "ko", "ky", "lo", "lt", "lv", "pt", "ru", "th", "uk", "zh-hans", "zh-hant"
            ],
            ModelLanguageSupport.TinyAsrLanguages.Select(language => language.Code).Order(StringComparer.Ordinal));
        Assert.Equal(18, ModelLanguageSupport.TinyAsrLanguages.Select(language => language.Label).Distinct().Count());
        Assert.All(ModelLanguageSupport.TinyAsrLanguages, language =>
            Assert.Equal(language.Code is "ru" or "uk" ? SharedPack : $"tinyasr-{language.Code}", language.ModelId));
        Assert.Equal(TranscriptionModelCatalog.TinyAsrDefaultModelId, ModelLanguageSupport.TinyAsrLanguages[0].ModelId);

        Assert.All(Models, model =>
        {
            Assert.Equal(model.Language, ModelLanguageSupport.DefaultCodeFor(model));
            // Automatic detection does not exist here, so an old or foreign choice becomes the default.
            Assert.Equal(model.Language, ModelLanguageSupport.Normalize(model, ModelLanguageSupport.AutomaticCode));
        });
        // The shared pack also holds English, which has a model of its own.
        Assert.Equal("ru", ModelLanguageSupport.Normalize(TranscriptionModelCatalog.GetRequired(SharedPack), "en"));
    }

    [Fact]
    public void Models_are_pinned_run_on_the_cpu_and_never_become_the_default()
    {
        Assert.Equal(17, Models.Count());
        // No two languages may download into, or delete, the same folder.
        Assert.Equal(17, Models.Select(model => model.ModelPath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(17, Models.Select(model => model.ArchiveSha256).Distinct().Count());
        Assert.All(Models, model =>
        {
            Assert.Equal(5, model.RequiredFiles.Count);
            Assert.False(TranscriptionProviderPolicy.AutoShouldAttemptGpu(model.Kind));
            Assert.DoesNotContain("int8", $"{model.PickerLabel} {model.Summary} {model.Languages}", StringComparison.OrdinalIgnoreCase);
            Assert.NotEqual(TranscriptionModelCatalog.DefaultModelId, model.Id);
            Assert.NotEqual(TranscriptionModelCatalog.RecommendedModelId, model.Id);
            if (model.Id == SharedPack)
            {
                Assert.True(PinnedModelFileDownloader.IsImmutableSource(model.PinnedFileBaseUrl));
                return;
            }

            // An archive is unpacked into the folder it contains, and its license must come with it.
            Assert.Null(model.PinnedFileBaseUrl);
            Assert.Equal($"https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/{model.DirectoryName}.tar.bz2", model.ArchiveUrl);
            Assert.Contains("LICENSE", model.RequiredFiles);
        });
    }

    [Fact]
    public void Saved_choices_are_kept_when_valid_and_repaired_when_not()
    {
        static MuesliSettings Load(string shared, string? last) => SettingsStore.NormalizeAfterDeserialization(new MuesliSettings
        {
            ModelLanguages = new Dictionary<string, string> { [SharedPack] = shared, ["tinyasr-fr-de"] = "de" },
            TinyAsrModelId = last!
        });

        var kept = Load("UK", "tinyasr-zh-hant");
        Assert.Equal(("uk", "tinyasr-zh-hant"), (kept.ModelLanguages[SharedPack], kept.TinyAsrModelId));
        Assert.DoesNotContain("tinyasr-fr-de", kept.ModelLanguages.Keys);
        Assert.Equal("ru", Load("en", null).ModelLanguages[SharedPack]);
        Assert.All(new[] { null, "", "tinyasr-fr-de", TranscriptionModelCatalog.DefaultModelId },
            invalid => Assert.Equal("tinyasr-en", Load("ru", invalid).TinyAsrModelId));
    }

    [Theory]
    [InlineData("tinyasr-en")]
    [InlineData(SharedPack)]
    public async Task Fails_closed_when_a_model_is_not_downloaded(string id)
    {
        using var directory = new TestDirectory();
        using var client = new NativeOfflineAsrClient(TranscriptionModelCatalog.GetRequired(id) with { DirectoryName = directory.Path });

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.VerifyModelAsync());
        Assert.False(client.IsModelVerified);

        using var stream = new MemoryStream();
        using (var writer = new NAudio.Wave.WaveFileWriter(stream, new NAudio.Wave.WaveFormat(16_000, 16, 1)))
        {
            writer.Write(new byte[32_000], 0, 32_000);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.TranscribeAsync(stream.ToArray(), timeWords: false));
    }

    [Fact]
    public void Configuration_needs_every_value_decoding_uses()
    {
        using var directory = new TestDirectory();
        var path = directory.File("config.json");
        const string complete = """
            {"model_type":"tinyasr","max_audio_samples":640000,"language_slots":{"en":0,"es":1,"it":2,"pt":3},
             "shared_vocab_size":32,"language_vocab_size":1024,"context_size":2,"decoder_hidden_size":0,
             "blank_idx":0,"eou_idx":12,"subsampling_factor":4,"max_tokens_per_step":3,
             "first_block_all":true,"language_characters":{}}
            """;

        File.WriteAllText(path, complete);
        Assert.Equal(4128, TinyAsrConfig.Read(path).VocabularySize);

        File.WriteAllText(path, complete.Replace("\"blank_idx\":0,", ""));
        Assert.Throws<System.Text.Json.JsonException>(() => TinyAsrConfig.Read(path));
        File.WriteAllText(path, complete.Replace("\"tinyasr\"", "\"whisper\""));
        Assert.Throws<InvalidDataException>(() => TinyAsrConfig.Read(path));
    }

    [Fact]
    public void A_language_uses_its_own_tokens_and_never_another_languages_letters()
    {
        Assert.Equal([0, 1, 2, 3, 4], Config.AllowedTokens("en", Vocabulary));
        Assert.Equal([0, 1, 2, 3, 4, 6], Config.AllowedTokens("ru", Vocabulary));
        Assert.Equal([0, 1, 2, 3, 4, 5, 8, 9], Config.AllowedTokens("uk", Vocabulary));
        Assert.Equal([0, 1, 2, 3, 6], (Config with { FirstBlockAll = false }).AllowedTokens("ru", Vocabulary));
        Assert.Throws<InvalidDataException>(() => Config.AllowedTokens("de", Vocabulary));
    }

    [Fact]
    public void Tokens_outside_the_language_are_not_recognized()
    {
        float[] scores = [0, 1, 0, 0, 2, 0, 9, 0, 0, 0];

        var tokens = Decode([0, 1, 2, 3, 4], frames: 1, [], [], (scores, [0, 1]));

        Assert.Equal(4, Assert.Single(tokens).Id);
    }

    [Fact]
    public void Durations_move_through_the_audio_and_a_blank_always_advances()
    {
        var emitted = new List<int>();
        var visited = new List<int>();

        var tokens = Decode(AllTokens, frames: 5, emitted, visited,
            (Token(0), [9, 1, 0]),  // blank: staying put is not allowed, so one frame
            (Token(4), [9, 0, 0]),  // a token may stay on its frame
            (Token(3), [0, 0, 9]),  // the end marker still informs the predictor
            (Token(0), [0, 0, 9]));

        Assert.Equal([0, 1, 1, 3], visited);
        Assert.Equal([new(4, 1, 0), new(3, 1, 2)], tokens);
        Assert.Equal([4, 3], emitted);
    }

    [Fact]
    public void Without_durations_only_a_blank_or_the_token_limit_moves_on()
    {
        var visited = new List<int>();

        var tokens = Decode(AllTokens, frames: 3, [], visited,
            (Token(4), []), (Token(0), []),                  // one token, then the next frame
            (Token(5), []), (Token(4), []),                  // two tokens: the limit
            (Token(0), []));

        Assert.Equal([0, 0, 1, 1, 2], visited);
        Assert.Equal([new(4, 0, 0), new(5, 1, 0), new(4, 1, 0)], tokens);
    }

    [Fact]
    public void Pieces_become_timed_text_without_control_tokens()
    {
        string[] vocabulary = ["<blk>", "\u2581Hel", "lo", "\"", "<unk>", "<"];

        var pieces = TinyAsrRecognizer.ToPieces(
            vocabulary, [new(1, 5, 2), new(2, 7, 1), new(3, 8, 1), new(4, 9, 1), new(5, 10, 1)], endOfUtterance: 3, 0.04f);

        Assert.Equal([" Hel", "lo", "<"], pieces.Select(piece => piece.Text));
        Assert.Equal(0.2f, pieces[0].Start, 3);
        Assert.Equal(0.08f, pieces[0].Duration, 3);
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(4000)]
    public void Features_put_a_tone_in_the_matching_mel_bin(double hz)
    {
        var samples = Enumerable.Range(0, 16_000).Select(i => 0.5f * (float)Math.Sin(2 * Math.PI * hz * i / 16_000)).ToArray();

        var features = KaldiFbankFeatures.Compute(samples, out var frames);

        static double Mel(double value) => 1127 * Math.Log(1 + value / 700);
        var expected = (int)Math.Round((Mel(hz) - Mel(20)) / ((Mel(7600) - Mel(20)) / 81) - 1);
        var middle = features.AsSpan(50 * KaldiFbankFeatures.MelBins, KaldiFbankFeatures.MelBins).ToArray();
        Assert.Equal(100, frames);
        Assert.InRange(Array.IndexOf(middle, middle.Max()), expected - 1, expected + 1);
    }

    [Fact]
    public void Features_ignore_a_constant_offset_and_accept_very_short_audio()
    {
        var floor = MathF.Log(MathF.Pow(2, -23));

        Assert.All(KaldiFbankFeatures.Compute(Enumerable.Repeat(0.25f, 1_600).ToArray(), out _),
            value => Assert.Equal(floor, value, 3));
        Assert.All(KaldiFbankFeatures.Compute([0.5f, .. new float[99]], out var frames), value => Assert.True(float.IsFinite(value)));
        Assert.Equal(1, frames);
        Assert.Empty(KaldiFbankFeatures.Compute([], out _));
    }

    /// <summary>Real ONNX sessions over tiny graphs: both export formats, both kinds of decoder, with and without durations.</summary>
    [Theory]
    [InlineData(false, 5)]
    [InlineData(false, 0)]
    [InlineData(true, 5)]
    [InlineData(true, 0)]
    public void Both_export_formats_decode_the_same_way(bool recurrent, int durations)
    {
        using var single = new TestDirectory();
        using var shared = new TestDirectory();
        TinyAsrGraphs.WriteSingleLanguage(single.Path, "zh-Hans", recurrent, durations);
        TinyAsrGraphs.WriteMultilingual(shared.Path, recurrent, durations);
        var samples = new float[16_000];

        var decoder = recurrent ? "decoder.onnx" : "decoder.int8.onnx";
        using var official = new TinyAsrRecognizer(single.Path, [decoder], 1);
        using var community = new TinyAsrRecognizer(shared.Path, ["decoder.int8.onnx"], 1);
        // The second run must not continue from the first one's text or state.
        for (var run = 0; run < 2; run++)
        {
            Check(official.Transcribe(samples, "zh-hans"));
            Check(community.Transcribe(samples, run == 0 ? "ru" : "uk"));
        }

        // A model never answers for a language it does not have.
        Assert.ThrowsAny<Exception>(() => official.Transcribe(samples, "en"));
        Assert.ThrowsAny<Exception>(() => community.Transcribe(samples, "en"));

        void Check(IReadOnlyList<TimedWord> pieces)
        {
            Assert.Equal("Hello.", string.Concat(pieces.Select(piece => piece.Text)).Trim());
            Assert.Equal(durations > 0 ? [0f, 0.08f, 0.16f] : [0f, 0f, 0f], pieces.Select(piece => MathF.Round(piece.Start, 2)));
        }
    }

    [Fact]
    public void A_stale_decoder_cannot_override_the_verified_one()
    {
        using var directory = new TestDirectory();
        TinyAsrGraphs.WriteSingleLanguage(directory.Path, "fr", recurrent: true, durations: 5);
        File.WriteAllText(directory.File("decoder.int8.onnx"), "unrelated file");

        var model = TranscriptionModelCatalog.GetRequired("tinyasr-fr");
        using var recognizer = new TinyAsrRecognizer(directory.Path, model.RequiredFiles, 1);
        Assert.NotEmpty(recognizer.Transcribe(new float[16_000], "fr"));
    }

    [Fact]
    public void A_graph_that_does_not_match_its_description_is_refused()
    {
        using var wrongDurations = new TestDirectory();
        TinyAsrGraphs.WriteSingleLanguage(wrongDurations.Path, "ja", recurrent: false, durations: 5, declaredDurations: 4);
        Assert.Throws<InvalidDataException>(() => new TinyAsrRecognizer(wrongDurations.Path, ["decoder.int8.onnx"], 1));
    }

    [Fact]
    public void A_token_table_gives_every_repeated_symbol_its_own_text_back()
    {
        using var directory = new TestDirectory();
        var path = directory.File("tokens.txt");
        File.WriteAllLines(path, ["<blk> 0", "\u2581a 1", "<dup:ja:.> 2", "<dup:de::> 3", "<dup:ko:<unk>> 4", "> 5"]);
        Assert.Equal(["<blk>", "\u2581a", ".", ":", "<unk>", ">"], TinyAsrConfig.ReadTokenTable(path));

        File.WriteAllLines(path, ["<blk> 0", "a 2"]);
        Assert.Throws<InvalidDataException>(() => TinyAsrConfig.ReadTokenTable(path));
    }

    private static readonly int[] AllTokens = [.. Enumerable.Range(0, Vocabulary.Length)];

    /// <summary>Scores where one token clearly wins.</summary>
    private static float[] Token(int id) => [.. AllTokens.Select(i => i == id ? 5f : 0f)];

    private static List<TinyAsrToken> Decode(
        int[] allowed, int frames, List<int> emitted, List<int> visited, params (float[] Logits, float[] Durations)[] steps)
    {
        return TinyAsrRecognizer.GreedySearch(allowed, Config.BlankIdx, Config.MaxTokensPerStep, frames, Join, emitted.Add);

        void Join(int frame, out ReadOnlySpan<float> logits, out ReadOnlySpan<float> durations)
        {
            var step = steps[visited.Count];
            visited.Add(frame);
            logits = step.Logits;
            durations = step.Durations;
        }
    }
}
