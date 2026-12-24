using Muesli.Windows.Services.Text;

namespace Muesli.Windows.Tests;

public sealed class TraditionalChineseOutputTests
{
    [Theory]
    [InlineData("头发发展，后台软件，干杯。", "頭髮發展，後台軟件，乾杯。")]
    [InlineData("頭发", "頭髮")]
    [InlineData("头髮", "頭髮")]
    [InlineData("發展软件", "發展軟件")]
    [InlineData("剃髮", "剃髮")]
    [InlineData("他們了解這件事", "他們了解這件事")]
    [InlineData("了解头发", "了解頭髮")]
    [InlineData("頭发剃髮發展软件", "頭髮剃髮發展軟件")]
    [InlineData("他們了解這件事头发剃髮", "他們了解這件事頭髮剃髮")]
    [InlineData("Hello, world. 日本語の発表です。", "Hello, world. 日本語の発表です。")]
    [InlineData("  开会\nOK ✅", "  開會\nOK ✅")]
    [InlineData("", "")]
    public void SimplifiedGlyphsAreConvertedAndNativeOnesKept(string text, string expected)
    {
        var output = TraditionalChineseOutput.Apply(text, "zh-TW");
        Assert.Equal(expected, output);
        Assert.Equal(output, TraditionalChineseOutput.Apply(output, "zh-TW"));
    }

    [Theory]
    [InlineData("zh")]
    [InlineData("auto")]
    [InlineData(null)]
    public void OtherLanguagesAreLeftAlone(string? language) =>
        Assert.Equal("头发发展", TraditionalChineseOutput.Apply("头发发展", language));

    [Fact]
    public void HanTextJoinsWithoutASpace()
    {
        Assert.True(TraditionalChineseOutput.JoinsHanBoundary("你好", "世界"));
        Assert.False(TraditionalChineseOutput.JoinsHanBoundary("你好", "world"));
        Assert.False(TraditionalChineseOutput.JoinsHanBoundary("你好。", "世界"));
        Assert.False(TraditionalChineseOutput.JoinsHanBoundary("", "世界"));
    }
}
