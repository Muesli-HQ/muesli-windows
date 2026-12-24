namespace Muesli.Windows.Services.Shell;

public sealed class SidebarPresentation
{
    public const double CollapsedWidth = 68;
    public const double CollapseDragThreshold = 160;
    public const double DefaultExpandedWidth = 240;
    public const double MinimumExpandedWidth = 240;
    public const double MaximumExpandedWidth = 480;
    public const double MinimumDetailAndDividerWidth = 280;
    public const double KeyboardResizeStep = 20;
    public const double AutomaticCollapseBelow = 880;

    private bool _collapsedByUser;
    private bool _expandedWhileNarrow;
    private double _containerWidth = double.PositiveInfinity;
    private DragStart? _dragStart;
    private DragResolution? _preview;

    public SidebarPresentation(double savedWidth = DefaultExpandedWidth) => PreferredWidth = ClampPreferred(savedWidth);

    public double PreferredWidth { get; private set; }

    public bool IsNarrow => _containerWidth < AutomaticCollapseBelow;

    public bool IsCollapsed => _preview?.IsCollapsed ?? RestingCollapsed;

    public bool IsDragging => _dragStart is not null;

    public double MaximumWidth => Math.Min(
        MaximumExpandedWidth,
        Math.Max(MinimumExpandedWidth, _containerWidth - MinimumDetailAndDividerWidth));

    public double DisplayedWidth => IsCollapsed ? CollapsedWidth : Clamp(_preview?.Width ?? PreferredWidth);

    private bool RestingCollapsed => IsNarrow ? !_expandedWhileNarrow : _collapsedByUser;

    public void UpdateContainerWidth(double width)
    {
        if (!double.IsFinite(width) || width <= 0) return;
        _containerWidth = width;
        if (!IsNarrow) _expandedWhileNarrow = false;
    }

    public void AdoptSavedWidth(double width)
    {
        if (!IsDragging) PreferredWidth = ClampPreferred(width);
    }

    public void Toggle()
    {
        CancelDrag();
        SetCollapsed(!RestingCollapsed);
    }

    public void Expand()
    {
        CancelDrag();
        SetCollapsed(false);
    }

    public void UpdateDrag(double translation) => _preview = Resolve(translation);

    public bool EndDrag(double translation)
    {
        var resolved = Resolve(translation);
        CancelDrag();
        SetCollapsed(resolved.IsCollapsed);
        return resolved.CommitsWidth && Commit(resolved.Width);
    }

    public void CancelDrag()
    {
        _dragStart = null;
        _preview = null;
    }

    public bool Adjust(double delta)
    {
        CancelDrag();
        if (RestingCollapsed)
        {
            if (delta > 0) SetCollapsed(false);
            return false;
        }
        var current = DisplayedWidth;
        var updated = Clamp(current + delta);
        return updated != current && Commit(updated);
    }

    private void SetCollapsed(bool collapsed)
    {
        if (IsNarrow) _expandedWhileNarrow = !collapsed;
        else _collapsedByUser = collapsed;
    }

    private DragResolution Resolve(double translation)
    {
        var start = _dragStart ??= new DragStart(RestingCollapsed ? CollapsedWidth : Clamp(PreferredWidth), RestingCollapsed);
        var candidate = start.Width + (double.IsFinite(translation) ? translation : 0);
        var restored = Clamp(PreferredWidth);
        if (candidate < CollapseDragThreshold) return new DragResolution(true, restored, false);
        if (start.Collapsed && candidate <= restored) return new DragResolution(false, restored, false);
        var target = Clamp(candidate);
        return new DragResolution(false, target, target != (start.Collapsed ? restored : start.Width));
    }

    private bool Commit(double width)
    {
        var clamped = ClampPreferred(width);
        if (clamped == PreferredWidth) return false;
        PreferredWidth = clamped;
        return true;
    }

    private double Clamp(double width) =>
        Math.Clamp(double.IsFinite(width) ? width : DefaultExpandedWidth, MinimumExpandedWidth, MaximumWidth);

    private static double ClampPreferred(double width) =>
        double.IsFinite(width) ? Math.Clamp(width, MinimumExpandedWidth, MaximumExpandedWidth) : DefaultExpandedWidth;

    private sealed record DragStart(double Width, bool Collapsed);

    private sealed record DragResolution(bool IsCollapsed, double Width, bool CommitsWidth);
}
