using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class WordFlowLayout : NonVirtualizingLayout
{
    private static readonly Size Unbounded = new(double.PositiveInfinity, double.PositiveInfinity);

    public double Spacing { get; set; }

    protected override Size MeasureOverride(NonVirtualizingLayoutContext context, Size availableSize)
    {
        foreach (var child in context.Children) child.Measure(Unbounded);
        var (positions, height) = Flow(context, availableSize.Width);
        var used = positions.Zip(context.Children, (position, child) => position.X + child.DesiredSize.Width).DefaultIfEmpty(0).Max();
        return new Size(double.IsInfinity(availableSize.Width) ? used : Math.Min(used, availableSize.Width), height);
    }

    protected override Size ArrangeOverride(NonVirtualizingLayoutContext context, Size finalSize)
    {
        var (positions, _) = Flow(context, finalSize.Width);
        for (var index = 0; index < positions.Count; index++)
        {
            var child = context.Children[index];
            child.Arrange(new Rect(positions[index], child.DesiredSize));
        }

        return finalSize;
    }

    private (IReadOnlyList<Point> Positions, double Height) Flow(NonVirtualizingLayoutContext context, double width)
    {
        var positions = new List<Point>();
        double x = 0, y = 0, rowHeight = 0;
        foreach (var child in context.Children)
        {
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > width)
            {
                y += rowHeight + Spacing;
                x = rowHeight = 0;
            }

            positions.Add(new Point(x, y));
            x += size.Width + Spacing;
            rowHeight = Math.Max(rowHeight, size.Height);
        }

        return (positions, y + rowHeight);
    }
}
