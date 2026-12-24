using Muesli.Windows.Services.Shell;
using Xunit;

namespace Muesli.Windows.Tests;

public sealed class SidebarOrderTests
{
    [Fact]
    public void Default_order_matches_macOS() =>
        Assert.Equal(["timeline", "dictations", "meetings", "askmeetings", "dictionary"], SidebarOrder.Resolve(""));

    [Fact]
    public void Saved_order_drops_unknown_and_duplicate_entries_and_appends_new_ones() =>
        Assert.Equal(
            ["meetings", "timeline", "dictations", "askmeetings", "dictionary"],
            SidebarOrder.Resolve("meetings, vidshots,meetings,timeline"));

    [Fact]
    public void Move_steps_one_place_and_stops_at_the_ends()
    {
        Assert.Equal("dictations,timeline,meetings,askmeetings,dictionary", SidebarOrder.Move("", "dictations", -1));
        Assert.Equal("", SidebarOrder.Move("", "timeline", -1));
        Assert.Equal("", SidebarOrder.Move("", "dictionary", 1));
        Assert.Equal("", SidebarOrder.Move("", "models", 1));
    }

    [Theory]
    [InlineData("timeline", "askmeetings", true, "dictations,meetings,askmeetings,timeline,dictionary")]
    [InlineData("dictionary", "timeline", false, "dictionary,timeline,dictations,meetings,askmeetings")]
    [InlineData("meetings", "meetings", true, "")]
    [InlineData("settings", "timeline", true, "")]
    public void Dropping_inserts_beside_the_target(string dragged, string target, bool after, string expected) =>
        Assert.Equal(expected, SidebarOrder.Insert("", dragged, target, after));
}
