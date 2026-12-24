using Muesli.Windows.Core.Insights;

namespace Muesli.Windows.Services;

public sealed record UpdateGuidance(string Message, string ActionLabel, Uri? Link)
{
    private static readonly Uri StoreUpdates = new("ms-windows-store://downloadsandupdates");
    private static readonly Uri PublishedBuilds = new(ContributionShare.GitHubUrl + "/releases");

    public bool ChecksInApp => Link is null;

    public static UpdateGuidance For(bool hasSignedChannel, bool isFromStore) =>
        hasSignedChannel ? new("", "Check Now", null)
        : isFromStore ? new("The Microsoft Store keeps muesli up to date.", "Open Store", StoreUpdates)
        : new("This build doesn’t update itself. New versions are published on GitHub.", "View Releases", PublishedBuilds);
}
