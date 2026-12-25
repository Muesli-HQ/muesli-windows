using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using Muesli.Windows.WinUI.Themes;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class MicrophoneMeter : UserControl
{
    private const int BarCount = 10;
    private const int LoudBars = 2;
    private const int NormalBars = 5;

    private readonly Rectangle[] _bars = new Rectangle[BarCount];
    private readonly FontIcon _icon = new() { Glyph = "\uE720", FontSize = 11 };
    private readonly TextBlock _label = new() { Style = (Style)Application.Current.Resources["MuesliMetadataStyle"] };
    private readonly Border _frame;

    public MicrophoneMeter()
    {
        IsTabStop = false;
        var bars = new StackPanel { Spacing = 2.5, HorizontalAlignment = HorizontalAlignment.Center };
        for (var index = BarCount - 1; index >= 0; index--)
        {
            _bars[index] = new Rectangle { Width = 24, Height = 3.5, RadiusX = 1.75, RadiusY = 1.75 };
            bars.Children.Add(_bars[index]);
        }
        var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, HorizontalAlignment = HorizontalAlignment.Center };
        status.Children.Add(_icon);
        status.Children.Add(_label);
        var column = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        column.Children.Add(bars);
        column.Children.Add(status);
        _frame = new Border
        {
            Width = 64,
            Height = 92,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Background = Brush("MuesliBackgroundRaisedBrush"),
            Child = column
        };
        Content = _frame;
        Show(0, live: false, heard: false);
    }

    public void Show(double level, bool live, bool heard)
    {
        for (var index = 0; index < BarCount; index++)
        {
            var lit = live && level >= (index + 1.0) / BarCount;
            _bars[index].Fill = Brush(!lit ? "MuesliBorderBrush"
                : index >= BarCount - LoudBars ? "MuesliRecordingBrush"
                : index >= BarCount - NormalBars ? "MuesliSuccessBrush"
                : "MuesliAccentBrush");
        }
        _label.Text = live ? "Live" : heard ? "Ready" : "Mic";
        _label.Foreground = _icon.Foreground = Brush(live ? "MuesliRecordingBrush" : heard ? "MuesliSuccessTextBrush" : "MuesliTextSecondaryBrush");
        _frame.BorderBrush = Brush(live ? "MuesliRecordingBrush" : "MuesliBorderBrush");
        AutomationProperties.SetName(this, live ? "Microphone level, listening" : heard ? "Microphone level, microphone working" : "Microphone level");
    }

    private static Microsoft.UI.Xaml.Media.Brush Brush(string key) => ThemeBrushes.Get(key, ElementTheme.Dark);
}
