using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Muesli.Windows.Core.Services;
using Windows.Foundation;
using Windows.System;

namespace Muesli.Windows.WinUI.Controls;

/// <summary>
/// A radio group whose <see cref="RadioButton"/> children sit in equal columns and wrap when there is
/// no room. Tab stops once, on the selected choice; arrow keys, Home and End move the selection.
/// </summary>
/// <remarks>
/// The stock RadioButtons control fills column by column, so a wrapped row of swatches would read
/// out of order, and it creates its items only once visible, which this page's hidden sections are not.
/// </remarks>
public sealed partial class VisualChoiceGroup : Panel
{
    /// <summary>The selected choice, or -1 when the saved value is none of them.</summary>
    public static readonly DependencyProperty SelectedIndexProperty = DependencyProperty.Register(
        nameof(SelectedIndex), typeof(int), typeof(VisualChoiceGroup),
        new PropertyMetadata(-1, (sender, _) => ((VisualChoiceGroup)sender).ShowSelection()));

    private bool _wired;
    private int _columns = 1;

    public VisualChoiceGroup()
    {
        TabFocusNavigation = KeyboardNavigationMode.Once;
        Loaded += (_, _) => Wire();
        GettingFocus += OnGettingFocus;
        PreviewKeyDown += OnPreviewKeyDown;
    }

    public int SelectedIndex
    {
        get => (int)GetValue(SelectedIndexProperty);
        set => SetValue(SelectedIndexProperty, value);
    }

    public double MinItemWidth { get; set; } = 72;

    /// <summary>Choices stop growing here, so two of them do not stretch across a wide page.</summary>
    public double MaxItemWidth { get; set; } = double.PositiveInfinity;

    public double Spacing { get; set; } = 8;

    private void Wire()
    {
        if (_wired) return;
        _wired = true;
        for (var index = 0; index < Children.Count; index++)
        {
            if (Children[index] is not RadioButton choice) continue;
            AutomationProperties.SetPositionInSet(choice, index + 1);
            AutomationProperties.SetSizeOfSet(choice, Children.Count);
            choice.Checked += (sender, _) => SelectedIndex = Children.IndexOf((UIElement)sender);
        }
    }

    private void ShowSelection()
    {
        for (var index = 0; index < Children.Count; index++)
        {
            if (Children[index] is RadioButton choice) choice.IsChecked = index == SelectedIndex;
        }
    }

    /// <summary>Tabbing into the group lands on the selected choice instead of the first.</summary>
    private void OnGettingFocus(UIElement sender, GettingFocusEventArgs args)
    {
        if (args.InputDevice != FocusInputDeviceKind.Keyboard ||
            args.OldFocusedElement is UIElement previous && Children.Contains(previous) ||
            SelectedIndex < 0 || SelectedIndex >= Children.Count ||
            ReferenceEquals(args.NewFocusedElement, Children[SelectedIndex])) return;
        if (args.TrySetNewFocusedElement(Children[SelectedIndex])) args.Handled = true;
    }

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.KeyStatus.IsMenuKeyDown || args.OriginalSource is not UIElement focused || Children.IndexOf(focused) is var index && index < 0) return;
        int target;
        switch (args.Key)
        {
            case VirtualKey.Right or VirtualKey.Down: target = ChoiceGridLayout.Step(index, 1, Children.Count); break;
            case VirtualKey.Left or VirtualKey.Up: target = ChoiceGridLayout.Step(index, -1, Children.Count); break;
            case VirtualKey.Home: target = 0; break;
            case VirtualKey.End: target = Children.Count - 1; break;
            default: return;
        }

        args.Handled = true;
        if (Children[target] is not RadioButton choice) return;
        choice.Focus(FocusState.Keyboard);
        choice.IsChecked = true;
    }

    // Equal columns, filled row by row so wrapped choices keep their reading order.
    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count == 0) return new Size(0, 0);
        var columns = _columns = ChoiceGridLayout.Columns(availableSize.Width, MinItemWidth, Spacing, Children.Count);
        var itemWidth = ItemWidth(availableSize.Width, columns);
        var height = 0d;
        for (var row = 0; row < Children.Count; row += columns)
        {
            var rowHeight = 0d;
            for (var index = row; index < Math.Min(row + columns, Children.Count); index++)
            {
                Children[index].Measure(new Size(itemWidth, double.PositiveInfinity));
                rowHeight = Math.Max(rowHeight, Children[index].DesiredSize.Height);
            }

            height += rowHeight + (row > 0 ? Spacing : 0);
        }

        return new Size(columns * itemWidth + (columns - 1) * Spacing, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count == 0) return finalSize;
        // The measured columns: rounding to whole pixels must not cost one after the height is fixed.
        var columns = _columns;
        var itemWidth = ItemWidth(finalSize.Width, columns);
        var top = 0d;
        for (var row = 0; row < Children.Count; row += columns)
        {
            var end = Math.Min(row + columns, Children.Count);
            var rowHeight = 0d;
            for (var index = row; index < end; index++) rowHeight = Math.Max(rowHeight, Children[index].DesiredSize.Height);
            for (var index = row; index < end; index++)
                Children[index].Arrange(new Rect((index - row) * (itemWidth + Spacing), top, itemWidth, rowHeight));
            top += rowHeight + Spacing;
        }

        return finalSize;
    }

    private double ItemWidth(double width, int columns) => double.IsPositiveInfinity(width)
        ? MinItemWidth
        : Math.Min(MaxItemWidth, Math.Max(0, (width - (columns - 1) * Spacing) / columns));

    protected override AutomationPeer OnCreateAutomationPeer() => new GroupPeer(this);

    /// <summary>A panel has no peer of its own, so its name and id would not reach assistive technology.</summary>
    private sealed partial class GroupPeer(VisualChoiceGroup owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
        protected override string GetClassNameCore() => nameof(VisualChoiceGroup);
    }
}
