using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.Tests;

public sealed class ShortTextTests
{
    private const string Smile = "\U0001F600";

    [Fact]
    public void TextWithinTheLimitIsUnchanged() => Assert.Equal("four", ShortText.Shorten("four", 4));

    [Fact]
    public void ACutDropsTheSpaceBeforeTheEllipsis() => Assert.Equal("one…", ShortText.Shorten("one two", 4));

    [Fact]
    public void ACutInsideAnEmojiLeavesTheWholeEmojiOut()
    {
        Assert.Equal("abc…", ShortText.Shorten($"abc{Smile}def", 4));
        Assert.Equal($"abc{Smile}…", ShortText.Shorten($"abc{Smile}def", 5));
    }

    [Fact]
    public void EveryShortenedLineKeepsEmojiWhole()
    {
        var text = "a" + string.Concat(Enumerable.Repeat(Smile, 200));

        AssertNoHalfEmoji(HistoryFormat.Collapsed(text));
        AssertNoHalfEmoji(TrayMenuModel.RecentDictationLabel(string.Concat(Enumerable.Repeat(Smile, 60))));
    }

    private static void AssertNoHalfEmoji(string shown)
    {
        Assert.EndsWith("…", shown, StringComparison.Ordinal);
        Assert.False(char.IsHighSurrogate(shown[^2]));
    }
}
