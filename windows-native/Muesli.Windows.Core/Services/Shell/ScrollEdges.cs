namespace Muesli.Windows.Services.Shell;

public readonly record struct ScrollEdges(bool HasContentAbove, bool HasContentBelow)
{
    public const double StartTolerance = 1;
    public const double EndPadding = 8;

    public static ScrollEdges At(double offset, double scrollableHeight) =>
        new(offset > StartTolerance, scrollableHeight - offset > EndPadding);
}
