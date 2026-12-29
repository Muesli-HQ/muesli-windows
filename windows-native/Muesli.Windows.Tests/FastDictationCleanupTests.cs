namespace Muesli.Windows.Tests;

public sealed class FastDictationCleanupTests
{
    [Theory]
    [InlineData("hello , world ! how are you ? good.", "Hello, world! How are you? Good.")]
    [InlineData("today i think i'll try. i'm ready and i’ve packed", "Today I think I'll try. I'm ready and I’ve packed")]
    [InlineData("what? “yes.” she agreed.", "What? “Yes.” She agreed.")]
    [InlineData("keep 3.14 and v2.1.0, e.g. this. done", "Keep 3.14 and v2.1.0, e.g. this. Done")]
    [InlineData("iPhone works. eBay too. my_id stays.", "iPhone works. eBay too. my_id stays.")]
    [InlineData("https://example.com/a?b=2 hello@example.com", "https://example.com/a?b=2 hello@example.com")]
    [InlineData("file.txt and .NET are very very important", "file.txt and .NET are very very important")]
    [InlineData("dr. smith vs. jones", "Dr. smith vs. jones")]
    [InlineData("it was... well, fine", "It was... well, fine")]
    [InlineData("தமிழ் மொழி 🎙️", "தமிழ் மொழி 🎙️")]
    [InlineData("", "")]
    public void FormatsWithoutRewritingWords(string input, string expected)
    {
        var formatted = FastDictationCleanup.Apply(input);
        Assert.Equal(expected, formatted);
        Assert.Equal(formatted, FastDictationCleanup.Apply(formatted));
    }

    [Fact]
    public async Task FastPathPreservesDictionaryInputAndAppliesCustomSpellingLast()
    {
        using var cleanup = new NativeTextCleanupService();
        var result = await new TranscriptionPipelineService(cleanup).PrepareDictationTextWithInputAsync(
            "um, iPhone works . i use muesli !", false, true,
            [new DictionaryEntryRecord { Phrase = "muesli", Replacement = "Müsli", MatchingThreshold = 0.85 }]);

        Assert.Equal("iPhone works. I use muesli!", result.DictionaryInput);
        Assert.Equal("iPhone works. I use Müsli!", result.Text);
    }

    [Fact]
    public async Task FillerPreferenceIsIndependentOfFormatting()
    {
        using var cleanup = new NativeTextCleanupService();
        var pipeline = new TranscriptionPipelineService(cleanup);
        Assert.Equal("Um, it works!", await pipeline.PrepareDictationTextAsync("um, it works !", false, false, []));
        Assert.Equal("It works!", await pipeline.PrepareDictationTextAsync("um, it works !", false, true, []));
        Assert.Empty(await pipeline.PrepareDictationTextAsync("um, uh", false, true, []));
    }

    [Theory]
    [InlineData("pl")]
    [InlineData("auto")]
    public async Task DoesNotApplyEnglishRulesToOtherLanguages(string code)
    {
        using var cleanup = new NativeTextCleanupService();
        var result = await new TranscriptionPipelineService(cleanup).PrepareDictationTextWithInputAsync(
            "kot i pies", false, false, [], code);
        Assert.Equal("kot i pies", result.Text);
    }

    [Fact]
    public async Task MeetingAndImportKeepTheirOwnFormatting()
    {
        using var cleanup = new NativeTextCleanupService();
        var pipeline = new TranscriptionPipelineService(cleanup);
        const string line = "[00:00:12] Speaker 1: today i said hello. then i left";
        Assert.Equal(line, await pipeline.PrepareMeetingTranscriptAsync(line, false, []));
        Assert.Equal(line, await pipeline.PrepareImportedTranscriptAsync(line, false, []));
    }
}
