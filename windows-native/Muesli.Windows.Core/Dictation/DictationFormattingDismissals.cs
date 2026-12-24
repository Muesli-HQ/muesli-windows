namespace Muesli.Windows.Services;

public static class DictationFormattingDismissals
{
    public static IReadOnlyList<string> Normalize(IReadOnlyList<string>? appIds) =>
        (appIds ?? [])
            .Where(appId => !string.IsNullOrWhiteSpace(appId))
            .Select(appId => appId.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static IReadOnlyList<string> Add(IReadOnlyList<string> dismissed, string appId) => Normalize([.. dismissed, appId]);

    public static bool Contains(IReadOnlyList<string> dismissed, string appId) =>
        dismissed.Contains(appId, StringComparer.OrdinalIgnoreCase);
}
