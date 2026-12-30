namespace Muesli.Windows.Core.Services;

/// <summary>Column and arrow-key arithmetic for a group of equal choices that wraps when narrow.</summary>
public static class ChoiceGridLayout
{
    /// <summary>How many equal columns fit: at least one, never more than there are choices.</summary>
    public static int Columns(double width, double minItemWidth, double spacing, int count)
    {
        if (count <= 1) return 1;
        if (double.IsPositiveInfinity(width)) return count;
        if (!(width > 0) || !(minItemWidth > 0)) return 1;
        return Math.Clamp((int)Math.Floor((width + spacing) / (minItemWidth + spacing)), 1, count);
    }

    /// <summary>
    /// The choice an arrow key moves to. Like any radio group it follows reading order and wraps at
    /// both ends; <paramref name="step"/> is 1 for Right and Down, -1 for Left and Up.
    /// </summary>
    public static int Step(int index, int step, int count) =>
        count <= 0 ? -1 : (((index + step) % count) + count) % count;
}
