using Muesli.Windows.WinUI.Themes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Muesli.Windows.WinUI.Controls;
using Muesli.Windows.WinUI.Services;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class TimelinePage : Page
{
    private const string InsightsOrigin = "timeline";

    public TimelinePageViewModel ViewModel { get; } = new(App.Library, App.CotypistHistory is not null);

    public TimelinePage()
    {
        InitializeComponent();
        // Code-set colours and item templates resolve brushes once; redo them on a theme switch.
        ActualThemeChanged += (_, _) =>
        {
            UpdateSortPill();
            ThemeBrushes.Rerealize(TimelineList);
        };
        ViewModel.PropertyChanged += (_, _) => UpdateEmptyState();
        // A dictation made while this page is open (Muesli is usually in the background then)
        // must appear without the user leaving the page and coming back.
        var activity = new LibraryActivityWatcher(
            App.Library, App.Dictation, App.Meetings, App.UiDispatcher, ViewModel.RefreshIfHistoryChanged);
        Loaded += (_, _) =>
        {
            UpdateEmptyState();
            UpdateSortPill();
            ShowPrivacy(App.Settings.Load().PrivateMode);
            // Anything recorded between this page being built and shown is picked up here.
            ViewModel.RefreshIfHistoryChanged();
            activity.Start();
            App.Library.HistoryChanged += OnHistoryChanged;
        };
        Unloaded += (_, _) =>
        {
            activity.Stop();
            App.Library.HistoryChanged -= OnHistoryChanged;
        };
    }

    private void OnHistoryChanged() => App.UiDispatcher.TryEnqueue(ViewModel.RefreshIfHistoryChanged);

    private void Refresh_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ViewModel.RefreshCommand.Execute(null);
    }

    private void Header_LosingFocus(UIElement sender, LosingFocusEventArgs args)
    {
        if (ViewModel.IsReplacingRows) args.TryCancel();
    }

    private void FormattingSetup_Requested(object? sender, EventArgs e) => (App.Window as MainWindow)?.ShellPage?.OpenSettings(SettingsPage.AppFormattingLink);

    private bool _showingPrivacy;

    /// <summary>Shows the saved privacy mode without treating it as a change.</summary>
    private void ShowPrivacy(bool privateMode)
    {
        _showingPrivacy = true;
        PrivacyToggle.IsOn = privateMode;
        _showingPrivacy = false;
        PrivacyNote.Visibility = privateMode ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>macOS Timeline "Privacy" switch: saved at once (settings autosave).</summary>
    private void PrivacyToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_showingPrivacy) return;
        var current = App.Settings.Load();
        try
        {
            if (current.PrivateMode != PrivacyToggle.IsOn) App.Settings.Save(current with { PrivateMode = PrivacyToggle.IsOn });
            PrivacyNote.Visibility = PrivacyToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The saved value stays in effect; the switch shows it again.
            ShowPrivacy(current.PrivateMode);
        }
    }

    /// <summary>macOS StatsHeaderView prints large word counts as "20.8k".</summary>
    public static string CompactCount(int count) =>
        count >= 1000 ? $"{count / 1000.0:0.0}k" : count.ToString();

    /// <summary>macOS TimelineMeetingRow duration: "40s", "3m 5s", "1h 12m".</summary>
    public static string MeetingDuration(int durationMs)
    {
        var seconds = Math.Max(0, (int)Math.Round(durationMs / 1000.0));
        if (seconds >= 3600) return $"{seconds / 3600}h {seconds % 3600 / 60}m";
        if (seconds >= 60) return seconds % 60 == 0 ? $"{seconds / 60}m" : $"{seconds / 60}m {seconds % 60}s";
        return $"{seconds}s";
    }

    /// <summary>Notes as plain text, as macOS MeetingPreviewText does, instead of raw markdown.</summary>
    public static string MeetingPreview(string detail)
    {
        var snippet = MeetingPreviewText.Snippet(detail);
        return snippet == "No notes yet" ? "No transcript or notes yet" : snippet;
    }

    /// <summary>
    /// macOS MeetingStatusDisplay: the label reads in the status text colour (destructiveText,
    /// accentText, successText, warningText) on a 12% tint of the status fill colour.
    /// </summary>
    public static Brush StatusBrush(string status) => ThemeBrushes.Get(StatusKind(status) switch
    {
        "recording" => "MuesliDestructiveTextBrush",
        "processing" => "MuesliAccentTextBrush",
        "attention" => "MuesliWarningTextBrush",
        "completed" => "MuesliSuccessTextBrush",
        _ => "MuesliTextTertiaryBrush"
    });

    /// <summary>The status fill colour at 12%, the capsule's background.</summary>
    public static Brush StatusTint(string status)
    {
        var key = StatusKind(status) switch
        {
            "recording" => "MuesliRecordingBrush",
            "processing" => "MuesliAccentBrush",
            "attention" => "MuesliTranscribingBrush",
            "completed" => "MuesliSuccessBrush",
            _ => "MuesliTextTertiaryBrush"
        };
        var color = ThemeBrushes.Get(key) is SolidColorBrush solid ? solid.Color : Microsoft.UI.Colors.Gray;
        return new SolidColorBrush(global::Windows.UI.Color.FromArgb(0x1F, color.R, color.G, color.B));
    }

    private static string StatusKind(string status) => status.ToLowerInvariant() switch
    {
        var s when s.Contains("record") => "recording",
        var s when s.Contains("process") || s.Contains("transcrib") => "processing",
        var s when s.Contains("fail") || s.Contains("attention") => "attention",
        var s when s.Contains("complete") => "completed",
        _ => "other"
    };

    private void StatCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string section })
            (App.Window as MainWindow)?.ShellPage?.OpenInsights(section, InsightsOrigin);
    }

    private void SortItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioMenuFlyoutItem { Tag: string tag } && int.TryParse(tag, out var index))
        {
            ViewModel.SortIndex = index;
            UpdateSortPill();
        }
    }

    /// <summary>
    /// The macOS filter menu: a bare tertiary funnel at the default, an accent pill naming the
    /// choice otherwise.
    /// </summary>
    private void UpdateSortPill()
    {
        var oldest = ViewModel.SortIndex == 1;
        NewestFirstItem.IsChecked = !oldest;
        OldestFirstItem.IsChecked = oldest;
        SortLabel.Text = "Oldest first";
        SortLabel.Visibility = oldest ? Visibility.Visible : Visibility.Collapsed;
        var tone = ThemeBrushes.Get(oldest ? "MuesliAccentTextBrush" : "MuesliTextTertiaryBrush");
        SortIcon.Foreground = tone;
        SortLabel.Foreground = tone;
        if (oldest) SortButton.Background = ThemeBrushes.Get("MuesliAccentMutedBrush");
        else SortButton.ClearValue(Control.BackgroundProperty);
    }

    private void UpdateEmptyState()
    {
        EmptyState.Visibility = ViewModel.HasEntries ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// P3-01-class defect inside this surface: without this the row's accessible name is the
    /// record's <c>ToString()</c> debug dump. Screen readers announce the time, the kind and the
    /// title instead.
    /// </summary>
    private void TimelineRow_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not WinUiTimelineEntry entry)
        {
            return;
        }

        var detail = entry.IsMeeting ? ". " + MeetingPreview(entry.Detail) : entry.HasDetail ? ". " + entry.DetailLabel : "";
        AutomationProperties.SetName(
            args.ItemContainer,
            $"{entry.KindLabel} at {entry.TimeLabel}. {entry.TitleLabel}{detail}");
    }

    private void TimelineRow_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not WinUiTimelineEntry entry) return;
        if (entry.IsMeeting)
        {
            (App.Window as MainWindow)?.ShellPage?.SyncRailSelection("meetings");
            Frame.Navigate(typeof(MeetingDetailPage), entry.Id);
        }
        else if ((TimelineList.ContainerFromItem(entry) as ListViewItem)?.ContentTemplateRoot is DictationRow row)
        {
            row.Activate();
        }
    }
}
