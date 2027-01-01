using Muesli.Windows.WinUI.Themes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Muesli.Windows.WinUI.ViewModels;
using Muesli.Windows.Services;
using Windows.System;
using Windows.UI.Core;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class DictationsPage : Page
{
    public DictationsPageViewModel ViewModel { get; } = new(
        App.Library,
        App.Clipboard,
        App.Dialogs,
        App.Dictation,
        App.UiDispatcher);

    private bool _compact;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _selectionDelay;
    private TextBox? _pendingCorrectionSource;
    private Flyout? _correctionFlyout;
    private DictationCorrectionSelection? _dismissedSelection;
    private bool _restoringSelection;

    private void DictationText_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box) return;
        // Replace the stock selection toolbar; keep copy and an explicit way to reopen an editor.
        box.SelectionFlyout = null;
        var menu = new MenuFlyout();
        var correct = new MenuFlyoutItem { Text = "Correct text" };
        AutomationProperties.SetAutomationId(correct, "CorrectAndRememberAction");
        correct.Click += (_, _) => ShowCorrectionEditor(box);
        var copy = new MenuFlyoutItem { Text = "Copy" };
        copy.Click += (_, _) => box.CopySelectionToClipboard();
        menu.Opening += (_, _) =>
        {
            _selectionDelay.Stop();
            correct.IsEnabled = CaptureCorrection(box) is not null;
            copy.IsEnabled = box.SelectionLength > 0;
        };
        menu.Items.Add(correct);
        menu.Items.Add(copy);
        box.ContextFlyout = menu;
    }

    private static DictationCorrectionSelection? CaptureCorrection(TextBox source)
    {
        if (source.Tag is not DictationListItem item) return null;
        var selection = DictationCorrectionService.CaptureSelection(item.Id, item.Text, source.Text,
            source.SelectionStart, source.SelectionLength);
        return DictationCorrectionService.ValidateSelection(selection) is null ? selection : null;
    }

    private void DictationText_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_restoringSelection || _correctionFlyout is not null || sender is not TextBox source) return;
        _selectionDelay.Stop();
        _pendingCorrectionSource = null;
        var selection = CaptureCorrection(source);
        if (selection is null)
        {
            _dismissedSelection = null;
            return;
        }
        if (selection == _dismissedSelection) return;
        _pendingCorrectionSource = source;
        _selectionDelay.Start();
    }

    private void SelectionDelay_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        var source = _pendingCorrectionSource;
        if (_correctionFlyout is not null || source is null || !source.IsLoaded || source.FocusState == FocusState.Unfocused) return;
        // Check only while this text box is being selected. Never take focus during a drag or
        // a held Shift selection, even when the user pauses between arrow presses.
        if (source.PointerCaptures?.Count > 0 ||
            (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.LeftButton) & CoreVirtualKeyStates.Down) != 0 ||
            (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) != 0)
        {
            _selectionDelay.Start();
            return;
        }
        ShowCorrectionEditor(source);
    }

    private void ShowCorrectionEditor(TextBox source)
    {
        _selectionDelay.Stop();
        _pendingCorrectionSource = null;
        if (_correctionFlyout is not null || !source.IsLoaded || CaptureCorrection(source) is not { } selection) return;
        var displayStart = source.SelectionStart;
        var displayLength = source.SelectionLength;
        var editor = new Controls.DictationCorrectionEditor(selection.Original,
            (replacement, remember, conflicts) => ViewModel.Correct(selection, replacement, remember, conflicts));
        var presenterStyle = new Style(typeof(FlyoutPresenter));
        presenterStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(10)));
        presenterStyle.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(10)));
        presenterStyle.Setters.Add(new Setter(Control.BackgroundProperty, ThemeBrushes.Get("MuesliSurfaceBrush")));
        presenterStyle.Setters.Add(new Setter(Control.BorderBrushProperty, ThemeBrushes.Get("MuesliBorderBrush")));
        var flyout = new Flyout
        {
            Content = editor,
            FlyoutPresenterStyle = presenterStyle,
            LightDismissOverlayMode = LightDismissOverlayMode.Off,
            ShouldConstrainToRootBounds = true
        };
        var restoreFocus = false;
        editor.CloseRequested += saved =>
        {
            restoreFocus = !saved;
            flyout.Hide();
        };
        flyout.Opened += (_, _) => editor.FocusReplacement();
        flyout.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_correctionFlyout, flyout)) return;
            _restoringSelection = true;
            try
            {
                _dismissedSelection = selection;
                _correctionFlyout = null;
                if (source.IsLoaded)
                {
                    source.Select(displayStart, displayLength);
                    if (restoreFocus) source.Focus(FocusState.Programmatic);
                }
            }
            finally { _restoringSelection = false; }
        };
        _correctionFlyout = flyout;
        var caret = source.GetRectFromCharacterIndex(displayStart, false);
        // Anchor next to the selected line. Native placement flips/clamps the popover at window edges.
        flyout.ShowAt(source, new FlyoutShowOptions
        {
            Position = new global::Windows.Foundation.Point(caret.X, caret.Bottom + 6),
            ExclusionRect = caret,
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            ShowMode = FlyoutShowMode.Standard
        });
    }

    /// <summary>Dictation id handed over by a Timeline row click, revealed once the list is built.</summary>
    private string? _pendingRevealId;

    /// <summary>The inner day list that currently owns the row selection.</summary>
    private ListView? _selectedRowList;

    public DictationsPage()
    {
        _selectionDelay = DispatcherQueue.CreateTimer();
        _selectionDelay.Interval = TimeSpan.FromMilliseconds(280);
        _selectionDelay.IsRepeating = false;
        _selectionDelay.Tick += SelectionDelay_Tick;
        InitializeComponent();
        // Code-set colours resolve brushes once; redo them on a theme switch.
        ActualThemeChanged += (_, _) =>
        {
            UpdateSortPill();
            UpdateFilterPills();
            Bindings.Update();
        };
        Unloaded += (_, _) =>
        {
            _selectionDelay.Stop();
            _pendingCorrectionSource = null;
            _correctionFlyout?.Hide();
            ViewModel.Dispose();
        };
        ViewModel.PropertyChanged += (_, args) =>
        {
            UpdateEmptyState();
            if (args.PropertyName is nameof(ViewModel.AppFilterLabel) or nameof(ViewModel.DateFilterLabel)) UpdateFilterPills();
        };
        Loaded += (_, _) =>
        {
            ApplyResponsiveLayout(ActualWidth);
            UpdateEmptyState();
            UpdateSortPill();
            UpdateFilterPills();
        };
        SizeChanged += (_, args) => ApplyResponsiveLayout(args.NewSize.Width);
    }

    public static Visibility BoolToVisibility(bool value) =>
        value ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>macOS StatsHeaderView prints large word counts as "20.8k".</summary>
    public static string CompactCount(string label) =>
        int.TryParse(label, System.Globalization.NumberStyles.AllowThousands, System.Globalization.CultureInfo.CurrentCulture, out var count)
            ? TimelinePage.CompactCount(count)
            : label;

    /// <summary>
    /// macOS voiceNoteButton: .primary (accent with contrast-picked ink) at rest, .recording
    /// (recordingFill #DC2626 with white) while capturing.
    /// </summary>
    public static Microsoft.UI.Xaml.Media.Brush RecordBackground(bool isRecording) =>
        ThemeBrushes.Get(isRecording ? "MuesliRecordingFillBrush" : "MuesliAccentBrush");

    public static Microsoft.UI.Xaml.Media.Brush RecordForeground(bool isRecording) => isRecording
        ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White)
        : ThemeBrushes.Get("MuesliOnAccentBrush");

    public static string RecordGlyph(bool isRecording) => isRecording ? "" : "";

    private void StatCard_Click(object sender, RoutedEventArgs e) =>
        (App.Window as MainWindow)?.ShellPage?.NavigateTo("insights");

    private void SortItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioMenuFlyoutItem { Tag: string tag } && int.TryParse(tag, out var index))
        {
            ViewModel.SortIndex = index;
            UpdateSortPill();
        }
    }

    /// <summary>macOS filter menu: a bare tertiary funnel at the default, an accent pill otherwise.</summary>
    private void UpdateSortPill()
    {
        var oldest = ViewModel.SortIndex == 1;
        NewestFirstItem.IsChecked = !oldest;
        OldestFirstItem.IsChecked = oldest;
        ApplyPillTone(SortButton, SortIcon, SortLabel, oldest);
    }

    private static void ApplyPillTone(Button button, FontIcon icon, TextBlock label, bool active)
    {
        label.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        var tone = ThemeBrushes.Get(active ? "MuesliAccentBrush" : "MuesliTextTertiaryBrush");
        icon.Foreground = tone;
        label.Foreground = tone;
        if (active) button.Background = ThemeBrushes.Get("MuesliAccentMutedBrush");
        else button.ClearValue(Control.BackgroundProperty);
    }

    /// <summary>The filters look like the sort. The choice is always in the accessible name, since the default shows only an icon.</summary>
    private void UpdateFilterPills()
    {
        AppFilterText.Text = ViewModel.AppFilterLabel;
        DateFilterText.Text = ViewModel.DateFilterLabel;
        AutomationProperties.SetName(AppFilterButton, $"Filter by app: {ViewModel.AppFilterLabel}");
        AutomationProperties.SetName(DateFilterButton, $"Filter by date: {ViewModel.DateFilterLabel}");
        ApplyPillTone(AppFilterButton, AppFilterIcon, AppFilterText, ViewModel.SelectedAppId is not null);
        ApplyPillTone(DateFilterButton, DateFilterIcon, DateFilterText, ViewModel.SelectedDateRange != DictationDateRange.AllTime);
    }

    // Click runs before the menu opens, so it lists the history as it is then.
    private void AppFilter_Click(object sender, RoutedEventArgs e)
    {
        AppFilterFlyout.Items.Clear();
        AddChoice(AppFilterFlyout, DictationHistoryFilter.AllApps, "DictationsAppChoice_All", ViewModel.SelectedAppId is null, () => ViewModel.ChooseApp(null));
        if (ViewModel.AppChoices.Count > 0) AppFilterFlyout.Items.Add(new MenuFlyoutSeparator());
        foreach (var app in ViewModel.AppChoices)
            AddChoice(AppFilterFlyout, app.Name, $"DictationsAppChoice_{app.Id}", ViewModel.SelectedAppId == app.Id, () => ViewModel.ChooseApp(app.Id));
    }

    private void DateFilter_Click(object sender, RoutedEventArgs e)
    {
        DateFilterFlyout.Items.Clear();
        foreach (var range in ViewModel.DateChoices)
            AddChoice(DateFilterFlyout, DictationHistoryFilter.Label(range), $"DictationsDateChoice_{range}", ViewModel.SelectedDateRange == range, () => ViewModel.ChooseDateRange(range));
    }

    private static void AddChoice(MenuFlyout menu, string text, string automationId, bool isChecked, Action choose)
    {
        var item = new ToggleMenuFlyoutItem { Text = text, IsChecked = isChecked };
        AutomationProperties.SetAutomationId(item, automationId);
        item.Click += (_, _) => choose();
        menu.Items.Add(item);
    }

    private void ClearFilters_Click(object sender, RoutedEventArgs e)
    {
        // The button disappears with the filters, so keyboard focus moves to the filter beside it first.
        if (ClearFiltersButton.FocusState is var focus and not FocusState.Unfocused) AppFilterButton.Focus(focus);
        ViewModel.ClearFiltersCommand.Execute(null);
    }

    public static Visibility HasText(string text) => BoolToVisibility(text.Length > 0);

    /// <summary>
    /// P2-04: the shell passes its nav tag ("dictations") when the rail navigates here, and a
    /// dictation id when a Timeline row is activated. Only an id that actually exists in the
    /// loaded history is treated as a reveal request, so an unknown parameter can never leave the
    /// page pointing at the wrong record.
    /// </summary>
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        var id = e.Parameter as string;
        _pendingRevealId = ViewModel.Reveal(id) ? id : null;
    }

    private void UpdateEmptyState()
    {
        EmptyState.Visibility = ViewModel.HasItems ? Visibility.Collapsed : Visibility.Visible;
        DictationList.Visibility = ViewModel.HasItems ? Visibility.Visible : Visibility.Collapsed;
        StatusBar.Severity = ViewModel.IsStatusError ? InfoBarSeverity.Error : InfoBarSeverity.Success;

        // The list is rebuilt on every reload, so the tracked selection owner is stale.
        _selectedRowList = null;

        if (ViewModel.HasNoFilterResults)
        {
            EmptyStateTitle.Text = "No matching dictations";
            EmptyStateBody.Text = "Try another app or time range, or clear the filters.";
            return;
        }

        EmptyStateTitle.Text = "No dictations yet";
        // macOS dictationStartPrompt: "Hold F8 to dictate", or "Press …" when the shortcut toggles.
        // A switched-off shortcut is not offered.
        var settings = App.Settings.Load();
        EmptyStateBody.Text = !settings.EnablePushToTalk || string.IsNullOrWhiteSpace(settings.Hotkey)
            ? "No dictations yet"
            : $"{DictationRecordingModes.StartVerb(DictationRecordingModes.IsToggleActive(settings))} {settings.Hotkey} to dictate";
    }

    /// <summary>
    /// Below ~700 DIP of page width (the 720-DIP window with the compact rail) the header runs
    /// out of slack, so the page falls back to the shared compact gutter. The gutter itself is
    /// never hand-built here — <see cref="MuesliPageMetrics.ContentPadding"/> owns the three tiers.
    /// </summary>
    private void ApplyResponsiveLayout(double width)
    {
        var compact = MuesliPageMetrics.IsCompact(width);
        if (compact == _compact && ContentStack.Padding.Left > 0)
        {
            return;
        }

        _compact = compact;
        ContentStack.Padding = MuesliPageMetrics.ContentPadding(width);
    }

    /// <summary>
    /// Wires the hover / focus reveal for one row's actions (P2-08) and replaces the record's
    /// <c>ToString()</c> with a readable accessible name. Handlers are attached to the container
    /// rather than to the template root so that arrow-key selection — which focuses the
    /// <see cref="ListViewItem"/> itself, not its content — also reveals the actions.
    /// </summary>
    private void DictationRow_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        var container = args.ItemContainer;
        container.PointerEntered -= Row_Reveal;
        container.PointerExited -= Row_Hide;
        container.GotFocus -= Row_Reveal;
        container.LostFocus -= Row_Hide;

        if (args.InRecycleQueue || args.Item is not DictationListItem item)
        {
            return;
        }

        container.PointerEntered += Row_Reveal;
        container.PointerExited += Row_Hide;
        container.GotFocus += Row_Reveal;
        container.LostFocus += Row_Hide;
        SetRowActionsVisible(container, false);

        var duration = string.IsNullOrEmpty(item.DurationLabel) ? "" : $", {item.DurationLabel}";
        AutomationProperties.SetName(container, $"{item.TimeLabel}{duration}. {item.Text}");

        if (_pendingRevealId is { } pending &&
            string.Equals(item.Id, pending, StringComparison.Ordinal) &&
            sender is ListView list)
        {
            _pendingRevealId = null;
            _selectedRowList = list;
            list.SelectedItem = item;
            list.ScrollIntoView(item);
            container.StartBringIntoView();
        }
    }

    private void Row_Reveal(object sender, RoutedEventArgs e)
    {
        if (sender is ContentControl container)
        {
            SetRowActionsVisible(container, true);
        }
    }

    /// <summary>
    /// Hides the row actions again, but never while the row still holds keyboard focus: moving
    /// focus from the container into one of its own buttons raises <c>LostFocus</c> on the
    /// container first, and hiding there would pull the focused button out from under the user.
    /// </summary>
    private void Row_Hide(object sender, RoutedEventArgs e)
    {
        if (sender is ContentControl container && !ContainsFocus(container))
        {
            SetRowActionsVisible(container, false);
        }
    }

    private bool ContainsFocus(DependencyObject container)
    {
        var focused = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        while (focused is not null)
        {
            if (ReferenceEquals(focused, container))
            {
                return true;
            }

            focused = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(focused);
        }

        return false;
    }

    private static void SetRowActionsVisible(ContentControl container, bool visible)
    {
        if ((container.ContentTemplateRoot as FrameworkElement)?.FindName("RowActions") is not FrameworkElement actions)
        {
            return;
        }

        actions.Opacity = visible ? 1 : 0;
        actions.IsHitTestVisible = visible;
    }

    private async void CopyDictation_Click(object sender, RoutedEventArgs e)
    {
        if (Tagged(sender) is { } item)
        {
            await ViewModel.CopyCommand.ExecuteAsync(item);
        }
    }

    private async void DeleteDictation_Click(object sender, RoutedEventArgs e)
    {
        if (Tagged(sender) is { } item)
        {
            await ViewModel.DeleteCommand.ExecuteAsync(item);
        }
    }

    private static DictationListItem? Tagged(object sender) =>
        sender is FrameworkElement element
            ? element.Tag as DictationListItem ?? element.DataContext as DictationListItem
            : null;

    /// <summary>Prompt 9: real accessible names for record-backed list containers (<see cref="ListItemAutomationNames"/>).</summary>
    private void NamedListItem_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args) =>
        ListItemAutomationNames.Apply(args);
}
