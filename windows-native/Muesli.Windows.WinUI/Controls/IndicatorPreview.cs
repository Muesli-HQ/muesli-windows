using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Muesli.Windows.Core.Services;
using Muesli.Windows.WinUI.Indicator;
using Windows.UI.ViewManagement;
using Color = Windows.UI.Color;

namespace Muesli.Windows.WinUI.Controls;

/// <summary>
/// One indicator style as it looks idle and while listening, drawn at full size with the floating
/// indicator's own geometry, colours and content. Nothing here listens or moves.
/// </summary>
/// <remarks>Its text is hidden from assistive technology: the named choice around it says it all.</remarks>
public sealed partial class IndicatorPreview : Grid
{
    /// <summary>The saved accent; the listening pill is filled with it.</summary>
    public static readonly DependencyProperty AccentHexProperty = DependencyProperty.Register(
        nameof(AccentHex), typeof(string), typeof(IndicatorPreview),
        new PropertyMetadata("", (sender, _) => ((IndicatorPreview)sender).Rebuild()));

    private XamlRoot? _root;
    private double _scale;

    public IndicatorPreview()
    {
        Loaded += (_, _) =>
        {
            if (_root is not null) _root.Changed -= OnRootChanged;
            _root = XamlRoot;
            _root.Changed += OnRootChanged;
            Rebuild();
        };
        Unloaded += (_, _) =>
        {
            if (_root is not null) _root.Changed -= OnRootChanged;
            _root = null;
        };
        ActualThemeChanged += (_, _) => Rebuild();
    }

    public string AccentHex
    {
        get => (string)GetValue(AccentHexProperty);
        set => SetValue(AccentHexProperty, value);
    }

    /// <summary>Minimal rests as a grip; both styles listen in the same pill.</summary>
    public bool IsMinimal { get; set; }

    // The marks are snapped to whole pixels, so a display with another scale needs them redrawn.
    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (sender.RasterizationScale != _scale) Rebuild();
    }

    private void Rebuild()
    {
        if (_root is null) return;
        _scale = _root.RasterizationScale;
        var highContrast = new AccessibilitySettings().HighContrast;
        var ink = highContrast
            ? FloatingIndicatorWindow.ContentBrush(true)
            : new SolidColorBrush(Color.FromArgb(0xD9, 0, 0, 0));

        // The indicator floats over other apps, so it is shown on a neutral desktop in both themes.
        Background = highContrast
            ? new SolidColorBrush(new UISettings().UIElementColor(UIElementType.Window))
            : new LinearGradientBrush
            {
                StartPoint = new(0, 0),
                EndPoint = new(1, 1),
                GradientStops =
                {
                    new GradientStop { Color = Color.FromArgb(0xFF, 0xA6, 0xA6, 0xA6), Offset = 0 },
                    new GradientStop { Color = Color.FromArgb(0xFF, 0xC2, 0xC2, 0xC2), Offset = 1 }
                }
            };

        var stack = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(Caption("Idle", ink));
        stack.Children.Add(Slot(Idle(highContrast)));
        stack.Children.Add(Caption("Listening", ink));
        stack.Children.Add(Slot(Listening(highContrast)));
        Children.Clear();
        Children.Add(stack);
    }

    private static TextBlock Caption(string text, Brush ink)
    {
        var caption = new TextBlock
        {
            Text = text,
            FontSize = 11,
            Foreground = ink,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        AutomationProperties.SetAccessibilityView(caption, AccessibilityView.Raw);
        return caption;
    }

    /// <summary>Equal heights, so the two styles line up side by side.</summary>
    private static Grid Slot(FrameworkElement content) => new()
    {
        Height = FloatingIndicatorLayout.CompactIdleHeight,
        Children = { content }
    };

    private FrameworkElement Idle(bool highContrast)
    {
        // Contrast themes rest in the classic pill whichever style is chosen.
        if (IsMinimal && !highContrast) return FloatingIndicatorWindow.MinimalGrip();
        var pill = Pill(
            FloatingIndicatorState.Idle,
            FloatingIndicatorLayout.CompactIdleWidth, FloatingIndicatorLayout.CompactIdleHeight, FloatingIndicatorLayout.CompactIdleRadius,
            FloatingIndicatorWindow.BrandMark(FloatingIndicatorLayout.IdleBrandMarkSize, _scale,
                highContrast ? FloatingIndicatorWindow.ContentBrush(true) : null),
            highContrast);
        pill.Opacity = FloatingIndicatorLayout.WindowAlpha(FloatingIndicatorState.Idle, hovered: false);
        return pill;
    }

    private Border Listening(bool highContrast)
    {
        var brush = FloatingIndicatorWindow.ContentBrush(highContrast);
        var bars = new WaveformBars(brush.Color, _scale);
        // A steady speaking level.
        for (var index = 0; index < bars.Count; index++)
            bars.Draw(index, IndicatorWaveform.LevelBarHeight(0.8, index), IndicatorWaveform.LevelOpacity);
        var content = FloatingIndicatorWindow.RecordingContent(brush, bars, isMeeting: false, highContrast);
        foreach (var glyph in content.Children.OfType<TextBlock>())
            AutomationProperties.SetAccessibilityView(glyph, AccessibilityView.Raw);
        return Pill(
            FloatingIndicatorState.Recording,
            FloatingIndicatorLayout.LiveWidth, FloatingIndicatorLayout.LiveHeight, FloatingIndicatorLayout.LiveRadius,
            content, highContrast);
    }

    private Border Pill(FloatingIndicatorState state, double width, double height, double radius, UIElement content, bool highContrast) => new()
    {
        Width = width,
        Height = height,
        CornerRadius = new CornerRadius(radius),
        BorderThickness = new Thickness(1),
        BorderBrush = FloatingIndicatorWindow.PillBorder(state, hovered: false, highContrast),
        Background = FloatingIndicatorWindow.PillFill(state, hovered: false, highContrast, AccentHex),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Child = content
    };
}
