using Microsoft.UI.Xaml.Media.Imaging;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Services;

public static class InstalledAppIcons
{
    private const int ShownSize = 28;
    private static readonly AppIconCache Icons = new(Path.Combine(Path.GetTempPath(), "Muesli", "app-icons"));
    private static Task<IReadOnlyList<DictationApp>>? _search;

    public static async Task<IReadOnlyList<DictationApp>> FindAppsAsync()
    {
        try { return await (_search ??= Task.Run(InstalledApps.Find)); }
        catch (Exception exception)
        {
            _search = null;
            new AppLogService().Error("Installed apps could not be listed.", exception);
            return [];
        }
    }

    public static Task SaveAsync(DictationApp app) => Task.Run(() => Icons.Save(app));

    public static BitmapImage? Source(string appId)
    {
        if (DictationApps.NormalizeId(appId) is not { } id) return null;
        if (AppIcons.IsKept(id)) return AppIcons.Source(id) as BitmapImage;
        if (Icons.PathFor(id) is not { } path || !File.Exists(path)) return null;
        var image = new BitmapImage { DecodePixelWidth = ShownSize, DecodePixelType = DecodePixelType.Logical };
        AppIcons.Load(image, path);
        return image;
    }

    public static async Task<bool> FillInAsync(IReadOnlyList<string> appIds)
    {
        var missing = appIds.Where(id => !AppIcons.IsKept(id) && !File.Exists(Icons.PathFor(id))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (missing.Count == 0) return false;
        var installed = await FindAppsAsync();
        return await Task.Run(() => installed.Where(app => missing.Contains(app.Id)).ToList().Count(Icons.Save) > 0);
    }
}
