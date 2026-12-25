using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Muesli.Windows.Core.Services;
using Windows.Foundation;
using Color = Windows.UI.Color;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class IndicatorStylePicker : UserControl
{
    private const double PillScale = 1.5;
    private const double SpeakingLevel = 0.7;
    private const double PreviewWidth = 240;
    private const double PreviewHeight = 200;

    public static readonly DependencyProperty SelectedIndexProperty = DependencyProperty.Register(
        nameof(SelectedIndex), typeof(int), typeof(IndicatorStylePicker),
        new PropertyMetadata(-1, (picker, _) => ((IndicatorStylePicker)picker).CheckSelected()));

    public IndicatorStylePicker()
    {
        InitializeComponent();
        ShowRecordingColor(null);
    }

    public int SelectedIndex
    {
        get => (int)GetValue(SelectedIndexProperty);
        set => SetValue(SelectedIndexProperty, value);
    }

    public void ShowRecordingColor(string? hex)
    {
        var recording = uint.TryParse(hex, NumberStyles.HexNumber, null, out var rgb) ? rgb : 0x1E1E2E;
        ClassicCard.Content = Preview(IdlePill(), recording);
        MinimalCard.Content = Preview(RestingBar(), recording);
    }

    private void CheckSelected()
    {
        ClassicCard.IsChecked = SelectedIndex == 0;
        MinimalCard.IsChecked = SelectedIndex == 1;
    }

    private void Card_Checked(object sender, RoutedEventArgs e) => SelectedIndex = ReferenceEquals(sender, MinimalCard) ? 1 : 0;

    private static Border Preview(FrameworkElement atRest, uint recording)
    {
        var samples = new StackPanel
        {
            Width = PreviewWidth,
            Spacing = 18,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { Sample("At rest", atRest), Sample("Recording", RecordingPill(recording)) }
        };
        AutomationProperties.SetAccessibilityView(samples, AccessibilityView.Raw);
        return new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1),
                GradientStops = { new GradientStop { Color = Gray(0xA3), Offset = 0 }, new GradientStop { Color = Gray(0xC2), Offset = 1 } }
            },
            Child = new Viewbox { StretchDirection = StretchDirection.DownOnly, Child = new Grid { Height = PreviewHeight, Children = { samples } } }
        };
    }

    private static StackPanel Sample(string label, FrameworkElement pill)
    {
        var text = new TextBlock { Text = label, FontSize = 11, Foreground = Fill(0xB3, 0), HorizontalAlignment = HorizontalAlignment.Center };
        AutomationProperties.SetAccessibilityView(text, AccessibilityView.Raw);
        return new StackPanel { Spacing = 12, Children = { text, new Grid { Height = 42, Children = { pill } } } };
    }

    private static Border Pill(double width, double height, Brush fill, double borderOpacity, UIElement content) => new()
    {
        Width = width * PillScale,
        Height = height * PillScale,
        CornerRadius = new CornerRadius(height * PillScale / 2),
        Background = fill,
        BorderBrush = Fill((byte)(255 * borderOpacity), 0xFFFFFF),
        BorderThickness = new Thickness(1),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Child = content
    };

    private static Border IdlePill()
    {
        var (alpha, red, green, blue) = FloatingIndicatorLayout.GlassFill(FloatingIndicatorLayout.GlassTintRgb, 0.44);
        var (barWidth, gap, heights) = FloatingIndicatorLayout.BrandMarkGeometry(FloatingIndicatorLayout.IdleBrandMarkSize * PillScale, 1);
        var mark = Bars(heights.Select(height => (barWidth, height)), gap, 0xE6);
        return Pill(44, 28, new SolidColorBrush(Color.FromArgb(alpha, red, green, blue)), 0.22, mark);
    }

    private static Border RestingBar() => new()
    {
        Width = FloatingIndicatorLayout.MinimalGripLength * PillScale,
        Height = FloatingIndicatorLayout.MinimalGripThickness * PillScale,
        CornerRadius = new CornerRadius(FloatingIndicatorLayout.MinimalGripThickness * PillScale / 2),
        Background = Fill(0xD1, 0x696969),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };

    private static Border RecordingPill(uint color)
    {
        var (barWidth, pitch) = IndicatorWaveform.BarGeometry(1);
        var bars = Bars(Enumerable.Range(0, IndicatorWaveform.BarCount)
            .Select(index => (barWidth * PillScale, IndicatorWaveform.LevelBarHeight(SpeakingLevel, index) * PillScale)), (pitch - barWidth) * PillScale, 0xB8);
        var cancel = new FontIcon { Glyph = "\uE711", FontSize = 7 * PillScale, Foreground = Fill(0x73, 0xFFFFFF), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(8 * PillScale, 0, 0, 0) };
        var stop = new Rectangle { Width = 6 * PillScale, Height = 6 * PillScale, RadiusX = 1.5, RadiusY = 1.5, Fill = Fill(0xD9, 0xFFFFFF), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 8 * PillScale, 0) };
        return Pill(76, 22, Fill((byte)(255 * 0.85), color), 0.16, new Grid { Children = { cancel, bars, stop } });
    }

    private static StackPanel Bars(IEnumerable<(double Width, double Height)> bars, double gap, byte alpha)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = gap, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (width, height) in bars)
            row.Children.Add(new Rectangle { Width = width, Height = height, RadiusX = width / 2, RadiusY = width / 2, Fill = Fill(alpha, 0xFFFFFF), VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    private static Color Gray(byte level) => Color.FromArgb(0xFF, level, level, level);

    private static SolidColorBrush Fill(byte alpha, uint rgb) =>
        new(Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
}
