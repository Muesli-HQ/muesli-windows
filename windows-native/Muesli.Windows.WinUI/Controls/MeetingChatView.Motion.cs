using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;

namespace Muesli.Windows.WinUI.Controls;

/// <summary>The chat's two animations. Both are skipped when Windows has animation effects turned off.</summary>
public sealed partial class MeetingChatView
{
    private static readonly TimeSpan SweepDuration = TimeSpan.FromSeconds(1.8);

    private static bool MotionAllowed => new UISettings().AnimationsEnabled;

    /// <summary>
    /// macOS AIShimmer (AIElementsSwift, e4a58e1): a highlight that travels through status text while a request
    /// is active. It runs only while the text is on screen. The position follows the clock, so text that is
    /// drawn again mid-sweep carries on from the same place.
    /// </summary>
    private TextBlock Shimmer(TextBlock text)
    {
        // The gradient spans the element, so the element must be no wider than its text.
        text.HorizontalAlignment = HorizontalAlignment.Left;
        Storyboard? sweep = null;
        void Start()
        {
            sweep?.Stop();
            sweep = null;
            var muted = Secondary;
            text.Foreground = muted;
            if (!text.IsLoaded || text.Visibility != Visibility.Visible || !MotionAllowed || muted is not SolidColorBrush { Color: var edge } || Primary is not SolidColorBrush { Color: var highlight }) return;
            var travel = new TranslateTransform { X = -0.6 };
            text.Foreground = new LinearGradientBrush
            {
                StartPoint = new(0, 0.5), EndPoint = new(0.6, 0.5), RelativeTransform = travel,
                GradientStops = { new GradientStop { Color = edge, Offset = 0 }, new GradientStop { Color = highlight, Offset = 0.5 }, new GradientStop { Color = edge, Offset = 1 } }
            };
            // It starts and ends outside the text, so the next sweep begins without a jump.
            var move = new DoubleAnimation { From = -0.6, To = 1, Duration = SweepDuration, RepeatBehavior = RepeatBehavior.Forever, EnableDependentAnimation = true };
            Storyboard.SetTarget(move, travel);
            Storyboard.SetTargetProperty(move, "X");
            sweep = new Storyboard { Children = { move } };
            sweep.Begin();
            sweep.Seek(TimeSpan.FromMilliseconds(Environment.TickCount64 % (long)SweepDuration.TotalMilliseconds));
        }
        text.Loaded += (_, _) => Start();
        text.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => Start());
        text.Unloaded += (_, _) =>
        {
            if (text.IsLoaded) return;
            sweep?.Stop();
            sweep = null;
        };
        return text;
    }

    /// <summary>macOS MeetingChatCopyButton: the icon fades and grows into the one that replaces it.</summary>
    private static void SwapGlyph(FontIcon icon, string glyph)
    {
        icon.Glyph = glyph;
        if (!MotionAllowed) return;
        var scale = new ScaleTransform();
        icon.RenderTransformOrigin = new(0.5, 0.5);
        icon.RenderTransform = scale;
        var swap = new Storyboard();
        foreach (var (target, property, from) in new (DependencyObject, string, double)[] { (icon, "Opacity", 0), (scale, "ScaleX", 0.8), (scale, "ScaleY", 0.8) })
        {
            var change = new DoubleAnimation { From = from, To = 1, Duration = TimeSpan.FromMilliseconds(180), EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
            Storyboard.SetTarget(change, target);
            Storyboard.SetTargetProperty(change, property);
            swap.Children.Add(change);
        }
        swap.Begin();
    }
}
