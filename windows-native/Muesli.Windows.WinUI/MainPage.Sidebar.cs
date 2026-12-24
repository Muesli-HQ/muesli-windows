using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Muesli.Windows.Services.Shell;
using Muesli.Windows.WinUI.Themes;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI.ViewManagement;

namespace Muesli.Windows.WinUI;

public sealed partial class MainPage
{
    private const double CollapsedItemWidth = 40;
    private const double CollapsedIconSize = 16;
    private const double RowIconColumnWidth = 20;
    private const double RowIconGap = 12;
    private const double ReorderMarkerThickness = 3;
    private const double SelectedRowClearance = 14;
    private const double MeetingChevronWidth = 36;
    private const double CreateFolderWidth = 40;
    private const double ChildSelectionStrength = 0.5;
    private const string DestinationDragFormat = "Muesli.SidebarDestination";
    private const string OpenPaneGlyph = "\uE89F";
    private const string ClosePaneGlyph = "\uE8A0";

    private readonly SidebarPresentation _sidebar = new(App.Settings.Load().SidebarWidth);
    private string? _draggedDestination;
    private string? _drawnOrder;

    private IReadOnlyDictionary<string, (FrameworkElement Section, Button Row)> Destinations => field ??=
        new Dictionary<string, (FrameworkElement, Button)>(StringComparer.Ordinal)
        {
            [SidebarOrder.Timeline] = (TimelineNav, TimelineNav),
            [SidebarOrder.Dictations] = (DictationsNav, DictationsNav),
            [SidebarOrder.Meetings] = (MeetingsSection, MeetingsNav),
            [SidebarOrder.Chat] = (ChatNav, ChatNav),
            [SidebarOrder.Vocabulary] = (DictionaryNav, DictionaryNav)
        };

    private void ConfigureDestinations()
    {
        foreach (var (id, (section, row)) in Destinations)
        {
            row.ContextFlyout = CreateDestinationMenu(id);
            AutomationProperties.SetHelpText(row, "Open the context menu to move this item up or down.");
            row.CanDrag = true;
            row.DragStarting += (_, args) =>
            {
                _draggedDestination = id;
                args.AllowedOperations = DataPackageOperation.Move;
                args.Data.SetData(DestinationDragFormat, id);
            };
            row.DropCompleted += (_, _) =>
            {
                _draggedDestination = null;
                HideReorderMarker();
            };
            section.AllowDrop = true;
            section.DragOver += (_, args) =>
            {
                if (_draggedDestination is not { } dragged) return;
                args.Handled = true;
                AcceptReorder(args);
                if (dragged == id) HideReorderMarker();
                else ShowReorderMarker(section, IsLowerHalf(section, args));
            };
            section.DragLeave += (_, _) => HideReorderMarker();
            section.Drop += (_, args) =>
            {
                if (_draggedDestination is not { } dragged) return;
                args.Handled = true;
                HideReorderMarker();
                SaveSidebarOrder(SidebarOrder.Insert(App.Settings.Load().SidebarOrder, dragged, id, IsLowerHalf(section, args)));
            };
        }

        foreach (var button in AllNavItems().Where(button => _folderRows.All(row => row.Button != button)))
            button.KeyDown += NavButton_KeyDown;
        ApplySidebarOrder();
    }

    private MenuFlyout CreateDestinationMenu(string id)
    {
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            var saved = App.Settings.Load().SidebarOrder;
            var order = SidebarOrder.Resolve(saved);
            menu.Items.Clear();
            menu.Items.Add(MenuItem("Move up", () => MoveDestination(id, -1), enabled: order[0] != id));
            menu.Items.Add(MenuItem("Move down", () => MoveDestination(id, 1), enabled: order[^1] != id));
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(MenuItem("Reset sidebar order", () => SaveSidebarOrder(""), enabled: !order.SequenceEqual(SidebarOrder.Defaults)));
        };
        return menu;
    }

    private void MoveDestination(string id, int offset)
    {
        SaveSidebarOrder(SidebarOrder.Move(App.Settings.Load().SidebarOrder, id, offset));
        Destinations[id].Row.Focus(FocusState.Keyboard);
    }

    private void SaveSidebarOrder(string order)
    {
        var current = App.Settings.Load();
        if (current.SidebarOrder == order) return;
        App.Settings.Save(current with { SidebarOrder = order });
        ApplySidebarOrder();
    }

    private void ApplySidebarOrder()
    {
        var order = SidebarOrder.Resolve(App.Settings.Load().SidebarOrder);
        var encoded = SidebarOrder.Encode(order);
        if (encoded == _drawnOrder) return;
        _drawnOrder = encoded;
        DestinationsHost.Children.Clear();
        foreach (var id in order) DestinationsHost.Children.Add(Destinations[id].Section);
        RevealSelectedRow();
    }

    private void DestinationsScroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        RefreshDestinationFades();
        if (e.NewSize.Height < e.PreviousSize.Height) RevealSelectedRow();
    }

    private void DestinationsScroller_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) => RefreshDestinationFades();

    private void DestinationsContent_SizeChanged(object sender, SizeChangedEventArgs e) => RefreshDestinationFades();

    private void RefreshDestinationFades()
    {
        var edges = ScrollEdges.At(DestinationsScroller.VerticalOffset, DestinationsScroller.ScrollableHeight);
        DestinationsTopFade.Opacity = edges.HasContentAbove ? 1 : 0;
        DestinationsBottomFade.Opacity = DestinationsBottomEdge.Opacity = edges.HasContentBelow ? 1 : 0;
    }

    private void PaintDestinationFades()
    {
        if (new AccessibilitySettings().HighContrast)
        {
            DestinationsTopFade.Fill = DestinationsBottomFade.Fill = null;
            return;
        }
        var rail = Brush("MuesliSidebarBrush").Color;
        var clear = rail with { A = 0 };
        DestinationsTopFade.Fill = VerticalGradient(rail, clear);
        DestinationsBottomFade.Fill = VerticalGradient(clear, rail);
    }

    private static LinearGradientBrush VerticalGradient(global::Windows.UI.Color top, global::Windows.UI.Color bottom) => new()
    {
        StartPoint = new Point(0, 0),
        EndPoint = new Point(0, 1),
        GradientStops = { new GradientStop { Color = top, Offset = 0 }, new GradientStop { Color = bottom, Offset = 1 } }
    };

    private void RevealSelectedRow() => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
    {
        if (VisibleNavItems().LastOrDefault(IsRowSelected) is not { IsLoaded: true } row) return;
        row.StartBringIntoView(new BringIntoViewOptions
        {
            AnimationDesired = false,
            TargetRect = new Rect(0, -SelectedRowClearance, row.ActualWidth, row.ActualHeight + 2 * SelectedRowClearance)
        });
    });

    private SolidColorBrush SelectionFill(bool isChild)
    {
        var fill = Brush("MuesliSelectedBrush");
        return isChild && !new AccessibilitySettings().HighContrast
            ? new SolidColorBrush(fill.Color) { Opacity = ChildSelectionStrength }
            : fill;
    }

    private static void AcceptReorder(DragEventArgs args)
    {
        args.AcceptedOperation = DataPackageOperation.Move;
        args.DragUIOverride.IsCaptionVisible = false;
        args.DragUIOverride.IsGlyphVisible = false;
    }

    private static bool IsLowerHalf(FrameworkElement target, DragEventArgs args) =>
        args.GetPosition(target).Y >= target.ActualHeight / 2;

    private void ShowReorderMarker(FrameworkElement target, bool after)
    {
        var top = target.TransformToVisual((UIElement)DestinationsHost.Parent).TransformPoint(default).Y;
        ReorderMarkerOffset.Y = Math.Max(0, top + (after ? target.ActualHeight : 0) - ReorderMarkerThickness / 2);
        ReorderMarker.Visibility = Visibility.Visible;
    }

    private void HideReorderMarker() => ReorderMarker.Visibility = Visibility.Collapsed;

    private void ApplySidebarLayout(double containerWidth)
    {
        _sidebar.UpdateContainerWidth(containerWidth);
        var width = _sidebar.DisplayedWidth;
        NavigationColumn.Width = new GridLength(width);
        SidebarDivider.SidebarWidth = width;
        SidebarDivider.MaximumSidebarWidth = _sidebar.MaximumWidth;
        if (_compactRail == _sidebar.IsCollapsed) return;
        _compactRail = _sidebar.IsCollapsed;
        ApplyCompactRail();
    }

    private bool HasFocusWithin(DependencyObject container)
    {
        if (XamlRoot is null) return false;
        var current = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        while (current is not null && current != container) current = VisualTreeHelper.GetParent(current);
        return current is not null;
    }

    private void ApplyCompactRail()
    {
        var compact = _compactRail == true;
        var labels = compact ? Visibility.Collapsed : Visibility.Visible;
        if (compact && (HasFocusWithin(SearchWell) || HasFocusWithin(AppearanceToggle)))
            SidebarCollapseButton.Focus(FocusState.Programmatic);

        NavigationHeader.Margin = compact ? new Thickness(0, 40, 0, 4) : new Thickness(16, 40, 16, 8);
        BrandBlock.Visibility = labels;
        Grid.SetColumn(SidebarCollapseButton, compact ? 0 : 1);
        Grid.SetColumnSpan(SidebarCollapseButton, compact ? 2 : 1);
        SidebarCollapseButton.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Right;
        SidebarCollapseButton.Margin = compact ? new Thickness(0, 0, 0, 12) : default;
        SidebarCollapseIcon.Glyph = compact ? OpenPaneGlyph : ClosePaneGlyph;
        var toggleLabel = compact ? "Expand sidebar" : "Collapse sidebar";
        AutomationProperties.SetName(SidebarCollapseButton, toggleLabel);
        ToolTipService.SetToolTip(SidebarCollapseButton, toggleLabel);

        SearchWell.Visibility = labels;
        CollapsedSearchButton.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        RefreshGreeting();

        DownloadStatusText.Visibility = labels;
        DownloadStatusRow.HorizontalContentAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        DownloadStatusRow.Padding = compact ? new Thickness(0, 8, 0, 8) : new Thickness(10, 8, 10, 8);
        AppearanceToggle.Visibility = labels;
        NavigationFooter.Padding = compact ? new Thickness(0, 4, 0, 16) : new Thickness(0, 4, 0, 0);

        MeetingChevronColumn.Width = new GridLength(compact ? 0 : MeetingChevronWidth);
        CreateMeetingFolderColumn.Width = new GridLength(compact ? 0 : CreateFolderWidth);
        MeetingChevronButton.Visibility = labels;
        CreateMeetingFolderButton.Visibility = labels;
        CompactFoldersButton.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        ApplyMeetingFoldersVisibility();
        foreach (var button in FixedNavItems()) ApplyNavButtonCompact(button, compact);
        RefreshNewBadges();
    }

    private void ApplyNavButtonCompact(Button button, bool compact)
    {
        if (compact)
        {
            button.Width = CollapsedItemWidth;
            button.HorizontalAlignment = HorizontalAlignment.Center;
            button.Padding = default;
            if (button != MeetingsNav) button.Margin = new Thickness(0, 4, 0, 4);
        }
        else
        {
            button.ClearValue(WidthProperty);
            button.ClearValue(HorizontalAlignmentProperty);
            button.ClearValue(PaddingProperty);
            if (button != MeetingsNav) button.ClearValue(MarginProperty);
        }
        MeetingsRow.Margin = compact ? new Thickness(0, 4, 0, 4) : new Thickness(8, 2, 8, 2);

        if (button.Content is not Grid content) return;
        content.ColumnSpacing = compact ? 0 : RowIconGap;
        content.ColumnDefinitions[0].Width = compact ? new GridLength(1, GridUnitType.Star) : new GridLength(RowIconColumnWidth);
        content.ColumnDefinitions[1].Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        foreach (var label in content.Children.OfType<TextBlock>())
            label.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        foreach (var icon in content.Children.OfType<FontIcon>())
        {
            if (compact) icon.FontSize = CollapsedIconSize;
            else icon.ClearValue(FontIcon.FontSizeProperty);
        }
        ToolTipService.SetToolTip(button, compact ? content.Children.OfType<TextBlock>().First().Text : null);
    }

    private void ApplyMeetingFoldersVisibility()
    {
        var visible = _compactRail != true && _meetingFoldersExpanded;
        MeetingChildrenHost.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        MeetingChevronIcon.Glyph = _meetingFoldersExpanded ? ChevronDown : ChevronRight;
        var label = _meetingFoldersExpanded ? "Collapse meeting folders" : "Expand meeting folders";
        AutomationProperties.SetName(MeetingChevronButton, label);
        ToolTipService.SetToolTip(MeetingChevronButton, label);
    }

    private void ToggleSidebarCollapse_Click(object sender, RoutedEventArgs e)
    {
        _sidebar.Toggle();
        ApplyResponsiveLayout();
        SidebarCollapseButton.Focus(FocusState.Programmatic);
    }

    private void CollapsedSearch_Click(object sender, RoutedEventArgs e) => FocusSearch();

    private void FocusSearch_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        FocusSearch();
        args.Handled = true;
    }

    private void FocusSearch()
    {
        if (_compactRail == true)
        {
            _sidebar.Expand();
            ApplyResponsiveLayout();
            SearchWell.UpdateLayout();
        }

        SearchBox.Focus(FocusState.Keyboard);
        SearchBox.SelectAll();
    }

    private void SidebarDivider_Moved(object? sender, double translation)
    {
        _sidebar.UpdateDrag(translation);
        ApplyResponsiveLayout();
    }

    private void SidebarDivider_Released(object? sender, double translation)
    {
        var widthChanged = _sidebar.EndDrag(translation);
        ApplyResponsiveLayout();
        if (widthChanged) SaveSidebarWidth();
    }

    private void SidebarDivider_Cancelled(object? sender, EventArgs e)
    {
        _sidebar.CancelDrag();
        ApplyResponsiveLayout();
    }

    private void SidebarDivider_Adjusted(object? sender, double delta)
    {
        var widthChanged = _sidebar.Adjust(delta);
        ApplyResponsiveLayout();
        if (widthChanged) SaveSidebarWidth();
    }

    private void SaveSidebarWidth() =>
        App.Settings.Save(App.Settings.Load() with { SidebarWidth = _sidebar.PreferredWidth });

    private void MeetingsRow_PointerEntered(object sender, PointerRoutedEventArgs e) => ShowMeetingsRowHover(true);

    private void MeetingsRow_PointerExited(object sender, PointerRoutedEventArgs e) => ShowMeetingsRowHover(false);

    private void ShowMeetingsRowHover(bool hovered) =>
        MeetingsRowHover.Opacity = hovered && !IsRowSelected(MeetingsNav) && _compactRail != true ? 1 : 0;

    private void ToggleMeetingFolders_Click(object sender, RoutedEventArgs e)
    {
        _meetingFoldersExpanded = !_meetingFoldersExpanded;
        ApplyMeetingFoldersVisibility();
    }

    private void NavButton_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || sender is not Button button || e.Key is not (VirtualKey.Up or VirtualKey.Down)) return;
        var items = VisibleNavItems().ToList();
        var next = items.IndexOf(button) + (e.Key == VirtualKey.Down ? 1 : -1);
        if (next < 0 || next >= items.Count) return;
        items[next].Focus(FocusState.Keyboard);
        e.Handled = true;
    }

    private void RefreshNewBadges() =>
        ChatNewBadge.Visibility = _compactRail != true && NewFeatures.IsNew(App.Settings.Load(), NewFeatures.Chat)
            ? Visibility.Visible
            : Visibility.Collapsed;

    private void MarkFeatureSeen(string feature)
    {
        var current = App.Settings.Load();
        var updated = NewFeatures.MarkSeen(current, feature);
        if (ReferenceEquals(updated, current)) return;
        App.Settings.Save(updated);
        RefreshNewBadges();
    }

    private bool IsRowSelected(Button button) =>
        button == MeetingsNav
            ? _selectedTag.StartsWith("meetings", StringComparison.OrdinalIgnoreCase)
            : string.Equals(button.Tag as string, _selectedTag, StringComparison.OrdinalIgnoreCase);

    private void RefreshNavigationVisuals()
    {
        var folderButtons = _folderRows.Select(row => row.Button).OfType<Button>().ToHashSet();
        foreach (var button in AllNavItems())
        {
            var selected = IsRowSelected(button);
            var isFolder = folderButtons.Contains(button);
            AutomationProperties.SetItemStatus(button, selected ? "Selected" : "");
            button.Foreground = Brush(selected ? "MuesliTextPrimaryBrush" : "MuesliTextSecondaryBrush");
            if (selected)
            {
                button.Background = SelectionFill(isFolder);
                ButtonChrome.SetHoverOverlay(button, Brush("ControlFillColorTransparentBrush"));
                ButtonChrome.SetPressedOverlay(button, Brush("MuesliStatePressedOverlayBrush"));
            }
            else
            {
                button.ClearValue(Control.BackgroundProperty);
                button.ClearValue(ButtonChrome.HoverOverlayProperty);
                button.ClearValue(ButtonChrome.PressedOverlayProperty);
            }

            if (!isFolder)
            {
                button.FontFamily = (FontFamily)Application.Current.Resources[selected ? "MuesliFontFamilySemiBold" : "MuesliFontFamilyMedium"];
                button.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Medium;
            }

            if (button.Content is not Grid content) continue;
            foreach (var icon in content.Children.OfType<IconElement>())
                icon.Foreground = Brush(selected ? "MuesliAccentTextBrush" : isFolder ? "MuesliTextTertiaryBrush" : "MuesliTextSecondaryBrush");
        }

        var actions = Brush(IsRowSelected(MeetingsNav) ? "MuesliTextSecondaryBrush" : "MuesliTextTertiaryBrush");
        MeetingChevronButton.Foreground = actions;
        CreateMeetingFolderButton.Foreground = actions;
        if (IsRowSelected(MeetingsNav)) MeetingsRowHover.Opacity = 0;
        RefreshAppearanceToggle();
    }

    private void Select(string tag)
    {
        _selectedTag = tag;
        RevealSelectedRow();
        if (!tag.StartsWith("meetings", StringComparison.OrdinalIgnoreCase) || _meetingFoldersExpanded) return;
        _meetingFoldersExpanded = true;
        ApplyMeetingFoldersVisibility();
    }

    private IEnumerable<Button> VisibleNavItems() =>
        AllNavItems().Where(button =>
            button.Visibility == Visibility.Visible &&
            (_folderRows.All(row => row.Button != button) || MeetingChildrenHost.Visibility == Visibility.Visible));

    private IEnumerable<Button> AllNavItems()
    {
        foreach (var id in SidebarOrder.Resolve(App.Settings.Load().SidebarOrder))
        {
            yield return Destinations[id].Row;
            if (id != SidebarOrder.Meetings) continue;
            foreach (var row in _folderRows)
                if (row.Button is { } button) yield return button;
            yield return CompactFoldersButton;
        }

        yield return ModelsNav;
        yield return ShortcutsNav;
        yield return SettingsNav;
        yield return AboutNav;
    }

    private IEnumerable<Button> FixedNavItems() =>
        Destinations.Values.Select(destination => destination.Row).Concat([CompactFoldersButton, ModelsNav, ShortcutsNav, SettingsNav, AboutNav]);
}
