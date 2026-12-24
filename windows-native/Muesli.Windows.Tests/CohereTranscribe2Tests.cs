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

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.TranscribeAsync(SilentWav()));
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

        Assert.Equal(22 * 16_000 + 800, NativeOfflineAsrClient.QuietChunkLength(samples, maximum));
        Assert.Equal(1_000, NativeOfflineAsrClient.QuietChunkLength(samples.AsSpan(0, 1_000), maximum));
        // Evenly loud audio still makes progress and never exceeds the limit.
        var even = NativeOfflineAsrClient.QuietChunkLength(Enumerable.Repeat(0.2f, maximum * 2).ToArray(), maximum);
        Assert.InRange(even, maximum - 80_000, maximum);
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

        var first = await client.TranscribeAsync(await File.ReadAllBytesAsync(clip));
        var second = await client.TranscribeFileAsync("Import", clip);

        Assert.Contains("FBI", first.Text, StringComparison.Ordinal);
        Assert.Contains("Backend: cpu", first.Diagnostic, StringComparison.Ordinal);
        Assert.Contains("Model instance reused: True", second.Diagnostic, StringComparison.Ordinal);
        Assert.NotEmpty(second.Segments);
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
