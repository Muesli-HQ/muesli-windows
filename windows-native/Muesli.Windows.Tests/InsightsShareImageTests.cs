using System.Drawing;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class InsightsShareImageTests
{
    private static readonly string Assets =
        TestRepositoryLayout.Combine("windows-native", "Muesli.Windows.WinUI", "Assets");

    [Fact]
    public void ShareCardIsExactSocialImageSizeAndCanBeAtomicallyReplaced()
    {
        using var directory = new TestDirectory();
        var path = directory.File("activity.png");
        var data = new InsightsShareCardData("12 months", 98400, 847300, 208, 154, 3, 21);

        InsightsShareImageService.SavePng(path, data, Assets);
        InsightsShareImageService.SavePng(path, data with { DictationWords = 98401 }, Assets);

        using var image = Image.FromFile(path);
        Assert.Equal(InsightsShareImageService.Width, image.Width);
        Assert.Equal(InsightsShareImageService.Height, image.Height);
        Assert.Equal(System.Drawing.Imaging.ImageFormat.Png.Guid, image.RawFormat.Guid);
        Assert.DoesNotContain(Directory.EnumerateFiles(directory.Path), candidate =>
            candidate.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TheCardUsesTheBundledSceneryAndIsStillDrawnWithoutIt()
    {
        using var directory = new TestDirectory();
        var data = new InsightsShareCardData("30 days", 1, 0, 1, 0, 1, 0);
        var (withScenery, without) = (directory.File("scenery.png"), directory.File("plain.png"));

        InsightsShareImageService.SavePng(withScenery, data, Assets);
        InsightsShareImageService.SavePng(without, data, directory.Path);

        using var scenery = new Bitmap(withScenery);
        using var plain = new Bitmap(without);
        Assert.True(scenery.GetPixel(600, 5).B > 80);
        Assert.True(plain.GetPixel(600, 5).B < 40);
    }
}
