namespace Muesli.Windows.Tests;

public sealed class CohereTranscribe2Tests
{
    private static TranscriptionModelDefinition Model => TranscriptionModelCatalog.GetRequired("cohere-transcribe-2-nano-q4");

    [Fact]
    public void Offers_automatic_detection_first_then_the_fourteen_languages()
    {
        var options = ModelLanguageSupport.OptionsFor(Model);

        Assert.Equal(15, options.Count);
        Assert.Equal(ModelLanguageSupport.AutomaticCode, ModelLanguageSupport.DefaultCodeFor(Model));
        Assert.Equal("ja", ModelLanguageSupport.Normalize(Model, "JA"));
    }

    [Fact]
    public void Downloads_from_an_immutable_revision_and_never_attempts_a_gpu()
    {
        Assert.True(PinnedModelFileDownloader.IsImmutableSource(Model.PinnedFileBaseUrl));
        Assert.False(TranscriptionProviderPolicy.AutoShouldAttemptGpu(Model.Kind));
    }

    [Fact]
    public async Task Fails_closed_when_the_model_is_not_downloaded()
    {
        var missing = Model with { DirectoryName = $"missing-{Guid.NewGuid():N}" };
        using var client = new NativeOfflineAsrClient(missing);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.TranscribeAsync(SilentWav(), timeWords: false));
    }

    [Theory]
    [InlineData("en", "<|en|>")]
    [InlineData("auto", "<|unklang|>")]
    public void Prompt_ends_with_the_requested_language(string language, string expected)
    {
        string[] tokens =
            ["▁", "<|startofcontext|>", "<|startoftranscript|>", "<|pnc|>", "<|verbatim|>", "<|en|>", "<|unklang|>"];

        var prompt = CohereTranscribe2Recognizer.BuildPrompt(tokens, language);

        Assert.Equal([0, 1, 2, 3, 4, Array.IndexOf(tokens, expected)], prompt);
        Assert.Throws<InvalidDataException>(() => CohereTranscribe2Recognizer.BuildPrompt(tokens, "ru"));
    }

    [Fact]
    public void Text_joins_pieces_rebuilds_characters_from_bytes_and_drops_control_tokens()
    {
        string[] tokens = ["▁Hello", ",", "▁", "<0xE4>", "<0xBD>", "<0xA0>", "<|en|>", "lo"];

        Assert.Equal("Hello, 你lo", CohereTranscribe2Recognizer.DecodeText(tokens, [6, 0, 1, 2, 3, 4, 5, 7]));
    }

    [Fact]
    public void Words_keep_their_spaces_and_split_into_pieces_only_without_spaces()
    {
        string[] tokens = ["▁Hello", ",", "▁", "<0xE4>", "<0xBD>", "<0xA0>", "<|en|>", "lo"];
        int[] ids = [6, 0, 1, 2, 3, 4, 5, 7];

        Assert.Equal([" Hello,", " 你lo"], CohereTranscribe2Recognizer.SplitWords(tokens, ids, wordPerToken: false));
        Assert.Equal([" Hello", ",", " ", "你", "lo"], CohereTranscribe2Recognizer.SplitWords(tokens, ids, wordPerToken: true));
    }

    [Theory]
    [InlineData("これはテストです。", true)]
    [InlineData("我用 iPhone 打电话。", false)]
    [InlineData("我用手机打电话给你 OK", true)]
    [InlineData("안녕하세요", false)]
    [InlineData("Hello", false)]
    [InlineData("123.", false)]
    public void Only_chinese_and_japanese_are_timed_piece_by_piece(string text, bool expected)
    {
        Assert.Equal(expected, CohereTranscribe2Recognizer.IsMostlyChineseOrJapanese(text));
    }

    [Theory]
    [InlineData(" It’s,", "its")]
    [InlineData(" 3.5%", "3.5")]
    [InlineData(" U.S.", "us")]
    [InlineData(" Straße", "strasse")]
    [InlineData(" λόγος;", "λόγοσ")]
    [InlineData(" ﬁne", "fine")]
    [InlineData(" —", "")]
    public void Words_are_normalized_like_the_alignment_tokenizer(string word, string expected)
    {
        Assert.Equal(expected, CohereWordAligner.Normalize(word));
    }

    [Fact]
    public void Words_are_timed_where_their_labels_score_and_punctuation_joins_its_neighbour()
    {
        using var directory = new TestDirectory();
        var tokenizer = directory.File("tokenizer.json");
        File.WriteAllText(tokenizer, """
            {"model":{"vocab":{"<0xC3>":0,"<0xA9>":1,"a":2,"b":3,"▁a":4,"never":5,"▁":6},"merges":[["▁","a"]]}}
            """);
        var aligner = new CohereWordAligner(tokenizer);
        Assert.Equal([4, 3], aligner.Labels(" A-b"));
        Assert.Equal([6, 0, 1], aligner.Labels("é"));

        // Label 5 outscores everything in every frame, as unused tokens do in the real model.
        var scores = Scores(10, 7, (2, 4), (3, 3), (7, 0), (8, 1));
        var words = aligner.Align([" —", " a", "b", ",", " é"], scores, 7);

        Assert.NotNull(words);
        Assert.Equal([" — a", "b,", " é"], words.Select(word => word.Text));
        Assert.Equal([0.16f, 0.24f, 0.56f], words.Select(word => word.Start), (a, b) => Math.Abs(a - b) < 0.001f);
        Assert.Equal([0.08f, 0.08f, 0.16f], words.Select(word => word.Duration), (a, b) => Math.Abs(a - b) < 0.001f);

        Assert.Null(aligner.Align([" —"], scores, 7));
        Assert.Null(aligner.Align([.. Enumerable.Repeat(" a", 30)], scores, 7));
    }

    [Fact]
    public void Labels_stay_in_order_and_a_repeated_label_needs_a_gap()
    {
        const int labels = 3;
        var scores = Scores(6, labels, (1, 0), (2, 0), (4, 0), (5, 1));

        Assert.Equal([(1, 2), (4, 4), (5, 5)], CohereWordAligner.PlaceLabels([0, 0, 1], scores, labels)!);
        // Three equal labels need five frames; four hold them only when each frame is counted twice.
        Assert.Null(CohereWordAligner.PlaceLabels([0, 0, 0], scores.AsSpan(0, 4 * labels), labels));
        Assert.NotNull(CohereWordAligner.PlaceLabels([0, 0, 0], scores.AsSpan(0, 4 * labels), labels, split: 2));
        Assert.Null(CohereWordAligner.PlaceLabels([], scores, labels));
    }

    [Fact]
    public void A_label_stranded_in_the_silence_does_not_stretch_its_word()
    {
        Assert.Equal((96, 97), CohereWordAligner.WithoutStrayLabels([(70, 70), (96, 97)], 6));
        Assert.Equal((10, 13), CohereWordAligner.WithoutStrayLabels([(10, 10), (12, 13), (40, 40)], 6));
        Assert.Equal((10, 17), CohereWordAligner.WithoutStrayLabels([(10, 10), (17, 17)], 6));
        Assert.Equal((5, 5), CohereWordAligner.WithoutStrayLabels([(5, 5)], 6));
    }

    /// <summary>Frames where the blank (the last label) wins except at the given places.</summary>
    private static float[] Scores(int frames, int labels, params (int Frame, int Label)[] spoken)
    {
        var scores = Enumerable.Repeat(-20f, frames * labels).ToArray();
        for (var frame = 0; frame < frames; frame++)
        {
            scores[frame * labels + labels - 1] = spoken.Any(item => item.Frame == frame) ? -10 : 0;
            if (labels > 5)
            {
                scores[frame * labels + 5] = 50;
            }
        }

        foreach (var (frame, label) in spoken)
        {
            scores[frame * labels + label] = 0;
        }

        return scores;
    }

    [Fact]
    public void Features_put_a_tone_in_the_matching_mel_bin()
    {
        // 1 kHz for the second half only, so per-bin normalization keeps the contrast over time.
        var samples = new float[32_000];
        for (var i = 16_000; i < samples.Length; i++)
        {
            samples[i] = 0.5f * MathF.Sin(2 * MathF.PI * 1000 * i / 16_000);
        }

        var features = NemoLogMelFeatures.Compute(samples, out var frames);

        Assert.Equal(200, frames);
        Assert.Equal(200 * NemoLogMelFeatures.MelBins, features.Length);
        // Slaney mel: 1 kHz is mel 15 of 45.245, so the 130 band edges put it at bin 42 (from 0).
        Assert.True(features[150 * NemoLogMelFeatures.MelBins + 42] > 0.9f);
        Assert.True(features[50 * NemoLogMelFeatures.MelBins + 42] < -0.9f);
    }

    [Fact]
    public void Silent_audio_has_no_features_to_hallucinate_from()
    {
        Assert.All(NemoLogMelFeatures.Compute(new float[16_000], out _), value => Assert.Equal(0f, value));
        Assert.Empty(NemoLogMelFeatures.Compute(new float[100], out var frames));
        Assert.Equal(0, frames);
    }

    [Fact]
    public void Long_audio_is_split_at_the_quietest_moment_near_the_limit()
    {
        const int maximum = 25 * 16_000;
        var samples = Enumerable.Repeat(0.2f, maximum * 2).ToArray();
        Array.Clear(samples, 22 * 16_000, 1_600);

        Assert.Equal((0, 22 * 16_000), CohereNanoChunker.Split(samples, maximum, maximum)[0]);
        Assert.Equal([(0, 1_000)], CohereNanoChunker.Split(samples.AsSpan(0, 1_000), maximum, maximum));
        // Evenly loud audio still makes progress and never exceeds the limit.
        var even = CohereNanoChunker.Split(Enumerable.Repeat(0.2f, maximum * 2).ToArray(), maximum, maximum);
        Assert.All(even.SkipLast(1), piece => Assert.InRange(piece.Length, maximum - 80_000, maximum));
        Assert.InRange(even[^1].Length, 1, maximum);
    }

    /// <summary>
    /// Real inference through the shipping client. Point MUESLI_COHERE2_FIXTURES at a folder holding
    /// Cohere's published <c>tests</c> folder contents, with the model already downloaded.
    /// </summary>
    [QualificationFact("MUESLI_COHERE2_FIXTURES")]
    public async Task Transcribes_a_published_clip_on_the_cpu()
    {
        var clip = Path.Combine(
            Environment.GetEnvironmentVariable("MUESLI_COHERE2_FIXTURES")!, "audio", "en_us-1671__row_000110.wav");
        using var client = new NativeOfflineAsrClient(Model);

        // Selecting the model loads it and runs it once; a second call finds it warm already.
        var warmed = await client.InitializeAsync();
        Assert.Matches(@"Warm-up inference ms: [1-9]\d*", warmed.Diagnostic);
        Assert.Contains("Model instance reused: True", (await client.InitializeAsync()).Diagnostic, StringComparison.Ordinal);

        var audio = await File.ReadAllBytesAsync(clip);
        var first = await client.TranscribeAsync(audio, timeWords: false);
        // The title of an import is its file name, so it must not decide whether words are timed.
        var second = await client.TranscribeFileAsync("Dictation", clip);
        // A piece of a meeting, transcribed while it is recorded.
        var meeting = await client.TranscribeAsync(audio, timeWords: true);

        Assert.Contains("FBI", first.Text, StringComparison.Ordinal);
        Assert.Contains("Backend: cpu", first.Diagnostic, StringComparison.Ordinal);
        Assert.Contains("Model instance reused: True", second.Diagnostic, StringComparison.Ordinal);

        // A recording's sentence starts with its first word (0.47 s in Cohere's reference), not at zero.
        Assert.Contains("token-aligned", second.Diagnostic, StringComparison.Ordinal);
        Assert.InRange(second.Segments![0].StartMs, 370, 570);
        Assert.Contains("token-aligned", meeting.Diagnostic, StringComparison.Ordinal);
        Assert.InRange(meeting.Segments![0].StartMs, 370, 570);
        Assert.Equal(first.Text, string.Join(" ", second.Segments!.Select(segment => segment.Text)));
        Assert.DoesNotContain("token-aligned", first.Diagnostic, StringComparison.Ordinal);
    }

    /// <summary>Set MUESLI_SILERO_VAD to the folder holding silero_vad.onnx, as well as the clips above.</summary>
    [QualificationFact("MUESLI_SILERO_VAD")]
    public void Key_clicks_are_silent_and_a_quiet_word_is_not()
    {
        using var detector = ShortSpeechCheck.Load(
            Path.Combine(Environment.GetEnvironmentVariable("MUESLI_SILERO_VAD")!, "silero_vad.onnx"));
        var random = new Random(1);
        var clicks = new float[8_000];
        for (var i = 0; i < clicks.Length; i++)
        {
            clicks[i] = (float)((random.NextDouble() * 2 - 1) * (i % 3_200 < 160 ? 0.3 : 0.0003));
        }

        using var reader = new NAudio.Wave.WaveFileReader(Path.Combine(
            Environment.GetEnvironmentVariable("MUESLI_COHERE2_FIXTURES")!, "audio", "en_us-1671__row_000110.wav"));
        var speech = new float[reader.SampleCount];
        _ = NAudio.Wave.WaveExtensionMethods.ToSampleProvider(reader).Read(speech, 0, speech.Length);
        var word = speech.AsSpan(32_000, 16_000).ToArray().Select(sample => sample * 0.01f).ToArray();

        Assert.False(ShortSpeechCheck.HasSpeech(detector, clicks));
        Assert.True(ShortSpeechCheck.HasSpeech(detector, word));
        Assert.False(ShortSpeechCheck.HasSpeech(detector, new float[8_000]));
    }

    [Fact]
    public void Audio_is_transcribed_whenever_the_speech_check_is_not_ready()
    {
        using var check = new ShortSpeechCheck();

        Assert.False(check.IsKnownToBeSilent(new float[8_000]));
    }

    private static byte[] SilentWav()
    {
        using var stream = new MemoryStream();
        using (var writer = new NAudio.Wave.WaveFileWriter(stream, new NAudio.Wave.WaveFormat(16_000, 16, 1)))
        {
            writer.Write(new byte[32_000], 0, 32_000);
        }

        return stream.ToArray();
    }
}
