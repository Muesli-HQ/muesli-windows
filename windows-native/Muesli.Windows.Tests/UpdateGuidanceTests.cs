using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class UpdateGuidanceTests
{
    [Fact]
    public void A_signed_channel_is_checked_in_the_app()
    {
        var guidance = UpdateGuidance.For(hasSignedChannel: true, isFromStore: false);

        Assert.True(guidance.ChecksInApp);
        Assert.Equal("Check Now", guidance.ActionLabel);
        Assert.Empty(guidance.Message);
    }

    [Fact]
    public void A_store_install_points_at_the_store()
    {
        var guidance = UpdateGuidance.For(hasSignedChannel: false, isFromStore: true);

        Assert.False(guidance.ChecksInApp);
        Assert.Equal("ms-windows-store", guidance.Link!.Scheme);
    }

    [Fact]
    public void A_developer_build_points_at_the_published_releases()
    {
        var guidance = UpdateGuidance.For(hasSignedChannel: false, isFromStore: false);

        Assert.False(guidance.ChecksInApp);
        Assert.Equal("https://github.com/Muesli-HQ/muesli-windows/releases", guidance.Link!.AbsoluteUri);
        Assert.DoesNotContain("channel", guidance.Message);
    }
}
