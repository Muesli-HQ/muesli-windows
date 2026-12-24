using System.Globalization;
using Muesli.Windows.Core.Insights;

namespace Muesli.Windows.Tests;

public sealed class CompactNumberTests
{
    [Theory]
    [InlineData(0, "0")]
    [InlineData(999, "999")]
    [InlineData(1_000, "1K")]
    [InlineData(1_240, "1.2K")]
    [InlineData(9_960, "10K")]
    [InlineData(12_345, "12K")]
    [InlineData(123_456, "123K")]
    [InlineData(999_600, "1M")]
    [InlineData(1_500_000, "1.5M")]
    [InlineData(2_000_000_000, "2B")]
    public void LargeCountsAreShortened(int value, string expected) =>
        Assert.Equal(expected, CompactNumber.Format(value, CultureInfo.InvariantCulture));

    [Fact]
    public void TheDecimalSignFollowsTheCulture() =>
        Assert.Equal("1,2K", CompactNumber.Format(1_240, CultureInfo.GetCultureInfo("de-DE")));
}
