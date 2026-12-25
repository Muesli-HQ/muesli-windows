using System.Drawing.Imaging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Muesli.Windows.ComputerUse;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;
using Muesli.Windows.WinUI.Themes;
using Windows.Graphics.Capture;

namespace Muesli.Windows.WinUI.Controls;

/// <summary>A window or display the user can record; the capture item is created only on confirm.</summary>
public sealed record MeetingScreenSource(string Id, string Title, string Subtitle, bool IsDisplay, long WindowId, ulong DisplayId, CuaRect Frame, int ProcessId = 0)
{
    public string DisplayName => IsDisplay ? Title : $"{Title} · {Subtitle}";

    public GraphicsCaptureItem? CreateItem() => IsDisplay
        ? GraphicsCaptureItem.TryCreateFromDisplayId(new global::Windows.Graphics.DisplayId(DisplayId))
        : GraphicsCaptureItem.TryCreateFromWindowId(new global::Windows.UI.WindowId((ulong)WindowId));
}

/// <summary>
/// Port of macOS MeetingScreenSourcePicker (2f10b23d): a preview grid of windows and displays, an
/// optional local announcement, and an explicit "Record Screen" confirm. Previews are transient
/// in-memory images; system utility windows and Muesli's own windows are excluded.
/// </summary>
public static class MeetingScreenSourcePicker
{
    public static IReadOnlyList<MeetingScreenSource> Sources()
    {
        var windows = Win32Desktop.ListWindows()
            .Where(window => window.Frame.Width > 100 && window.Frame.Height > 100 && !Win32Desktop.IsMinimized(window.Id))
            .Select(window => new MeetingScreenSource($"window-{window.Id}", window.AppName,
                window.Title.Length > 0 ? window.Title : "Untitled window", false, window.Id, 0, window.Frame, window.ProcessId))
            .OrderBy(source => source.Title, StringComparer.CurrentCultureIgnoreCase);
        var displays = Microsoft.UI.Windowing.DisplayArea.FindAll().Select((area, index) => new MeetingScreenSource(
            $"display-{area.DisplayId.Value}", $"Display {index + 1}", $"{area.OuterBounds.Width} × {area.OuterBounds.Height}", true, 0,
            area.DisplayId.Value, new CuaRect(area.OuterBounds.X, area.OuterBounds.Y, area.OuterBounds.Width, area.OuterBounds.Height)));
        return [.. windows, .. displays];
    }

    /// <summary>The chosen source and whether to play the announcement, or null when cancelled.</summary>
    public static async Task<(MeetingScreenSource Source, bool Announce)?> PickAsync(XamlRoot root, IReadOnlyList<MeetingScreenSource> sources)
    {
        var width = Math.Clamp(root.Size.Width - DialogChrome, MinContentWidth, MaxContentWidth);
        var columns = Math.Max(1, Math.Floor((width + TileGap) / (MinTileWidth + TileGap)));
        var tileWidth = Math.Floor((width + TileGap) / columns - TileGap);
        MeetingScreenSource? selected = null;
        var tiles = new GridView
        {
            Width = width + TileGap,
            Margin = new Thickness(0, 0, -TileGap, 0),
            SelectionMode = ListViewSelectionMode.Single,
            Height = Math.Clamp(root.Size.Height - ReservedHeight, MinGridHeight, MaxGridHeight),
            Padding = new Thickness(0),
            ItemContainerTransitions = []
        };
        StyleSelection(tiles);
        AutomationProperties.SetName(tiles, "Windows and displays");
        AutomationProperties.SetAutomationId(tiles, "ScreenSourceGrid");
        var empty = Text("No windows are available. Choose an entire display instead.", "MuesliCalloutStyle");
        var kinds = new SelectorBar { Items = { new SelectorBarItem { Text = "Windows", IsSelected = true }, new SelectorBarItem { Text = "Entire displays" } } };
        AutomationProperties.SetName(kinds, "What to show");
        AutomationProperties.SetAutomationId(kinds, "ScreenSourceKind");
        var announce = new CheckBox { Content = "Play \u201CThis meeting is being recorded\u201D" };
        AutomationProperties.SetAutomationId(announce, "ScreenSourceAnnounce");
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = ThemeBrushes.CurrentTheme,
            Title = new TextBlock { Text = "Choose what to record", Style = Resource<Style>("MuesliTitle2Style"), FontFamily = Resource<FontFamily>("MuesliFontFamilyBold"), FontWeight = Microsoft.UI.Text.FontWeights.Bold },
            PrimaryButtonText = "Record Screen",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            Content = new StackPanel
            {
                Spacing = 16, Width = width,
                Children =
                {
                    Text("Screen and meeting audio are saved on this PC.", "MuesliCalloutStyle"),
                    new Border { Child = kinds, HorizontalAlignment = HorizontalAlignment.Left, Style = Resource<Style>("MuesliSegmentedContainerStyle") },
                    new Grid { Children = { tiles, empty } },
                    new StackPanel
                    {
                        Spacing = 4,
                        Children = { announce, Text("Let participants know before recording. Playback on this PC may not reach remote participants.", "MuesliCaptionStyle") }
                    }
                }
            }
        };
        dialog.Resources["ContentDialogMaxWidth"] = MaxContentWidth + DialogChrome;

        void Render()
        {
            tiles.Items.Clear();
            selected = null;
            dialog.IsPrimaryButtonEnabled = false;
            var showDisplays = ReferenceEquals(kinds.SelectedItem, kinds.Items[1]);
            var visible = sources.Where(source => source.IsDisplay == showDisplays).ToList();
            empty.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var source in visible) tiles.Items.Add(Tile(source, tileWidth));
        }
        kinds.SelectionChanged += (_, _) => Render();
        tiles.SelectionChanged += (_, _) =>
        {
            selected = (tiles.SelectedItem as GridViewItem)?.Tag as MeetingScreenSource;
            dialog.IsPrimaryButtonEnabled = selected is not null;
        };
        Render();
        var result = await dialog.ShowInTurnAsync();
        return result == ContentDialogResult.Primary && selected is not null ? (selected, announce.IsChecked == true) : null;
    }

    private const double DialogChrome = 60;
    private const double MinContentWidth = 420;
    private const double MaxContentWidth = 652;
    private const double ReservedHeight = 400;
    private const double MinGridHeight = 180;
    private const double MaxGridHeight = 330;
    private const double MinTileWidth = 200;
    private const double TileGap = 12;
    private const double ThumbnailHeight = 120;
    private static readonly AppIconCache Icons = new(Path.Combine(Path.GetTempPath(), "Muesli", "app-icons"));

    private static T Resource<T>(string key) => (T)Application.Current.Resources[key];

    private static TextBlock Text(string text, string style) => new() { Text = text, Style = Resource<Style>(style), TextWrapping = TextWrapping.Wrap };

    private static void StyleSelection(GridView tiles)
    {
        tiles.Resources["GridViewItemSelectionCheckMarkVisualEnabled"] = false;
        tiles.Resources["GridViewItemCornerRadius"] = new CornerRadius(12);
        tiles.Resources["GridViewItemBackground"] = ThemeBrushes.Get("MuesliSurfacePrimaryBrush");
        tiles.Resources["GridViewItemBackgroundPointerOver"] = ThemeBrushes.Get("MuesliControlHoverBrush");
        foreach (var state in new[] { "Selected", "SelectedPointerOver", "SelectedPressed" })
        {
            tiles.Resources[$"GridViewItemBackground{state}"] = ThemeBrushes.Get("MuesliAccentMutedBrush");
            tiles.Resources[$"GridViewItem{state}BorderBrush"] = ThemeBrushes.Get("MuesliAccentBrush");
            tiles.Resources[$"GridViewItem{state}InnerBorderBrush"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
    }

    private static GridViewItem Tile(MeetingScreenSource source, double width)
    {
        var image = new Image { Stretch = Stretch.Uniform };
        var progress = new ProgressRing { Width = 20, Height = 20, IsActive = true };
        AutomationProperties.SetAccessibilityView(progress, AccessibilityView.Raw);
        var preview = new Grid
        {
            Height = ThumbnailHeight, CornerRadius = new CornerRadius(8),
            Background = ThemeBrushes.Get("MuesliBackgroundDeepBrush"),
            Children = { progress, image }
        };
        _ = LoadPreviewAsync(source, image, preview, progress);
        var title = Text(source.Title, "MuesliHeadlineStyle");
        title.TextWrapping = TextWrapping.NoWrap;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.VerticalAlignment = VerticalAlignment.Center;
        var subtitle = Text(source.Subtitle, "MuesliCaptionStyle");
        subtitle.TextWrapping = TextWrapping.NoWrap;
        subtitle.TextTrimming = TextTrimming.CharacterEllipsis;
        var heading = new Grid { ColumnSpacing = 8, ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition() } };
        heading.Children.Add(Icon(source));
        Grid.SetColumn(title, 1);
        heading.Children.Add(title);
        var tile = new GridViewItem
        {
            Tag = source,
            Width = width,
            Margin = new Thickness(0, 0, TileGap, TileGap),
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new Border
            {
                Padding = new Thickness(9), CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1), BorderBrush = ThemeBrushes.Get("MuesliBorderBrush"),
                Child = new StackPanel { Spacing = 8, Children = { preview, heading, subtitle } }
            }
        };
        AutomationProperties.SetName(tile, $"{source.Title}, {source.Subtitle}");
        ToolTipService.SetToolTip(tile, source.DisplayName);
        return tile;
    }

    private static FrameworkElement Icon(MeetingScreenSource source)
    {
        var icon = new Image { Width = 18, Height = 18, Visibility = Visibility.Collapsed };
        var glyph = new FontIcon { Glyph = source.IsDisplay ? "\uE7F4" : "\uE737", FontSize = 16 };
        if (source.ProcessId > 0) _ = LoadIconAsync(source.ProcessId, icon, glyph);
        return new Grid { VerticalAlignment = VerticalAlignment.Center, Children = { glyph, icon } };
    }

    private static async Task LoadIconAsync(int processId, Image icon, FontIcon glyph)
    {
        try
        {
            if (await Task.Run(() => ReadAppIcon(processId)) is not { } bytes) return;
            icon.Source = await DecodeAsync(bytes);
            icon.Visibility = Visibility.Visible;
            glyph.Visibility = Visibility.Collapsed;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException) { }
    }

    private static byte[]? ReadAppIcon(int processId)
    {
        if (DictationApps.FromExecutable(ExecutablePath(processId), null, null) is not { } app) return null;
        Icons.Save(app);
        return Icons.PathFor(app.Id) is { } path && File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    private static string? ExecutablePath(int processId)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return process.MainModule?.FileName;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    private static async Task LoadPreviewAsync(MeetingScreenSource source, Image image, Grid host, ProgressRing progress)
    {
        try
        {
            var bytes = await Task.Run(() =>
            {
                using var bitmap = source.IsDisplay ? Win32Desktop.CaptureScreen(source.Frame) : Win32Desktop.CaptureWindow(source.WindowId, source.Frame);
                if (bitmap is null) return null;
                var scale = Math.Min(1.0, 440.0 / bitmap.Width);
                using var small = new System.Drawing.Bitmap(bitmap, Math.Max(1, (int)(bitmap.Width * scale)), Math.Max(1, (int)(bitmap.Height * scale)));
                using var stream = new MemoryStream();
                small.Save(stream, ImageFormat.Png);
                return stream.ToArray();
            });
            if (bytes is null) { host.Children.Add(Unavailable()); return; }
            image.Source = await DecodeAsync(bytes);
        }
        catch (Exception) { host.Children.Add(Unavailable()); }
        finally { host.Children.Remove(progress); }
    }

    private static async Task<BitmapImage> DecodeAsync(byte[] png)
    {
        var image = new BitmapImage();
        using var memory = new MemoryStream(png);
        await image.SetSourceAsync(memory.AsRandomAccessStream());
        return image;
    }

    private static TextBlock Unavailable()
    {
        var text = Text("Preview unavailable", "MuesliCaptionStyle");
        text.HorizontalAlignment = HorizontalAlignment.Center;
        text.VerticalAlignment = VerticalAlignment.Center;
        return text;
    }
}
