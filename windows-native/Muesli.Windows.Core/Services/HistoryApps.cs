namespace Muesli.Windows.Services;

public static class HistoryApps
{
    public static DictationApp? Of(string? appId, string? appName) =>
        DictationApps.NormalizeId(appId) is { } id ? new DictationApp(id, DictationApps.NormalizeName(appName) ?? id) : null;

    public static IReadOnlyList<DictationApp> Distinct(IEnumerable<DictationApp?> apps) =>
        apps.OfType<DictationApp>()
            .DistinctBy(app => app.Id, StringComparer.OrdinalIgnoreCase)
            .OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
}
