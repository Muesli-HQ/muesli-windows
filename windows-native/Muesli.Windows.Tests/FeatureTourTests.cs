using System.IO;
using System.Linq;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Shell;
using Xunit;

namespace Muesli.Windows.Tests;

public sealed class FeatureTourTests
{
    private static MuesliSettings Settings(bool onboarded = true, string? launched = null, string? presented = null) => new()
    {
        OnboardingCompleted = onboarded,
        FeatureTourLastLaunchedVersion = launched,
        FeatureTourLastPresentedVersion = presented
    };

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("0.2.9", null, true)]
    [InlineData("0.3.0", null, false)]
    [InlineData("0.3.0", "0.2.0", true)]
    [InlineData("0.3.0", "0.3.0", false)]
    [InlineData(null, "9999.0.0", false)]
    [InlineData("broken", null, true)]
    public void Tour_is_offered_once_per_release(string? launched, string? presented, bool expected) =>
        Assert.Equal(expected, FeatureTourPresentation.ShouldOffer(Settings(true, launched, presented), "0.3.0", "0.3.0"));

    [Fact]
    public void Tour_waits_for_setup_and_for_its_own_release()
    {
        Assert.False(FeatureTourPresentation.ShouldOffer(Settings(onboarded: false), "0.3.0", "0.3.0"));
        Assert.False(FeatureTourPresentation.ShouldOffer(Settings(), "0.2.9", "0.3.0"));
        Assert.True(FeatureTourPresentation.ShouldOffer(Settings(), "0.3.1-beta", "0.3.0"));
    }

    [Fact]
    public void Offering_the_tour_is_remembered_even_when_it_is_never_finished()
    {
        var offered = FeatureTourPresentation.MarkOffered(Settings(), "0.3.0", "0.3.0");
        Assert.False(FeatureTourPresentation.ShouldOffer(offered, "0.3.0", "0.3.0"));
        Assert.Equal(FeatureTourCatalog.CurrentVersion, offered.LastCompletedFeatureTourVersion);
        Assert.Equal("9999.0.0", FeatureTourPresentation.MarkOffered(Settings(presented: "9999.0.0"), "0.3.0", "0.3.0").FeatureTourLastPresentedVersion);
    }

    [Fact]
    public void Every_step_points_at_a_control_that_exists()
    {
        var winUi = Path.Combine(TestRepositoryLayout.Root, "windows-native", "Muesli.Windows.WinUI");
        var markup = Directory.EnumerateFiles(winUi, "*.xaml", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(Path.Combine(winUi, "Pages"), "*.xaml"))
            .Select(File.ReadAllText)
            .ToArray();
        Assert.All(FeatureTourCatalog.Steps, step =>
            Assert.Contains(markup, text => text.Contains($"AutomationId=\"{step.Target}\"", System.StringComparison.Ordinal)));
        Assert.Equal(FeatureTourCatalog.Steps.Count, FeatureTourCatalog.Steps.Select(step => step.Id).Distinct().Count());
    }

    [Fact]
    public void Callout_sits_on_the_first_edge_that_fits()
    {
        TourCalloutEdge[] edges = [TourCalloutEdge.Trailing, TourCalloutEdge.Below];
        var sidebarRow = new TourRect(8, 300, 224, 36);
        Assert.Equal(new TourRect(256, 218, 380, 200), TourCalloutLayout.Place(sidebarRow, 1280, 800, 380, 200, edges));
        var wideRow = new TourRect(300, 100, 900, 40);
        Assert.Equal(new TourRect(560, 164, 380, 200), TourCalloutLayout.Place(wideRow, 1280, 800, 380, 200, edges));
    }

    [Fact]
    public void Callout_stays_inside_the_window_and_centres_without_a_target()
    {
        TourCalloutEdge[] edges = [TourCalloutEdge.Below, TourCalloutEdge.Above];
        var tall = new TourRect(100, 20, 500, 560);
        var place = TourCalloutLayout.Place(tall, 700, 600, 380, 200, edges);
        Assert.InRange(place.Y, TourCalloutLayout.Margin, 600 - TourCalloutLayout.Margin - 200);
        Assert.Equal(new TourRect(160, 200, 380, 200), TourCalloutLayout.Place(null, 700, 600, 380, 200, edges));
    }
}
