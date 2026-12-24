namespace Muesli.Windows.Services.Shell;

public enum TourCalloutEdge
{
    Above,
    Below,
    Leading,
    Trailing
}

public readonly record struct TourRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;

    public double Bottom => Y + Height;

    public TourRect Expand(double amount) => new(X - amount, Y - amount, Width + amount * 2, Height + amount * 2);

    public bool Contains(TourRect other) =>
        other.X >= X && other.Y >= Y && other.Right <= Right && other.Bottom <= Bottom;

    public double Overlap(TourRect other) =>
        Math.Max(0, Math.Min(Right, other.Right) - Math.Max(X, other.X)) *
        Math.Max(0, Math.Min(Bottom, other.Bottom) - Math.Max(Y, other.Y));

    public bool IsCloseTo(TourRect other, double tolerance = 0.5) =>
        Math.Abs(X - other.X) <= tolerance &&
        Math.Abs(Y - other.Y) <= tolerance &&
        Math.Abs(Width - other.Width) <= tolerance &&
        Math.Abs(Height - other.Height) <= tolerance;
}

public static class TourCalloutLayout
{
    public const double Margin = 20;
    public const double Gap = 24;
    public const double SpotlightPadding = 8;

    public static TourRect Place(
        TourRect? spotlight,
        double containerWidth,
        double containerHeight,
        double calloutWidth,
        double calloutHeight,
        IReadOnlyList<TourCalloutEdge> preferredEdges)
    {
        var centered = new TourRect(
            (containerWidth - calloutWidth) / 2, (containerHeight - calloutHeight) / 2, calloutWidth, calloutHeight);
        if (spotlight is not { } target || preferredEdges.Count == 0) return centered;

        var bounds = new TourRect(
            Margin, Margin, Math.Max(0, containerWidth - Margin * 2), Math.Max(0, containerHeight - Margin * 2));
        var candidates = preferredEdges.Select(edge => At(edge, target, calloutWidth, calloutHeight)).ToArray();
        foreach (var candidate in candidates)
            if (bounds.Contains(candidate)) return candidate;
        return candidates.Select(candidate => Clamp(candidate, bounds)).MinBy(candidate => candidate.Overlap(target));
    }

    private static TourRect At(TourCalloutEdge edge, TourRect target, double width, double height)
    {
        var alignedX = target.X + (target.Width - width) / 2;
        var alignedY = target.Y + (target.Height - height) / 2;
        return edge switch
        {
            TourCalloutEdge.Above => new TourRect(alignedX, target.Y - Gap - height, width, height),
            TourCalloutEdge.Below => new TourRect(alignedX, target.Bottom + Gap, width, height),
            TourCalloutEdge.Leading => new TourRect(target.X - Gap - width, alignedY, width, height),
            _ => new TourRect(target.Right + Gap, alignedY, width, height)
        };
    }

    private static TourRect Clamp(TourRect rect, TourRect bounds) => rect with
    {
        X = ClampCoordinate(rect.X, rect.Width, bounds.X, bounds.Width),
        Y = ClampCoordinate(rect.Y, rect.Height, bounds.Y, bounds.Height)
    };

    private static double ClampCoordinate(double start, double length, double boundsStart, double boundsLength) =>
        length > boundsLength
            ? boundsStart + (boundsLength - length) / 2
            : Math.Clamp(start, boundsStart, boundsStart + boundsLength - length);
}
