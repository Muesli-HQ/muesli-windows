using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Muesli.Windows.WinUI.Themes;

public sealed class ButtonChrome : DependencyObject
{
    public static readonly DependencyProperty HoverOverlayProperty = Register("HoverOverlay");
    public static readonly DependencyProperty PressedOverlayProperty = Register("PressedOverlay");
    public static readonly DependencyProperty LipProperty = Register("Lip");
    public static readonly DependencyProperty RimProperty = Register("Rim");

    private ButtonChrome()
    {
    }

    public static Brush? GetHoverOverlay(DependencyObject element) => (Brush?)element.GetValue(HoverOverlayProperty);

    public static void SetHoverOverlay(DependencyObject element, Brush? value) => element.SetValue(HoverOverlayProperty, value);

    public static Brush? GetPressedOverlay(DependencyObject element) => (Brush?)element.GetValue(PressedOverlayProperty);

    public static void SetPressedOverlay(DependencyObject element, Brush? value) => element.SetValue(PressedOverlayProperty, value);

    public static Brush? GetLip(DependencyObject element) => (Brush?)element.GetValue(LipProperty);

    public static void SetLip(DependencyObject element, Brush? value) => element.SetValue(LipProperty, value);

    public static Brush? GetRim(DependencyObject element) => (Brush?)element.GetValue(RimProperty);

    public static void SetRim(DependencyObject element, Brush? value) => element.SetValue(RimProperty, value);

    private static DependencyProperty Register(string name) =>
        DependencyProperty.RegisterAttached(name, typeof(Brush), typeof(ButtonChrome), new PropertyMetadata(null));
}
