using Muesli.Windows.Services.Appearance;
using Xunit;

namespace Muesli.Windows.Tests;

public sealed class UltraDarkPaletteTests
{
    [Fact]
    public void Base_surfaces_become_black_and_other_colours_are_untouched()
    {
        Assert.Equal(0xFF000000u, MuesliUltraDarkPalette.FromDark(0xFF161719));
        Assert.Equal(0xFF000000u, MuesliUltraDarkPalette.FromDark(0xFF0B0C0E));
        Assert.Equal(0xFFEF4444u, MuesliUltraDarkPalette.FromDark(0xFFEF4444));
    }

    [Theory]
    [InlineData("ultra_dark", true)]
    [InlineData("dark", false)]
    [InlineData(null, false)]
    public void Only_the_ultra_dark_choice_selects_it(string? theme, bool expected) =>
        Assert.Equal(expected, MuesliUltraDarkPalette.IsSelected(theme));
}
