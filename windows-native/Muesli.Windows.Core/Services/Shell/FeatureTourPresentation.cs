namespace Muesli.Windows.Services.Shell;

public static class FeatureTourPresentation
{
    public static bool ShouldOffer(MuesliSettings settings, string currentVersion, string tourVersion)
    {
        if (!settings.OnboardingCompleted) return false;
        if (Parse(currentVersion) is not { } current || Parse(tourVersion) is not { } tour || current < tour) return false;
        var lastPresented = Parse(settings.FeatureTourLastPresentedVersion);
        if (lastPresented >= tour) return false;
        if (Parse(settings.FeatureTourLastLaunchedVersion) is not { } previous || previous < tour) return true;
        return previous == tour && lastPresented is not null;
    }

    public static MuesliSettings MarkOffered(MuesliSettings settings, string currentVersion, string tourVersion) =>
        settings with
        {
            LastCompletedFeatureTourVersion = FeatureTourCatalog.CurrentVersion,
            FeatureTourLastLaunchedVersion = currentVersion,
            FeatureTourLastPresentedVersion =
                Parse(settings.FeatureTourLastPresentedVersion) >= Parse(tourVersion)
                    ? settings.FeatureTourLastPresentedVersion
                    : tourVersion
        };

    private static Version? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var parts = value.Split('-', 2)[0].Split('.');
        if (parts.Length > 4 || parts.Any(part => part.Length == 0 || !part.All(char.IsAsciiDigit) || part.Length > 9)) return null;
        var numbers = parts.Select(int.Parse).Concat(Enumerable.Repeat(0, 4 - parts.Length)).ToArray();
        return new Version(numbers[0], numbers[1], numbers[2], numbers[3]);
    }
}
