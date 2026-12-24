using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Muesli.Windows.Services.Shell;
using Windows.System;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class SidebarResizeHandle : UserControl
{
    private double? _pressedAt;
    private bool _hovered;

    public SidebarResizeHandle()
    {
        InitializeComponent();
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    }

    public event EventHandler<double>? Moved;

    public event EventHandler<double>? Released;

    public event EventHandler? Cancelled;

    public event EventHandler<double>? Adjusted;

    public double SidebarWidth { get; set; } = SidebarPresentation.DefaultExpandedWidth;

    public double MaximumSidebarWidth { get; set; } = SidebarPresentation.MaximumExpandedWidth;

    internal void Adjust(double delta) => Adjusted?.Invoke(this, delta);

    protected override AutomationPeer OnCreateAutomationPeer() => new SidebarResizeHandlePeer(this);

    protected override void OnPointerEntered(PointerRoutedEventArgs e)
    {
        _hovered = true;
        RefreshLine();
    }

    protected override void OnPointerExited(PointerRoutedEventArgs e)
    {
        _hovered = false;
        RefreshLine();
    }

    protected override void OnPointerPressed(PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || !CapturePointer(e.Pointer)) return;
        _pressedAt = Position(e);
        e.Handled = true;
        RefreshLine();
    }

    protected override void OnPointerMoved(PointerRoutedEventArgs e)
    {
        if (_pressedAt is not { } start) return;
        Moved?.Invoke(this, Position(e) - start);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerRoutedEventArgs e)
    {
        if (_pressedAt is not { } start) return;
        _pressedAt = null;
        Released?.Invoke(this, Position(e) - start);
        ReleasePointerCapture(e.Pointer);
        e.Handled = true;
        RefreshLine();
    }

    protected override void OnPointerCaptureLost(PointerRoutedEventArgs e)
    {
        if (_pressedAt is null) return;
        _pressedAt = null;
        Cancelled?.Invoke(this, EventArgs.Empty);
        RefreshLine();
    }

    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Left or VirtualKey.Right)) return;
        Adjust(e.Key == VirtualKey.Right ? SidebarPresentation.KeyboardResizeStep : -SidebarPresentation.KeyboardResizeStep);
        e.Handled = true;
    }

    private static double Position(PointerRoutedEventArgs e) => e.GetCurrentPoint(null).Position.X;

    private void RefreshLine()
    {
        var dragging = _pressedAt is not null;
        DraggingLine.Visibility = dragging ? Visibility.Visible : Visibility.Collapsed;
        HoverLine.Visibility = !dragging && _hovered ? Visibility.Visible : Visibility.Collapsed;
        RestingLine.Visibility = !dragging && !_hovered ? Visibility.Visible : Visibility.Collapsed;
    }

    private sealed partial class SidebarResizeHandlePeer(SidebarResizeHandle owner)
        : FrameworkElementAutomationPeer(owner), IRangeValueProvider
    {
        public bool IsReadOnly => false;

        public double Value => owner.SidebarWidth;

        public double Minimum => SidebarPresentation.CollapsedWidth;

        public double Maximum => owner.MaximumSidebarWidth;

        public double SmallChange => SidebarPresentation.KeyboardResizeStep;

        public double LargeChange => SidebarPresentation.KeyboardResizeStep;

        public void SetValue(double value) => owner.Adjust(value - owner.SidebarWidth);

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;

        protected override string GetClassNameCore() => nameof(SidebarResizeHandle);

        protected override object? GetPatternCore(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.RangeValue ? this : base.GetPatternCore(patternInterface);
    }
}
