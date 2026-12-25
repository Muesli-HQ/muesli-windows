namespace Muesli.Windows.Services.Shell;

public static class NewFeatures
{
    public const string Chat = "chat";
    public const string AppFormatting = "app-formatting";

    public static bool IsNew(MuesliSettings settings, string feature) =>
        !settings.SeenNewFeatures.Contains(feature, StringComparer.Ordinal);

    public static MuesliSettings MarkSeen(MuesliSettings settings, string feature) =>
        IsNew(settings, feature) ? settings with { SeenNewFeatures = [.. settings.SeenNewFeatures, feature] } : settings;
}
