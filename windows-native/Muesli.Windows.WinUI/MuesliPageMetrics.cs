using Microsoft.UI.Xaml;

namespace Muesli.Windows.WinUI;

internal static class MuesliPageMetrics
{
    private const double CompactContentWidth = 700;
    private const double MediumContentWidth = 900;

    public static bool IsCompact(double contentWidth) => contentWidth > 0 && contentWidth < CompactContentWidth;

    public static bool IsMedium(double contentWidth) =>
        contentWidth >= CompactContentWidth && contentWidth < MediumContentWidth;

    public static Thickness ContentPadding(double contentWidth) =>
        (Thickness)Application.Current.Resources["MuesliPageContentPadding"];
}
