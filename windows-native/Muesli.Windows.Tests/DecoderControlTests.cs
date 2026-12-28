using Muesli.Windows.Services;
using NAudio.Wave;

namespace Muesli.Windows.Tests;

public sealed class DecoderControlTests
{
    [Theory]
    [InlineData("Checking mic testing one two three <|end|>", "Checking mic testing one two three")]
    [InlineData("This is also being recorded by Musly Co. here. Let's see if it adds an end now. If it does, you know what to do. <|end|>",
        "This is also being recorded by Musly Co. here. Let's see if it adds an end now. If it does, you know what to do.")]
    [InlineData("done<|end|>", "done")]
    [InlineData("Done<|end|>!", "Done!")]
    [InlineData("a<|end|>b", "a b")]
    [InlineData("a <|end|><|endoftext|>  <|im_end|> b", "a b")]
    [InlineData(" \t<|end|>   <|im_end|> ", "")]
    [InlineData("<|startoftranscript|>हैलो 世界。<|endoftext|>", "हैलो 世界。")]
    [InlineData("print(\"<|end|>\")", "print(\"<|end|>\")")]
    [InlineData("Use `<|end|>` in code.", "Use `<|end|>` in code.")]
    [InlineData("At the end of the day.", "At the end of the day.")]
    [InlineData("if (x < 3 && y > 4) <code>List<T></code>", "if (x < 3 && y > 4) <code>List<T></code>")]
    [InlineData("<|unknown|> <|en|> <|12.50|> <|spkchange|>", "<|unknown|> <|en|> <|12.50|> <|spkchange|>")]
    [InlineData("line one\n  line  two\tand text<|end|>", "line one\n  line  two\tand text")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void ControlsAreRemovedAtBothOutputBoundaries(string? input, string expected)
    {
        var clean = TranscriptionEngineArtifactsFilter.Apply(input);
        Assert.Equal(expected, clean);
        Assert.Equal(expected, TranscriptionEngineArtifactsFilter.Apply(clean));
        Assert.Equal(expected, NativeTextCleanupService.ExtractCleanedText($"CLEANED TEXT: {input}"));
    }

    [Fact]
    public void ModelSpecificControlsDoNotAffectOtherModelsOrMetadata()
    {
        const string whisper = "<|startoftranscript|><|transcribe|><|notimestamps|>Hi<|endoftext|>";
        Assert.Equal("Hi", TranscriptionEngineArtifactsFilter.StripControls(whisper, NativeAsrModelKind.Whisper));
        Assert.Equal("你好", TranscriptionEngineArtifactsFilter.StripControls("<|translate|>你好", NativeAsrModelKind.Whisper));
        Assert.Equal("Hi", TranscriptionEngineArtifactsFilter.StripControls("<s>Hi</s>", NativeAsrModelKind.SenseVoice));
        Assert.Equal("<s>Hi</s>", TranscriptionEngineArtifactsFilter.StripControls("<s>Hi</s>", NativeAsrModelKind.Whisper));
        Assert.Equal("<|translate|>Hi", TranscriptionEngineArtifactsFilter.StripControls("<|translate|>Hi", NativeAsrModelKind.CohereTranscribe));
        const string metadata = "[00:00:07] Sam: <|en|> [music] <|9.25|> <|spkchange|> <|eot_id|> <|endoftranscript|>";
        Assert.Equal(metadata, TranscriptionEngineArtifactsFilter.StripControls(metadata));
        Assert.Equal("Hello", TranscriptionEngineArtifactsFilter.Apply("[BLANK_AUDIO] Hello<|end|>"));
    }

    [Fact]
    public void LiveOutputsKeepUnknownTagsAndAnnotations()
    {
        const string speech = "[music] Speaker 2: <|en|> List<T> <|9.25|>";
        Assert.Equal(speech, TranscriptionEngineArtifactsFilter.CleanLive(speech + "<eou><|end|>"));
        Assert.Equal(speech, TranscriptionEngineArtifactsFilter.CleanLive(speech + "<blank>"));
        Assert.Empty(TranscriptionEngineArtifactsFilter.CleanLive("<eob><pad>"));
    }

    [Fact]
    public void AlignedSegmentsAlsoCleanControlsSplitBetweenTokens()
    {
        var result = ParakeetTimestampSegmenter.Build("Meeting system", "hello", ["hello", "<|en", "d|>"],
            [.2f, .3f, .4f], [.1f, .1f, .1f], 1000);
        var segment = Assert.Single(result.Segments);
        Assert.Equal("hello", segment.Text);
        Assert.Equal("System audio", segment.Speaker);
        Assert.Equal(200, segment.StartMs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RollingControlsAreRemovedBeforeJoiningOrCheckingForLostSpeech(bool onlyControl)
    {
        using var dir = new TestDirectory();
        var path = dir.File("dictation.wav");
        using (var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1)))
            writer.Write(new byte[31 * 32000]);
        var calls = 0;
        var fallback = 0;
        var rolling = new DictationRollingTranscriber(wav =>
        {
            using var reader = new WaveFileReader(new MemoryStream(wav));
            var samples = SpeechAudio.ReadWav(reader, out int duration);
            Assert.Equal(calls == 0 ? 30000 : 1000, duration);
            Assert.Equal(duration * 16, samples.Length);
            var text = ++calls == 1 ? (onlyControl ? "<|end|>" : "one<|end|>") : "<|startoftranscript|>two<|endoftext|>";
            return Task.FromResult(new TranscriptionResult(text));
        }, _ =>
        {
            fallback++;
            return Task.FromResult(new TranscriptionResult("recovered<|end|>"));
        });
        rolling.Feed(null, new LivePcmSamplesEventArgs(LiveTranscriptChannel.Microphone, new float[31 * 16000], 0));
        var result = await rolling.FinishAsync(path);
        Assert.Equal(2, calls);
        Assert.Equal(onlyControl ? 1 : 0, fallback);
        Assert.Equal(onlyControl ? "recovered" : "one two", result.Text);
        Assert.StartsWith(onlyControl ? "Rolling fallback: empty-chunk" : "ASR during capture:", result.Diagnostic);
    }
}
