using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class TargetAppIcon : UserControl
{
    private const double CornerShare = 0.22;
    private const double GlyphShare = 0.6;

    public static readonly DependencyProperty TargetProperty = DependencyProperty.Register(
        nameof(Target), typeof(DictationApp), typeof(TargetAppIcon), new PropertyMetadata(null, (owner, _) => ((TargetAppIcon)owner).Show()));

    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(
        nameof(Size), typeof(double), typeof(TargetAppIcon), new PropertyMetadata(20d, (owner, _) => ((TargetAppIcon)owner).Resize()));

    public TargetAppIcon()
    {
        InitializeComponent();
        Resize();
    }

    public DictationApp? Target
    {
        get => (DictationApp?)GetValue(TargetProperty);
        set => SetValue(TargetProperty, value);
    }

    public double Size
    {
        get => (double)GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    private void Resize()
    {
        Width = Height = Size;
        Placeholder.CornerRadius = new CornerRadius(Size * CornerShare);
        PlaceholderGlyph.FontSize = Size * GlyphShare;
    }

    private void Show()
    {
        Visibility = Target is null ? Visibility.Collapsed : Visibility.Visible;
        var source = AppIcons.Source(Target?.Id);
        Placeholder.Visibility = source is BitmapImage { PixelWidth: > 0 } ? Visibility.Collapsed : Visibility.Visible;
        Icon.Source = source;
        var description = Target is { } app ? $"Dictated into {app.Name}" : "";
        ToolTipService.SetToolTip(this, description.Length > 0 ? description : null);
        AutomationProperties.SetName(this, description);
    }

    private void Icon_ImageOpened(object sender, RoutedEventArgs e) => Placeholder.Visibility = Visibility.Collapsed;
}
