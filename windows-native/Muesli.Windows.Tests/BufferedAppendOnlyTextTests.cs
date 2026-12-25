using Muesli.Windows.Core.Services;

namespace Muesli.Windows.Tests;

public sealed class BufferedAppendOnlyTextTests
{
    [Fact]
    public void AppliesTheDictionaryAndKeepsSpacing()
    {
        var text = With(removeFillers: false, ("musely", "muesli"));
        Assert.Equal("Hello", text.Advance("Hello"));
        Assert.Equal("Hello from muesli", text.Advance("Hello from musely"));
        Assert.Equal("Hello from muesli app", text.Advance("Hello from musely app"));
        Assert.Equal("Hello from muesli app", text.Advance("Short"));
    }

    [Fact]
    public void RemovesFillersWithoutDoubleSpaces()
    {
        var text = With(removeFillers: true);
        Assert.Equal("Hello", text.Advance("Hello"));
        Assert.Equal("Hello", text.Advance("Hello um"));
        Assert.Equal("Hello world", text.Advance("Hello um world"));
    }

    [Theory]
    [InlineData("Testing live", "Testing live inside gdocs.", "Testing live inside Google Docs.")]
    [InlineData("Hello world this is a test", "Hello, world this is a test and more", "Hello world this is a test and more")]
    [InlineData("Meet on Monday and then, um, we", "Meet on Monday, and then um we can talk.", "Meet on Monday and then, um, we can talk.")]
    [InlineData("Hello [music] world", "Hello [music] world again", "Hello world again")]
    [InlineData("Hello", "Hello [applause]", "Hello")]
    [InlineData("Hello  world", "Hello  world.", "Hello world.")]
    [InlineData("Hello world", "Hello, world.", "Hello world.")]
    [InlineData("Hello, world.", "Hello world.", "Hello, world.")]
    public void TheEndIsAddedToWhatWasTyped(string committed, string transcript, string expected)
    {
        var text = With(removeFillers: false, ("gdocs", "Google Docs"));
        text.Advance(committed);
        Assert.Equal(expected, text.Finish(transcript));
    }

    [Fact]
    public void AnEndThatDoesNotJoinWhatWasTypedIsNotCalledDelivered()
    {
        var text = With(removeFillers: false);
        text.Advance("Hello world");
        Assert.Null(text.Finish("Completely different rewrite"));
    }

    [Fact]
    public async Task AFieldThatCannotBeReadBackGetsTheWholeCleanedDictation()
    {
        var field = "";
        var target = new AppendOnlyLiveDictationTarget(() => true, typed => { field += typed; return true; });
        var text = With(removeFillers: true, ("musely", "Muesli"));
        var delivery = new BufferedDictationPreviewDelivery(
            update => target.UpdateAsync(update.CommittedText, update.Tail), transformCommitted: text.Advance);

        delivery.Offer(new BufferedTranscriptionUpdate("So um I think", "we", 1));
        await delivery.WaitUntilIdleAsync();
        delivery.Offer(new BufferedTranscriptionUpdate("So um I think we should ship", "musely", 2));
        await delivery.WaitUntilIdleAsync();

        Assert.True(await target.FinishAsync(text.Finish("So um I think we should ship musely on Friday.")!));
        Assert.Equal("So I think we should ship Muesli on Friday.", field);
    }

    private static BufferedAppendOnlyText With(bool removeFillers, params (string Phrase, string Replacement)[] rules)
    {
        var dictionary = DictionaryCorrectionService.Prepare(
            [.. rules.Select(rule => new DictionaryEntryRecord { Phrase = rule.Phrase, Replacement = rule.Replacement, MatchingThreshold = 0.90 })]);
        return new BufferedAppendOnlyText((piece, startsSentence) =>
            dictionary(removeFillers ? FillerWordFilter.Apply(piece, startsSentence) : piece));
    }
}
