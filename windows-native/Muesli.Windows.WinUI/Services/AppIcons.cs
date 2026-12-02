using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Services;

/// <summary>
/// The icons shown on dictation rows for the app each one was pasted into. Every row for one app
/// shares one image, so an icon saved after its first dictation's row is already on screen (the
/// icon is kept off the paste path) appears on that row as soon as the file exists.
/// </summary>
public static class AppIcons
{
    private static readonly Dictionary<string, BitmapImage> Images = new(StringComparer.Ordinal);
    private static AppIconCache? _cache;
    private static DispatcherQueue? _dispatcher;

    /// <summary>Called once on the UI thread at startup.</summary>
    public static void Initialize(AppIconCache cache, DispatcherQueue dispatcher)
    {
        _cache = cache;
        _dispatcher = dispatcher;
    }

    /// <summary>
    /// Keeps the icon of the app a dictation was just pasted into. Runs on a worker thread; the
    /// rows already showing that app pick the icon up when it is written.
    /// </summary>
    public static void Remember(DictationApp? app)
    {
        if (app is null || _cache is not { } cache || _dispatcher is not { } dispatcher) return;
        _ = Task.Run(() =>
        {
            if (!cache.Save(app) || cache.PathFor(app.Id) is not { } path) return;
            dispatcher.TryEnqueue(() =>
            {
                if (Images.TryGetValue(app.Id, out var image) && image.UriSource is null) image.UriSource = new Uri(path);
            });
        });
    }

    /// <summary>The row's icon (UI thread). Null for a dictation that was not pasted into an app.</summary>
    public static ImageSource? Source(string? appId)
    {
        if (string.IsNullOrEmpty(appId) || _cache?.PathFor(appId) is not { } path) return null;
        if (!Images.TryGetValue(appId, out var image))
        {
            // Decoded at the 20px row size in logical pixels, so it stays sharp at any display scale.
            image = new BitmapImage { DecodePixelWidth = 20, DecodePixelType = DecodePixelType.Logical };
            if (File.Exists(path)) image.UriSource = new Uri(path);
            Images[appId] = image;
        }
        return image;
    }

    public static Visibility Visibility(string? appId) =>
        string.IsNullOrEmpty(appId) ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

    public static string Description(string? appName) =>
        string.IsNullOrWhiteSpace(appName) ? "" : $"Pasted into {appName}";
}
