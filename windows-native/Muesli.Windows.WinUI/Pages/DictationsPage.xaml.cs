using Muesli.Windows.WinUI.Themes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Controls;
using Muesli.Windows.WinUI.Services;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class DictationsPage : Page
{
    public DictationsPageViewModel ViewModel { get; } = new(
        App.Library,
        App.Dialogs,
        App.Dictation,
        App.UiDispatcher);

    private const string InsightsOrigin = "dictations";
    private bool _compact;

    /// <summary>Dictation id handed over by a Timeline row click, revealed once the list is built.</summary>
    private string? _pendingRevealId;

    public DictationsPage()
    {
        InitializeComponent();
        // Code-set colours resolve brushes once; redo them on a theme switch.
        ActualThemeChanged += (_, _) =>
        {
            UpdateSortPill();
            Bindings.Update();
        };
        Unloaded += (_, _) =>
        {
            ViewModel.Dispose();
        };
        ViewModel.PropertyChanged += (_, _) => UpdateEmptyState();
        Loaded += (_, _) =>
        {
            ApplyResponsiveLayout(ActualWidth);
            UpdateEmptyState();
            UpdateSortPill();
            RevealPending();
        };
        SizeChanged += (_, args) => ApplyResponsiveLayout(args.NewSize.Width);
    }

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

    private void StatCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string section })
            (App.Window as MainWindow)?.ShellPage?.OpenInsights(section, InsightsOrigin);
    }

    private void Refresh_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ViewModel.RefreshCommand.Execute(null);
    }

    private void Header_LosingFocus(UIElement sender, LosingFocusEventArgs args)
    {
        if (ViewModel.IsReplacingRows) args.TryCancel();
    }

    private void FormattingSetup_Requested(object? sender, EventArgs e) => Frame.Navigate(typeof(DictationFormattingPage));

    private void DictationRow_ItemClick(object sender, ItemClickEventArgs e)
    {
        if ((DictationList.ContainerFromItem(e.ClickedItem) as ListViewItem)?.ContentTemplateRoot is DictationRow row) row.Activate();
    }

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
        SortLabel.Visibility = oldest ? Visibility.Visible : Visibility.Collapsed;
        var tone = ThemeBrushes.Get(oldest ? "MuesliAccentTextBrush" : "MuesliTextTertiaryBrush");
        SortIcon.Foreground = tone;
        SortLabel.Foreground = tone;
        if (oldest) SortButton.Background = ThemeBrushes.Get("MuesliAccentMutedBrush");
        else SortButton.ClearValue(Control.BackgroundProperty);
    }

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
        _pendingRevealId = ViewModel.Contains(id) ? id : null;
    }

    private void UpdateEmptyState()
    {
        EmptyState.Visibility = ViewModel.HasItems ? Visibility.Collapsed : Visibility.Visible;
        // macOS dictationStartPrompt: "Hold F8 to dictate", or "Press …" when the shortcut toggles.
        // A switched-off shortcut is not offered.
        var settings = App.Settings.Load();
        EmptyStateBody.Text = ViewModel.IsFiltered ? "Try another app or time range"
            : !settings.EnablePushToTalk || string.IsNullOrWhiteSpace(settings.Hotkey)
            ? "Click Record Voice Note to capture your first note"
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
        if (compact == _compact && DictationList.Padding.Left > 0)
        {
            return;
        }

        _compact = compact;
        DictationList.Padding = MuesliPageMetrics.ContentPadding(width);
    }

    private void DictationRow_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && args.Item is PersistedDictation item)
            AutomationProperties.SetName(args.ItemContainer, $"{HistoryFormat.Time(item.Timestamp)}. {item.Text}");
    }

    private void RevealPending()
    {
        var row = ViewModel.Items.FirstOrDefault(item => item.Id == _pendingRevealId);
        _pendingRevealId = null;
        if (row is null) return;
        DictationList.SelectedItem = row;
        DictationList.UpdateLayout();
        DictationList.ScrollIntoView(row);
    }
}
