using Muesli.Windows.WinUI.Themes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;
using Muesli.Windows.WinUI.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class MeetingsPage : Page
{
    private const double MaxContentWidth = 960;
    private const double FloatingButtonClearance = 96;
    private const double FloatingButtonBottom = 20;
    private const double StackedBannerWidth = 620;
    private static readonly CornerRadius MeetingRowCorners = new(6);
    private static readonly CornerRadius PersonRowCorners = new(8);

    public MeetingsPageViewModel ViewModel { get; } = new(
        App.Library,
        App.Meetings,
        MeetingMediaImports.Shared,
        App.Dialogs,
        App.UiDispatcher);

    public MeetingsPage()
    {
        InitializeComponent();
        // Code-set colours and item templates resolve brushes once; redo them on a theme switch.
        ActualThemeChanged += (_, _) =>
        {
            UpdatePills();
            PaintQuickNote();
            ThemeBrushes.Rerealize(MeetingList);
        };
        Unloaded += (_, _) => ViewModel.Dispose();
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(ViewModel.IsDefaultSort) or nameof(ViewModel.IsAllTimeRange)) UpdatePills();
            if (args.PropertyName is nameof(ViewModel.ShowsPeople)) SyncViewBar();
        };
        ViewModel.LibraryChanged += (_, _) => SyncShellFolders();
        Loaded += (_, _) =>
        {
            SyncViewBar();
            UpdatePills();
            ApplyResponsiveLayout(ActualWidth);
        };
        SizeChanged += (_, args) => ApplyResponsiveLayout(args.NewSize.Width);
    }

    public static Visibility BoolToVisibility(bool value) =>
        value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility NotToVisibility(bool value) => BoolToVisibility(!value);

    public static object ListRows(bool showsPeople, object meetings, object people) => showsPeople ? people : meetings;

    public static Visibility EmptyVisibility(bool showsPeople, bool hasMeetings) => BoolToVisibility(!showsPeople && !hasMeetings);

    public static Visibility EmptyPeopleVisibility(bool showsPeople, bool hasRows) => BoolToVisibility(showsPeople && !hasRows);

    public static InfoBarSeverity NoticeSeverity(bool isError) => isError ? InfoBarSeverity.Error : InfoBarSeverity.Informational;

    public static Visibility FiledVisibility(string? folderId) => BoolToVisibility(!string.IsNullOrEmpty(folderId));

    public static Visibility UnfiledVisibility(string? folderId) => BoolToVisibility(string.IsNullOrEmpty(folderId));

    public static Brush StatusTint(MeetingStatusBadge? status) => Tint(status?.Tone switch
    {
        MeetingBadgeTone.Recording => "MuesliRecordingBrush",
        MeetingBadgeTone.Processing => "MuesliAccentBrush",
        MeetingBadgeTone.Attention => "MuesliTranscribingBrush",
        _ => "MuesliTextTertiaryBrush"
    });

    public static Brush StatusForeground(MeetingStatusBadge? status) => ThemeBrushes.Get(status?.Tone switch
    {
        MeetingBadgeTone.Recording => "MuesliDestructiveTextBrush",
        MeetingBadgeTone.Processing => "MuesliAccentTextBrush",
        MeetingBadgeTone.Attention => "MuesliWarningTextBrush",
        _ => "MuesliTextSecondaryBrush"
    });

    /// <summary>macOS source badge: "Imported" in accent text on accent 12%, others textSecondary at 12%.</summary>
    public static Brush SourceTint(string? label) =>
        Tint(IsImportedSource(label) ? "MuesliAccentBrush" : "MuesliTextSecondaryBrush");

    public static Brush SourceForeground(string? label) => ThemeBrushes.Get(
        IsImportedSource(label) ? "MuesliAccentTextBrush" : "MuesliTextSecondaryBrush");

    private static bool IsImportedSource(string? label) =>
        label?.Contains("import", StringComparison.OrdinalIgnoreCase) == true;

    private static SolidColorBrush Tint(string key)
    {
        var color = ThemeBrushes.Get(key) is SolidColorBrush solid ? solid.Color : Microsoft.UI.Colors.Gray;
        return new SolidColorBrush(global::Windows.UI.Color.FromArgb(0x1F, color.R, color.G, color.B));
    }

    private void ApplyResponsiveLayout(double width)
    {
        if (width <= 0) return;
        var page = (Thickness)Application.Current.Resources["MuesliPageContentPadding"];
        var side = Math.Max(page.Left, (width - MaxContentWidth) / 2);
        MeetingList.Padding = new Thickness(side, page.Top, side, FloatingButtonClearance);
        QuickNoteHost.Margin = new Thickness(0, 0, page.Right, FloatingButtonBottom);

        var stacked = width - side * 2 < StackedBannerWidth;
        Grid.SetRow(ActiveMeetingActions, stacked ? 1 : 0);
        Grid.SetColumn(ActiveMeetingActions, stacked ? 1 : 2);
        Grid.SetColumnSpan(ActiveMeetingActions, stacked ? 2 : 1);
        ActiveMeetingActions.Margin = new Thickness(0, stacked ? 10 : 0, 0, 0);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        var tag = e.Parameter as string ?? "meetings";
        ViewModel.SelectFolder(tag.StartsWith("meetings:", StringComparison.OrdinalIgnoreCase) ? tag["meetings:".Length..] : "");
    }

    /// <summary>
    /// Republishes the shell rail's folder rows and highlight from this page's current state, so a
    /// folder created, renamed, moved or deleted here is reflected in the sidebar immediately and
    /// both surfaces name the same selected folder.
    /// </summary>
    private void SyncShellFolders() =>
        (App.Window as MainWindow)?.ShellPage?.RefreshMeetingFolders(
            ViewModel.SelectedFolderId.Length == 0 ? "meetings" : $"meetings:{ViewModel.SelectedFolderId}");

    private void SyncViewBar() => ViewBar.SelectedItem = ViewModel.ShowsPeople ? PeopleViewItem : MeetingsViewItem;

    private void ViewBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is { } selected) ViewModel.ShowsPeople = ReferenceEquals(selected, PeopleViewItem);
    }

    private void Refresh_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        ViewModel.RefreshCommand.Execute(null);
        args.Handled = true;
    }

    private void MeetingList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        var container = args.ItemContainer;
        container.PointerEntered -= Row_Reveal;
        container.PointerExited -= Row_Hide;
        container.GotFocus -= Row_Reveal;
        container.LostFocus -= Row_Hide;
        AutomationProperties.SetName(container, args.InRecycleQueue ? "" : args.Item?.ToString() ?? "");
        if (args.InRecycleQueue) return;
        container.CornerRadius = args.Item is MeetingListItem ? MeetingRowCorners : PersonRowCorners;
        container.PointerEntered += Row_Reveal;
        container.PointerExited += Row_Hide;
        container.GotFocus += Row_Reveal;
        container.LostFocus += Row_Hide;
        SetRowActionsVisible(container, false);
    }

    private void Row_Reveal(object sender, RoutedEventArgs e) => SetRowActionsVisible((ContentControl)sender, true);

    private void Row_Hide(object sender, RoutedEventArgs e)
    {
        if (!ContainsFocus((ContentControl)sender)) SetRowActionsVisible((ContentControl)sender, false);
    }

    private bool ContainsFocus(DependencyObject container)
    {
        var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        while (focused is not null && !ReferenceEquals(focused, container)) focused = VisualTreeHelper.GetParent(focused);
        return focused is not null;
    }

    private static void SetRowActionsVisible(ContentControl container, bool visible)
    {
        var row = container.ContentTemplateRoot as FrameworkElement;
        if (row?.FindName("DeleteButton") is Button delete)
        {
            delete.Opacity = visible ? 1 : 0;
            delete.IsHitTestVisible = visible;
        }
        if (row?.FindName("FolderButton") is Button { Tag: MeetingListItem meeting } folder)
            folder.Foreground = ThemeBrushes.Get(!string.IsNullOrEmpty(meeting.FolderId) ? "MuesliAccentTextBrush"
                : visible ? "MuesliTextSecondaryBrush" : "MuesliTextTertiaryBrush");
    }

    private void MeetingList_ItemClick(object sender, ItemClickEventArgs e)
    {
        switch (e.ClickedItem)
        {
            case MeetingListItem meeting: OpenMeeting(meeting.Id); break;
            case PersonMeetingListItem meeting: OpenMeeting(meeting.Id); break;
            case MeetingPersonListItem person: ViewModel.People.Open(person); break;
        }
    }

    private void OpenMeeting(string id)
    {
        if (id == App.Meetings.ActiveMeetingId) Frame.Navigate(typeof(MeetingRecordingPage));
        else Frame.Navigate(typeof(MeetingDetailPage), id);
    }

    private void OpenRecording_Click(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(MeetingRecordingPage));

    private void MeetingList_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (RowOf(args.OriginalSource) is not { } container) return;
        var menu = new MenuFlyout();
        switch (MeetingList.ItemFromContainer(container))
        {
            case MeetingListItem meeting:
                menu.Items.Add(MenuItem("Open", "\uE8A7", () => OpenMeeting(meeting.Id)));
                if (meeting.CanMove) menu.Items.Add(MenuItem("Move to Folder…", "\uE8DE", () => ShowMoveMenu(container, meeting)));
                if (meeting.CanDelete)
                {
                    menu.Items.Add(new MenuFlyoutSeparator());
                    menu.Items.Add(DeleteItem("Delete", () => ViewModel.DeleteMeetingCommand.Execute(meeting)));
                }
                break;
            case MeetingPersonListItem person:
                menu.Items.Add(DeleteItem("Delete Person", () => ViewModel.People.DeleteCommand.Execute(person)));
                break;
            default: return;
        }
        if (args.TryGetPosition(container, out var point)) menu.ShowAt(container, point);
        else menu.ShowAt(container);
        args.Handled = true;
    }

    private void MeetingList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Delete || e.OriginalSource is not ListViewItem container) return;
        switch (MeetingList.ItemFromContainer(container))
        {
            case MeetingListItem meeting: ViewModel.DeleteMeetingCommand.Execute(meeting); break;
            case MeetingPersonListItem person: ViewModel.People.DeleteCommand.Execute(person); break;
            default: return;
        }
        e.Handled = true;
    }

    private static ListViewItem? RowOf(object source)
    {
        var element = source as DependencyObject;
        while (element is not null and not ListViewItem) element = VisualTreeHelper.GetParent(element);
        return element as ListViewItem;
    }

    private static MenuFlyoutItem MenuItem(string text, string glyph, Action action)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
        item.Click += (_, _) => action();
        return item;
    }

    private static MenuFlyoutItem DeleteItem(string text, Action action)
    {
        var item = MenuItem(text, "\uE74D", action);
        item.Foreground = item.Icon.Foreground = ThemeBrushes.Get("MuesliDestructiveTextBrush");
        return item;
    }

    private void MoveMeeting_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MeetingListItem meeting } button) ShowMoveMenu(button, meeting);
    }

    private void ShowMoveMenu(FrameworkElement anchor, MeetingListItem meeting) => MeetingFolderMenu.Show(
        anchor, meeting.FolderId, includeUnfiled: true,
        folderId => ViewModel.MoveMeeting(meeting, folderId),
        name => ViewModel.CreateFolderAndMoveMeeting(meeting, name));

    private void DeleteMeeting_Click(object sender, RoutedEventArgs e) =>
        ViewModel.DeleteMeetingCommand.Execute((sender as FrameworkElement)?.Tag);

    private void DeletePerson_Click(object sender, RoutedEventArgs e) =>
        ViewModel.People.DeleteCommand.Execute((sender as FrameworkElement)?.Tag);

    private void FinalizeRecovery_Click(object sender, RoutedEventArgs e) =>
        ViewModel.FinalizeRecoveryCommand.Execute((sender as FrameworkElement)?.Tag);

    private void DiscardRecovery_Click(object sender, RoutedEventArgs e) =>
        ViewModel.DiscardRecoveryCommand.Execute((sender as FrameworkElement)?.Tag);

    private async void ImportAudio_Click(object sender, RoutedEventArgs e) =>
        await ImportAsync(await MeetingMediaImports.PickFilesAsync());

    private async Task ImportAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        if (MeetingList.Items.Count > 0) MeetingList.ScrollIntoView(MeetingList.Items[0]);
        var batch = await ViewModel.ImportMediaAsync(paths);
        if (paths.Count == 1 && batch?.MeetingIds is [var id] && IsLoaded) OpenMeeting(id);
    }

    private async void ImportGranola_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new GranolaImportDialog(XamlRoot);
        await dialog.ShowInTurnAsync();
        if (dialog.ImportedMeetings) ViewModel.AfterGranolaImport();
    }

    private void Page_DragOver(object sender, DragEventArgs e)
    {
        if (!ViewModel.CanStart || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Import as meetings";
    }

    private async void Page_Drop(object sender, DragEventArgs e)
    {
        if (!ViewModel.CanStart || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        IReadOnlyList<string> paths;
        try
        {
            paths = (await e.DataView.GetStorageItemsAsync()).OfType<StorageFile>().Select(file => file.Path)
                .Where(path => path.Length > 0).ToList();
        }
        finally
        {
            deferral.Complete();
        }
        await ImportAsync(paths);
    }

    private void ManageTemplates_Click(object sender, RoutedEventArgs e) =>
        Frame.Navigate(typeof(MeetingTemplatesPage));

    private void QuickNote_Highlight(object sender, RoutedEventArgs e) => ShowQuickNoteLabel(QuickNoteButton.IsEnabled);

    private void QuickNote_GotFocus(object sender, RoutedEventArgs e) =>
        ShowQuickNoteLabel(QuickNoteButton.IsEnabled && (QuickNoteButton.FocusState == FocusState.Keyboard || QuickNoteButton.IsPointerOver));

    private void QuickNote_Rest(object sender, RoutedEventArgs e) => ShowQuickNoteLabel(false);

    private void QuickNote_IsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        QuickNoteButton.Opacity = QuickNoteButton.IsEnabled ? 1 : 0.5;
        if (!QuickNoteButton.IsEnabled) ShowQuickNoteLabel(false);
    }

    private void ShowQuickNoteLabel(bool visible)
    {
        QuickNoteLabel.Visibility = BoolToVisibility(visible);
        PaintQuickNote();
    }

    private void PaintQuickNote() => QuickNoteButton.Foreground = ThemeBrushes.Get(
        QuickNoteButton.IsEnabled && QuickNoteButton.IsPointerOver ? "MuesliOnJoinActionBrush" : "MuesliOnAccentBrush");

    /// <summary>
    /// Compact sort pill matching MeetingsView.swift: the flyout lists both orders and checks the
    /// active one; the pill takes the accent tone only when the order is not the newest-first default.
    /// </summary>
    private void MeetingsSort_Click(object sender, RoutedEventArgs e)
    {
        MeetingsSortFlyout.Items.Clear();
        var sorts = new[] { "Newest first", "Oldest first" };
        for (var index = 0; index < sorts.Length; index++)
        {
            var target = index;
            var item = new ToggleMenuFlyoutItem
            {
                Text = sorts[index],
                IsChecked = ViewModel.SortIndex == target
            };
            AutomationProperties.SetAutomationId(item, target == 0 ? "MeetingsSortNewest" : "MeetingsSortOldest");
            AutomationProperties.SetName(item, sorts[index]);
            item.Click += (_, _) => ViewModel.SortIndex = target;
            MeetingsSortFlyout.Items.Add(item);
        }
    }

    /// <summary>
    /// Compact date-filter pill matching MeetingsView.swift: neutral (no label) at All time, accent
    /// with the range label when a narrower range is active. The flyout checks the active choice.
    /// </summary>
    private void MeetingsTimeRange_Click(object sender, RoutedEventArgs e)
    {
        MeetingsTimeRangeFlyout.Items.Clear();
        var options = ViewModel.TimeRangeOptions;
        for (var index = 0; index < options.Count; index++)
        {
            var target = index;
            var item = new ToggleMenuFlyoutItem
            {
                Text = options[index],
                IsChecked = ViewModel.TimeRangeIndex == target
            };
            AutomationProperties.SetAutomationId(item, $"MeetingsTimeRangeChoice_{target}");
            AutomationProperties.SetName(item, options[index]);
            item.Click += (_, _) => ViewModel.TimeRangeIndex = target;
            MeetingsTimeRangeFlyout.Items.Add(item);
        }
    }

    private void UpdatePills()
    {
        ApplyPillTone(MeetingsSortButton, active: !ViewModel.IsDefaultSort, "MuesliTextSecondaryBrush");
        ApplyPillTone(MeetingsTimeRangeButton, active: !ViewModel.IsAllTimeRange, "MuesliTextTertiaryBrush");
        MeetingsTimeRangeLabel.Visibility = NotToVisibility(ViewModel.IsAllTimeRange);
    }

    private static void ApplyPillTone(Button button, bool active, string restingForeground)
    {
        button.Foreground = ThemeBrushes.Get(active ? "MuesliAccentTextBrush" : restingForeground);
        if (active) button.Background = ThemeBrushes.Get("MuesliAccentMutedBrush");
        else button.ClearValue(Control.BackgroundProperty);
    }
}
