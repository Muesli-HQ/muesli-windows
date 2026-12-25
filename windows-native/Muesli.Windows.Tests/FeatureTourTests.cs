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

    [Theory]
    [InlineData(null, null, FeatureTourOffer.WhatsNew)]
    [InlineData("0.2.9", null, FeatureTourOffer.WhatsNew)]
    [InlineData("0.3.0", "0.2.0", FeatureTourOffer.WhatsNew)]
    [InlineData("0.3.0", null, FeatureTourOffer.Introduction)]
    [InlineData("0.3.1", null, FeatureTourOffer.Introduction)]
    [InlineData("0.3.0", "0.3.0", FeatureTourOffer.None)]
    [InlineData("0.3.1", "0.3.0", FeatureTourOffer.None)]
    public void The_offer_says_whether_muesli_or_the_release_is_new(string? launched, string? presented, FeatureTourOffer expected) =>
        Assert.Equal(expected, FeatureTourPresentation.Choose(Settings(true, launched, presented), "0.3.1", "0.3.0"));

    [Fact]
    public void A_new_install_is_offered_the_tour_once_after_setup()
    {
        var settings = Settings(onboarded: false, launched: "0.3.0");
        Assert.Equal(FeatureTourOffer.None, Launch(ref settings, "0.3.0", "0.3.0"));

        settings = settings with { OnboardingCompleted = true };
        Assert.Equal(FeatureTourOffer.Introduction, Launch(ref settings, "0.3.0", "0.3.0"));
        Assert.Equal(FeatureTourOffer.None, Launch(ref settings, "0.3.0", "0.3.0"));
        Assert.Equal(FeatureTourOffer.None, Launch(ref settings, "0.3.1", "0.3.0"));
        Assert.Equal(FeatureTourOffer.WhatsNew, Launch(ref settings, "0.4.0", "0.4.0"));
        Assert.Equal(FeatureTourOffer.None, Launch(ref settings, "0.4.0", "0.4.0"));
    }

    [Fact]
    public void A_build_older_than_the_tour_leaves_the_offer_for_the_update()
    {
        var settings = Settings();
        Assert.Equal(FeatureTourOffer.None, Launch(ref settings, "0.2.0", "0.3.0"));
        Assert.Equal(FeatureTourOffer.None, Launch(ref settings, "0.2.0", "0.3.0"));
        Assert.Equal(FeatureTourOffer.WhatsNew, Launch(ref settings, "0.3.0", "0.3.0"));
        Assert.Equal(FeatureTourOffer.None, Launch(ref settings, "0.3.0", "0.3.0"));
    }

    private static FeatureTourOffer Launch(ref MuesliSettings settings, string appVersion, string tourVersion)
    {
        var offer = FeatureTourPresentation.Choose(settings, appVersion, tourVersion);
        settings = FeatureTourPresentation.Record(settings, offer, appVersion, tourVersion);
        return offer;
    }

    [Fact]
    public void Every_step_points_at_a_control_on_its_page_or_in_the_sidebar()
    {
        var winUi = Path.Combine(TestRepositoryLayout.Root, "windows-native", "Muesli.Windows.WinUI");
        var shell = File.ReadAllText(Path.Combine(winUi, "MainPage.xaml"));
        Assert.All(FeatureTourCatalog.AllSteps, step =>
        {
            var page = File.ReadAllText(Path.Combine(winUi, "Pages", $"{step.Route.Split(':')[0]}Page.xaml"));
            Assert.Contains($"AutomationProperties.AutomationId=\"{step.Target}\"", shell + page, System.StringComparison.Ordinal);
        });
        Assert.Equal(FeatureTourCatalog.AllSteps.Count, FeatureTourCatalog.AllSteps.Select(step => step.Id).Distinct().Count());
    }

    [Fact]
    public void Every_tour_picture_moves_and_has_a_still()
    {
        var pictures = Path.Combine(TestRepositoryLayout.Root, "windows-native", "Muesli.Windows.WinUI", "Assets", "Tour");
        var used = FeatureTourCatalog.AllSteps.Select(step => step.Picture).OfType<FeatureTourPicture>().ToList();
        Assert.NotEmpty(used);
        Assert.All(used, picture =>
        {
            Assert.True(File.Exists(Path.Combine(pictures, picture.Name + ".gif")));
            Assert.True(File.Exists(Path.Combine(pictures, picture.Name + ".png")));
            Assert.True(picture.Length > System.TimeSpan.Zero);
        });
        Assert.Equal(used.Count * 2, Directory.GetFiles(pictures).Length);
    }

    [Fact]
    public void Following_a_control_never_resizes_the_tour_card()
    {
        var tour = File.ReadAllText(Path.Combine(
            TestRepositoryLayout.Root, "windows-native", "Muesli.Windows.WinUI", "MainPage.Tour.cs"));
        Assert.Contains("TourCard.RenderTransform", tour, System.StringComparison.Ordinal);
        Assert.DoesNotContain("TourCard.Margin", tour, System.StringComparison.Ordinal);
        Assert.DoesNotContain("TourCard.Measure", tour, System.StringComparison.Ordinal);
    }

    [Fact]
    public void AutoType_is_in_the_tour_only_when_this_build_has_it()
    {
        Assert.Contains(FeatureTourCatalog.StepsFor(autoTypeAvailable: true), step => step.Id == FeatureTourCatalog.AutoTypeStepId);
        var shipping = FeatureTourCatalog.StepsFor(autoTypeAvailable: false);
        Assert.DoesNotContain(shipping, step => step.Id == FeatureTourCatalog.AutoTypeStepId);
        Assert.Equal(FeatureTourCatalog.AllSteps.Count - 1, shipping.Count);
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
