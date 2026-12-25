using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Muesli.Windows.Services;
using Windows.UI.ViewManagement;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class TourPicture : UserControl
{
    private const string PauseGlyph = "\uE769";
    private const string ReplayGlyph = "\uE72C";
    private readonly DispatcherTimer _finished = new();
    private FeatureTourPicture? _picture;

    public TourPicture()
    {
        InitializeComponent();
        _finished.Tick += (_, _) => ShowStill();
        Unloaded += (_, _) => _finished.Stop();
    }

    public void Show(FeatureTourPicture? picture)
    {
        _finished.Stop();
        _picture = picture;
        Picture.Source = null;
        Visibility = picture is null ? Visibility.Collapsed : Visibility.Visible;
        if (picture is null) return;
        var animate = new UISettings().AnimationsEnabled;
        PlayButton.Visibility = animate ? Visibility.Visible : Visibility.Collapsed;
        if (animate) Play();
        else ShowStill();
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (_finished.IsEnabled) ShowStill();
        else Play();
    }

    private void Play()
    {
        if (_picture is not { } picture) return;
        var clip = new BitmapImage { UriSource = Asset(picture.Name, "gif") };
        Picture.Source = clip;
        _finished.Interval = picture.Length;
        _finished.Start();
        ShowButton(PauseGlyph, "Pause feature demo");
    }

    private void ShowStill()
    {
        _finished.Stop();
        if (_picture is not { } picture) return;
        Picture.Source = new BitmapImage(Asset(picture.Name, "png"));
        ShowButton(ReplayGlyph, "Replay feature demo");
    }

    private void ShowButton(string glyph, string label)
    {
        PlayIcon.Glyph = glyph;
        AutomationProperties.SetName(PlayButton, label);
        ToolTipService.SetToolTip(PlayButton, label);
    }

    private static Uri Asset(string name, string extension) => new($"ms-appx:///Assets/Tour/{name}.{extension}");
}
