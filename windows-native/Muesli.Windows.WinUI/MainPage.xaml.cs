using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Muesli.Windows.Core.Services;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Appearance;
using Muesli.Windows.Services.Shell;
using Muesli.Windows.WinUI.ViewModels;
using Windows.System;
using Windows.UI.ViewManagement;

namespace Muesli.Windows.WinUI;

/// <summary>
/// Mac-inspired library shell shared by every WinUI page.
/// </summary>
public sealed partial class MainPage : Page
{
    public MainPageViewModel ViewModel { get; } = new(App.Library, App.Settings);

    /// <summary>The sidebar download row, fed by the app-scoped model lifecycle.</summary>
    public SidebarDownloadStatusViewModel Downloads { get; } = new(() => App.Models, () => App.UiDispatcher);

    private bool _meetingFoldersExpanded = true;
    private bool? _compactRail;
    private string _selectedTag = "timeline";

    /// <summary>
    /// Sentinel selection used while search results are shown. It matches no rail button, so the
    /// rail highlights nothing instead of leaving the last page lit under someone else's results
    /// (P2-07).
    /// </summary>
    private const string SearchTag = "search";

    /// <summary>The route to return to when the query is cleared.</summary>
    private string _tagBeforeSearch = "timeline";

    /// <summary>Set while the shell clears the query itself, so clearing does not re-route.</summary>
    private bool _suppressSearchRouting;

    public MainPage()
    {
        InitializeComponent();
        AutomationProperties.SetLiveSetting(TourTitle, AutomationLiveSetting.Polite);
        ViewModel.RefreshRows();
        DrawMeetingFolders();
        ConfigureDestinations();
        RefreshGreeting();
        RefreshNavigationVisuals();

        // Keep the shell's greeting, selected pill, and icon tint in sync with theme/profile
        // changes. The dispatcher also makes this safe when a settings write completes off-thread.
        App.Settings.Changed += OnSettingsChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ShellRoot.SizeChanged += ShellRoot_SizeChanged;
        ShellRoot.ActualThemeChanged += (_, _) =>
        {
            ApplyTourOverlayChrome();
            RefreshNavigationVisuals();
            DrawBrandMark();
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        App.Settings.Changed -= OnSettingsChanged;
        App.Settings.Changed += OnSettingsChanged;
        ShellRoot.SizeChanged -= ShellRoot_SizeChanged;
        ShellRoot.SizeChanged += ShellRoot_SizeChanged;
        RecordFirstLaunchVersion();
        ApplyResponsiveLayout();
        Navigate(_selectedTag);
        RefreshNavigationVisuals();
        DrawBrandMark();
        // Queued so it runs after App.OnLaunched has created the model services.
        DispatcherQueue.TryEnqueue(Downloads.Start);
        XamlRoot.Changed -= OnXamlRootChanged;
        XamlRoot.Changed += OnXamlRootChanged;
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => DrawBrandMark();

    /// <summary>
    /// The app icon's mark as tall as the "muesli" title beside it, as on the macOS sidebar,
    /// with each bar and gap a whole number of physical pixels.
    /// </summary>
    /// <summary>
    /// Draws the brand mark as 13 rounded bars on whole pixels. The previous version drew it 22 tall
    /// (wider than its 22-pt column, so it crowded the wordmark), rounded bar and gap separately (so
    /// the mark lost the icon's proportions), and used stroke caps that render as flat half-tone tips.
    /// </summary>
    private void DrawBrandMark()
    {
        var scale = XamlRoot?.RasterizationScale is > 0 and var s ? s : 1;
        var mark = FloatingIndicatorLayout.ProportionalBrandMark(FloatingIndicatorLayout.SidebarBrandMarkHeight, scale);
        var fill = Brush("MuesliAccentBrush");
        BrandMark.Children.Clear();
        BrandMark.Width = mark.Width;
        BrandMark.Height = mark.Height;
        for (var index = 0; index < mark.Heights.Length; index++)
        {
            var bar = new Microsoft.UI.Xaml.Shapes.Rectangle
            {
                Width = mark.BarWidth,
                Height = mark.Heights[index],
                RadiusX = mark.BarWidth / 2,
                RadiusY = mark.BarWidth / 2,
                Fill = fill
            };
            Canvas.SetLeft(bar, index * (mark.BarWidth + mark.Gap));
            Canvas.SetTop(bar, (mark.Height - mark.Heights[index]) / 2);
            BrandMark.Children.Add(bar);
        }

        GreetingText.Margin = new Thickness(mark.Width + RowIconGap, 0, 0, 0);
    }

    private void ShellRoot_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyResponsiveLayout();

    private void ApplyResponsiveLayout()
    {
        var hostWindow = App.Window as MainWindow;
        ApplySidebarLayout(hostWindow?.CurrentWidthDip ?? ShellRoot.ActualWidth);
        ContentHost.Padding = new Thickness(0, Token("MuesliTitleBarHeight", 32), 0, 0);
        hostWindow?.SetTitleBarInset(0);
        ApplyTourOverlayChrome();
    }

    private static double Token(string key, double fallback) =>
        Application.Current.Resources.TryGetValue(key, out var value) && value is double parsed
            ? parsed
            : fallback;

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        App.Settings.Changed -= OnSettingsChanged;
        ShellRoot.SizeChanged -= ShellRoot_SizeChanged;
        Downloads.Stop();
    }

    private void OnSettingsChanged(object? sender, Muesli.Windows.Services.MuesliSettings settings)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            RefreshGreeting();
            // App.TrackTheme queues the RequestedTheme change from the same settings event.
            // Refresh on the following dispatcher turn so resource lookup sees the new Light,
            // Dark, or High Contrast dictionary instead of retaining the previous theme tint.
            DispatcherQueue.TryEnqueue(() =>
            {
                ApplySidebarOrder();
                RefreshNewBadges();
                ApplyResponsiveLayout();
                RefreshNavigationVisuals();
                DrawBrandMark();
            });
        });
    }

    private void NavButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string tag)
        {
            DismissSearchQuery();
            App.MeetingChatDocumentTarget = null;
            if (tag == SidebarOrder.Chat)
            {
                App.MeetingChat?.ShowIndex();
                MarkFeatureSeen(NewFeatures.Chat);
            }
            Select(tag);
            RefreshNavigationVisuals();
            Navigate(tag);
        }
    }

    /// <summary>Route for the meeting in progress; it lives under Meetings in the rail.</summary>
    public const string RecordingRoute = "recording";

    private void Navigate(string tag)
    {
        if (string.Equals(tag, RecordingRoute, StringComparison.OrdinalIgnoreCase))
        {
            // The meeting in progress has its own page; with nothing recording it is the list.
            var active = App.Meetings.IsRecording || App.Meetings.IsPaused || App.Meetings.IsBusy;
            if (!active) ContentFrame.Navigate(typeof(Pages.MeetingsPage), "meetings");
            else if (ContentFrame.Content is not Pages.MeetingRecordingPage) ContentFrame.Navigate(typeof(Pages.MeetingRecordingPage));
            return;
        }

        if (tag.StartsWith("meetings", StringComparison.OrdinalIgnoreCase))
        {
            ContentFrame.Navigate(typeof(Pages.MeetingsPage), tag);
            return;
        }

        var pageType = tag switch
        {
            "timeline" => typeof(Pages.TimelinePage),
            "dictations" => typeof(Pages.DictationsPage),
            "askmeetings" => typeof(Pages.AskMeetingsPage),
            "dictionary" => typeof(Pages.DictionaryPage),
            "models" => typeof(Pages.ModelsPage),
            "settings" => typeof(Pages.SettingsPage),
            "insights" => typeof(Pages.InsightsPage),
            "shortcuts" => typeof(Pages.ShortcutsPage),
            "about" => typeof(Pages.AboutPage),
            // P7-03. This used to fall back to LibraryInfoPage, a placeholder that re-derived its
            // own library metrics for tags that all now have real pages. No nav item produces an
            // unmatched tag, so it was an unreachable dead route publishing a second, divergent
            // source of the Insights numbers. The page is gone; an unknown tag lands on the shell's
            // home route instead of a page that contradicts the rest of the app.
            _ => typeof(Pages.TimelinePage)
        };

        ContentFrame.Navigate(pageType, tag);
    }

    public void NavigateTo(string tag)
    {
        DismissSearchQuery();
        // macOS showMeetingsHome / returnToMeetingChat: leaving a cited meeting drops its passage target.
        App.MeetingChatDocumentTarget = null;

        // A folder tag is created dynamically from the local profile. Selecting it is still a
        // normal button invocation, so automation and feature-tour navigation behave identically.
        foreach (var candidate in AllNavItems())
        {
            if (string.Equals(candidate.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                Select(tag);
                RefreshNavigationVisuals();
                Navigate(tag);
                return;
            }
        }

        Select(string.Equals(tag, RecordingRoute, StringComparison.OrdinalIgnoreCase) ? "meetings" : tag);
        RefreshNavigationVisuals();
        Navigate(tag);
    }

    /// <summary>
    /// macOS MuesliController.showMeetingChatSource: open the cited meeting document on its passage. Back
    /// returns to the chat while the target is set.
    /// </summary>
    public void ShowMeetingDocument(string meetingId, MeetingChatDocumentTarget target)
    {
        DismissSearchQuery();
        Select("meetings");
        RefreshNavigationVisuals();
        App.MeetingChatDocumentTarget = target;
        ContentFrame.Navigate(typeof(Pages.MeetingDetailPage), meetingId);
    }

    /// <summary>
    /// macOS openInsights(section:): a stat card opens Insights at its section, and the back
    /// link returns to the page the card was on.
    /// </summary>
    public void OpenInsights(string section, string from)
    {
        DismissSearchQuery();
        _selectedTag = "insights";
        RefreshNavigationVisuals();
        ContentFrame.Navigate(typeof(Pages.InsightsPage), $"{section}|{from}");
    }

    /// <summary>
    /// The shell's search field is the app's single search entry point (P2-05): pages no longer
    /// carry their own. While results are shown the rail selection moves to a sentinel so no
    /// destination is falsely highlighted (P2-07), and clearing the query returns to whichever
    /// route the user searched from.
    /// </summary>
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var query = SearchBox.Text?.Trim() ?? string.Empty;
        SearchClearButton.Visibility = query.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        SearchShortcutHint.Visibility = query.Length == 0 && _compactRail != true && SearchBox.FocusState == FocusState.Unfocused ? Visibility.Visible : Visibility.Collapsed;

        if (_suppressSearchRouting)
        {
            return;
        }

        if (query.Length == 0)
        {
            if (ContentFrame.Content is Pages.SearchPage)
            {
                var restore = _tagBeforeSearch.StartsWith("meetings:", StringComparison.OrdinalIgnoreCase)
                    ? "meetings"
                    : _tagBeforeSearch;
                _selectedTag = restore;
                RefreshNavigationVisuals();
                Navigate(restore);
            }

            return;
        }

        if (ContentFrame.Content is Pages.SearchPage page)
        {
            page.SetQuery(query);
            return;
        }

        _tagBeforeSearch = _selectedTag;
        _selectedTag = SearchTag;
        RefreshNavigationVisuals();
        ContentFrame.Navigate(typeof(Pages.SearchPage), query);
    }

    /// <summary>
    /// Moves the rail highlight to <paramref name="tag"/> without navigating, for the case where a
    /// page has already navigated the content frame itself — activating a Timeline row or a search
    /// result. Without it the rail keeps highlighting the route the user activated *from* (or, out
    /// of search, nothing at all) while a different destination is on screen. Leaving search this
    /// way drops the query, exactly as picking a rail destination does.
    /// </summary>
    public void SyncRailSelection(string tag)
    {
        DismissSearchQuery();
        Select(tag);
        RefreshNavigationVisuals();
    }

    /// <summary>Clears the query and routes back, from the sidebar button or the Search page.</summary>
    public void ClearSearch()
    {
        SearchBox.Text = string.Empty;
        SearchBox.Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// Drops a stale query when the user leaves search by picking a destination instead of
    /// clearing. Routing is suppressed so this does not fight the navigation already under way.
    /// </summary>
    private void DismissSearchQuery()
    {
        if (SearchBox.Text.Length == 0)
        {
            return;
        }

        _suppressSearchRouting = true;
        try
        {
            SearchBox.Text = string.Empty;
        }
        finally
        {
            _suppressSearchRouting = false;
        }
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e) => ClearSearch();

    /// <summary>
    /// P1-01: the search field no longer draws the platform focus underline inside the well
    /// (see <c>MuesliSearchTextBoxStyle</c>), so the well itself carries the focus signal. This
    /// is the shell's own well; the in-page search wells are owned by their pages.
    /// </summary>
    private void SearchBox_GotFocus(object sender, RoutedEventArgs e)
    {
        // macOS keyboard focus: a 2-pt accentText ring on the control's own shape.
        SearchWell.Background = Brush("MuesliHoverBrush");
        SearchWell.BorderBrush = Brush("MuesliAccentTextBrush");
        SearchWell.BorderThickness = new Thickness(2);
        SearchShortcutHint.Visibility = Visibility.Collapsed;
    }

    private void SearchBox_LostFocus(object sender, RoutedEventArgs e)
    {
        SearchWell.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        SearchWell.ClearValue(Border.BorderBrushProperty);
        SearchWell.ClearValue(Border.BorderThicknessProperty);
        SearchShortcutHint.Visibility = _compactRail == true || SearchBox.Text.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // The quiet launcher's hover: textPrimary at 6% over the rail, as macOS .quiet buttons.
    private void SearchWell_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (SearchBox.FocusState == FocusState.Unfocused) SearchWell.Background = Brush("MuesliStateHoverOverlayBrush");
    }

    private void SearchWell_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (SearchBox.FocusState == FocusState.Unfocused) SearchWell.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private void AppearanceSegment_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string theme }) return;
        var current = App.Settings.Load();
        if (string.Equals(current.Theme, theme, StringComparison.OrdinalIgnoreCase)) return;
        App.Settings.Save(current with { Theme = theme });
    }

    /// <summary>The selected appearance segment is tinted (accent 15%, accentText, outline).</summary>
    private void RefreshAppearanceToggle()
    {
        var theme = (App.Settings.Load().Theme ?? "system").Trim().ToLowerInvariant();
        if (theme is not ("light" or "dark" or MuesliUltraDarkPalette.ThemeName)) theme = "system";
        foreach (var segment in new[] { AppearanceLight, AppearanceSystem, AppearanceDark })
        {
            var selected = string.Equals(segment.Tag as string, theme, StringComparison.Ordinal);
            segment.Background = selected ? Brush("MuesliAccentMutedBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            segment.Foreground = selected ? Brush("MuesliAccentTextBrush") : Brush("MuesliTextSecondaryBrush");
            segment.BorderBrush = selected ? Brush("MuesliTextSecondaryBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
    }

    private void RefreshGreeting()
    {
        // macOS shows "Hi, name" only when there is a name.
        var name = App.Settings.Load().UserName?.Trim() ?? string.Empty;
        GreetingText.Text = string.IsNullOrWhiteSpace(name) ? string.Empty : $"Hi, {name}";
        GreetingText.Visibility = _compactRail == true || string.IsNullOrWhiteSpace(name) ? Visibility.Collapsed : Visibility.Visible;
    }

    private SolidColorBrush Brush(string key) =>
        Themes.ThemeBrushes.Get(key, ActualTheme) as SolidColorBrush ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent);
}
