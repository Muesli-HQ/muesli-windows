using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace Muesli.Windows.WinUI.Controls;

internal static class SoftShadow
{
    public static void Cast(Shape shape, Color color, float blur, float drop)
    {
        var compositor = ElementCompositionPreview.GetElementVisual(shape).Compositor;
        var shadow = compositor.CreateDropShadow();
        shadow.Color = color;
        shadow.BlurRadius = blur;
        shadow.Offset = new Vector3(0, drop, 0);
        var visual = compositor.CreateSpriteVisual();
        visual.Shadow = shadow;
        ElementCompositionPreview.SetElementChildVisual(shape, visual);

        void Fit()
        {
            visual.Size = new Vector2((float)shape.ActualWidth, (float)shape.ActualHeight);
            shadow.Mask = shape.GetAlphaMask();
        }

        shape.SizeChanged += (_, _) => Fit();
        Fit();
    }
}
