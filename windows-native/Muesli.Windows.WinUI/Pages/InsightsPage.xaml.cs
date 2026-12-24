using Muesli.Windows.WinUI.Themes;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Text;
using Muesli.Windows.WinUI.ViewModels;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.ViewManagement;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class InsightsPage : Page
{
    private const double StackedWidth = 820;
    private const double HeaderGap = 32;
    private const int DaysPerWeek = 7;

    private static readonly TimeSpan LoadingMessageTime = TimeSpan.FromMilliseconds(2_200);
    private static readonly string[] LoadingMessages =
    [
        "Calculating your private activity history",
        "Insights are computed on this PC and never uploaded",
        "Your transcripts and statistics stay under your control",
        "Hybrid AI works best when you choose what stays local"
    ];

    private readonly DispatcherTimer _loadingMessages = new() { Interval = LoadingMessageTime };
    private int _loadingMessage;

    public InsightsPageViewModel ViewModel { get; } = new(App.Library);

    public IReadOnlyList<double> SkeletonHeights { get; } = [235, 190, 190, 190];

    public InsightsPage()
    {
        InitializeComponent();
        LoadingMessage.Text = LoadingMessages[0];
        HoverTip.PlacementTarget = HoverRing;
        _loadingMessages.Tick += (_, _) =>
            LoadingMessage.Text = LoadingMessages[_loadingMessage = (_loadingMessage + 1) % LoadingMessages.Length];
        ViewModel.PropertyChanged += (_, args) =>
        {
            switch (args.PropertyName)
            {
                case nameof(ViewModel.DictationShare):
                    UpdateUsageBar();
                    break;
                case nameof(ViewModel.Days):
                    HideHover();
                    ScrollHeatmapToLatest();
                    break;
                case nameof(ViewModel.Models):
                    ArrangeHabits(ActualWidth);
                    break;
                case nameof(ViewModel.HasData):
                    ScrollToSection();
                    break;
                case nameof(ViewModel.IsLoading):
                    RotateLoadingMessages(ViewModel.IsLoading);
                    break;
            }
        };
        ActualThemeChanged += (_, _) => ApplyHeroTint();
        // Totals and the activity grid follow a dictation or meeting that finishes while this page
        // is open, without the user leaving and coming back.
        var activity = new Services.LibraryActivityWatcher(
            App.Library, App.Dictation, App.Meetings, App.UiDispatcher, ViewModel.Load);
        Loaded += (_, _) =>
        {
            ApplyHeroTint();
            UpdateUsageBar();
            ApplyResponsiveLayout(ActualWidth);
            ViewModel.Load();
            ScrollHeatmapToLatest();
            activity.Start();
        };
        Unloaded += (_, _) =>
        {
            activity.Stop();
            _loadingMessages.Stop();
            HideHover();
        };
        SizeChanged += (_, args) =>
        {
            ApplyResponsiveLayout(args.NewSize.Width);
            ScrollHeatmapToLatest();
        };
    }

    private void RotateLoadingMessages(bool loading)
    {
        if (loading && new UISettings().AnimationsEnabled) _loadingMessages.Start();
        else _loadingMessages.Stop();
    }

    /// <summary>
    /// Parks the activity grid at its right-hand edge, which is the most recent week.
    /// </summary>
    /// <remarks>
    /// P7-02. A 12-month range is 53 columns at an 18 DIP pitch (954 DIP); the card offers roughly
    /// 880 DIP at a 1280 DIP window, so with the scroller at offset 0 the newest ~6 columns were
    /// clipped. All three fixture meetings fall inside them, which made the Meetings measure look
    /// like an empty grid even though <c>InsightsWordAnalyzer.DailyActivity</c> had populated the
    /// series. Scrolling to the end matches the macOS grid, where the newest week is flush right.
    /// The enqueue is required because <c>ScrollableWidth</c> is still 0 until the repeater has
    /// been measured with the new item count.
    /// </remarks>
    private void ScrollHeatmapToLatest() =>
        DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (HeatmapScroller.ScrollableWidth > 0)
            {
                HeatmapScroller.ChangeView(HeatmapScroller.ScrollableWidth, null, null, true);
            }
        });

    public Visibility BoolToVisibility(bool value) =>
        value ? Visibility.Visible : Visibility.Collapsed;

    public Visibility InvertBoolToVisibility(bool value) =>
        value ? Visibility.Collapsed : Visibility.Visible;

    public Visibility TextToVisibility(string text) =>
        text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public bool Not(bool value) => !value;

    public string RefreshLabel(bool updating) =>
        updating ? "Refreshing local insights" : "Refresh local insights";

    public static FontWeight WordWeight(bool isMostUsed) =>
        isMostUsed ? FontWeights.Bold : FontWeights.Medium;

    /// <summary>macOS word cloud: the top word cyan, words at half its count accent, the rest secondary.</summary>
    public static Brush WordBrush(bool isFirst, bool isStrong) => isFirst
        ? new SolidColorBrush(Color.FromArgb(0xFF, 0x32, 0xD2, 0xE6))
        : ThemeBrushes.Get(isStrong ? "MuesliAccentBrush" : "MuesliTextSecondaryBrush");

    // Heatmap palette (macOS InsightsPalette.intensity): empty = surface, then accent at
    // 24/48/72/100%. Two themed layers share the cell so Light/Dark/Contrast repaint through
    // ThemeResource without rebuilding the grid.
    public static double HeatEmptyOpacity(int level) => level == 0 ? 1 : 0;

    public static double HeatAccentOpacity(int level) => level switch
    {
        1 => 0.24,
        2 => 0.48,
        3 => 0.72,
        4 => 1,
        _ => 0
    };

    public static double HeatDotOpacity(int level) => level > 0 ? 0.42 : 0;

    public static Microsoft.UI.Xaml.Automation.Peers.AccessibilityView HeatAccessibility(bool isBlank) => isBlank
        ? Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw
        : Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content;

    /// <summary>
    /// Width of the word-balance bar halves. The view-model reports fractions, so both columns
    /// are star-sized by their share to reproduce the macOS bar: dictation fill on the left and
    /// the meeting remainder on the right, with no overlapping fill.
    /// </summary>
    private void UpdateUsageBar()
    {
        var dictation = Math.Clamp(ViewModel.DictationShare, 0, 1);
        UsageBar.ColumnDefinitions[0].Width = new GridLength(dictation, GridUnitType.Star);
        UsageBar.ColumnDefinitions[1].Width = new GridLength(Math.Max(0, 1 - dictation), GridUnitType.Star);
    }

    /// <summary>
    /// The hero carries the macOS blue-tinted gradient over its raised fill. It is rebuilt from
    /// the current theme's accent color so a Light/Dark/Contrast switch repaints it correctly.
    /// </summary>
    private void ApplyHeroTint()
    {
        var themeKey = new AccessibilitySettings().HighContrast
            ? "HighContrast"
            : ActualTheme == ElementTheme.Light ? "Light" : "Dark";

        SolidColorBrush? accent = null;
        foreach (var dictionary in Application.Current.Resources.MergedDictionaries.Reverse())
        {
            if (dictionary.ThemeDictionaries.TryGetValue(themeKey, out var themedResources) &&
                themedResources is ResourceDictionary themeDictionary &&
                themeDictionary.TryGetValue("MuesliAccentBrush", out var themedValue) &&
                themedValue is SolidColorBrush themedBrush)
            {
                accent = themedBrush;
                break;
            }
        }

        if (accent is null &&
            Application.Current.Resources.TryGetValue("MuesliAccentBrush", out var value) &&
            value is SolidColorBrush brush)
        {
            accent = brush;
        }

        if (accent is null)
        {
            return;
        }

        // High Contrast keeps the card's system fill flat; a decorative tint must not reduce the
        // contrast of the hero text.
        if (new AccessibilitySettings().HighContrast)
        {
            HeroGradient.GradientStops = new GradientStopCollection
            {
                new() { Color = Color.FromArgb(0x00, 0x00, 0x00, 0x00), Offset = 0 },
                new() { Color = Color.FromArgb(0x00, 0x00, 0x00, 0x00), Offset = 1 }
            };
            return;
        }

        // macOS: accent 13% at the top-left, 2.5% in the middle, transparent at the
        // bottom-right, over the raised card fill.
        var color = accent.Color;
        HeroGradient.GradientStops = new GradientStopCollection
        {
            new() { Color = Color.FromArgb(0x21, color.R, color.G, color.B), Offset = 0 },
            new() { Color = Color.FromArgb(0x06, color.R, color.G, color.B), Offset = 0.5 },
            new() { Color = Color.FromArgb(0x00, color.R, color.G, color.B), Offset = 1 }
        };
    }

    /// <summary>
    /// The macOS ViewThatFits fallbacks: the range controls drop under the header identity, and
    /// the OVERVIEW box under the word balance, once the page is too narrow for one row.
    /// </summary>
    private void ApplyResponsiveLayout(double width)
    {
        ContentStack.Padding = MuesliPageMetrics.ContentPadding(width);
        ArrangeHeader(width);

        var stacked = width < StackedWidth;
        UsageGrid.ColumnDefinitions[1].Width = stacked ? new GridLength(0) : new GridLength(300);
        UsageGrid.ColumnSpacing = stacked ? 0 : 20;
        UsageGrid.RowSpacing = stacked ? 20 : 0;
        Place(OverviewBox, besideFirst: !stacked);

        WordCloudGrid.ColumnDefinitions[1].Width = stacked ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        WordCloudGrid.ColumnSpacing = stacked ? 0 : 16;
        Place(MeetingWordsPanel, besideFirst: !stacked);
        ArrangeHabits(width);
    }

    private void ArrangeHeader(double width)
    {
        var available = Math.Min(width, ContentStack.MaxWidth) - ContentStack.Padding.Left - ContentStack.Padding.Right;
        var fits = HeaderIdentity.DesiredSize.Width + RangeControls.DesiredSize.Width + HeaderGap <= available;
        Grid.SetRow(RangeControls, fits ? 0 : 1);
        Grid.SetColumn(RangeControls, fits ? 2 : 0);
        Grid.SetColumnSpan(RangeControls, fits ? 1 : 3);
    }

    private void ArrangeHabits(double width)
    {
        var sideBySide = width >= StackedWidth && ViewModel.Models.HasRows;
        HabitsGrid.ColumnDefinitions[1].Width = sideBySide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        HabitsGrid.ColumnSpacing = sideBySide ? 28 : 0;
        HabitsGrid.RowSpacing = sideBySide || !ViewModel.Models.HasRows ? 0 : 24;
        Place(AppsRanking, sideBySide);
    }

    private static void Place(FrameworkElement second, bool besideFirst)
    {
        Grid.SetRow(second, besideFirst ? 0 : 1);
        Grid.SetColumn(second, besideFirst ? 1 : 0);
    }

    private void AppIcon_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image { Source: BitmapImage { PixelWidth: > 0 } } icon) HidePlaceholder(icon);
    }

    private void AppIcon_Opened(object sender, RoutedEventArgs e) => HidePlaceholder((Image)sender);

    private static void HidePlaceholder(Image icon)
    {
        if (icon.Parent is Panel slot) slot.Children[0].Visibility = Visibility.Collapsed;
    }

    private void Heatmap_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Heatmap).Position;
        var column = (int)Math.Floor(point.X / InsightsPageViewModel.HeatmapColumnPitch);
        var row = (int)Math.Floor(point.Y / InsightsPageViewModel.HeatmapColumnPitch);
        var index = (column * DaysPerWeek) + row;
        if (row is < 0 or >= DaysPerWeek || index < 0 || index >= ViewModel.Days.Count || ViewModel.Days[index].IsBlank)
        {
            HideHover();
            return;
        }

        var day = ViewModel.Days[index];
        if (HoverTip.IsOpen && ReferenceEquals(HoverTip.Tag, day)) return;
        HoverTip.IsOpen = false;
        HoverTip.Tag = day;
        HoverTipCount.Text = day.CountLabel;
        HoverTipDate.Text = day.DateLabel;
        HoverRing.Margin = new Thickness(
            (column * InsightsPageViewModel.HeatmapColumnPitch) + 1,
            (row * InsightsPageViewModel.HeatmapColumnPitch) + 1, 0, 0);
        HoverRing.Visibility = Visibility.Visible;
        HoverRing.UpdateLayout();
        HoverTip.XamlRoot = XamlRoot;
        HoverTip.IsOpen = true;
    }

    private void Heatmap_PointerExited(object sender, PointerRoutedEventArgs e) => HideHover();

    private void HideHover()
    {
        HoverTip.IsOpen = false;
        HoverRing.Visibility = Visibility.Collapsed;
    }

    private async void Share_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.ShareData is not { } card) return;
        await new InsightsShareDialog(XamlRoot, card).ShowInTurnAsync();
    }

    private void UpdateActivitySubtitle() =>
        ActivitySubtitle.Text = ViewModel.ActivityModeIndex == 1 ? "Meetings recorded each day" : "Words dictated each day";

    private void RangeBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is SelectorBarItem { Tag: string tag } && int.TryParse(tag, out var index))
        {
            ViewModel.RangeIndex = index;
        }
    }

    private void ActivityModeBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is SelectorBarItem { Tag: string tag } && int.TryParse(tag, out var index))
        {
            ViewModel.ActivityModeIndex = index;
            UpdateActivitySubtitle();
        }
    }

    /// <summary>The card that opened this page (macOS InsightsSection) and the page to go back to.</summary>
    private string? _section;
    private string _returnTag = "timeline";

    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not string parameter || parameter.Split('|') is not [var section, var from]) return;
        _section = section;
        _returnTag = from == "dictations" ? "dictations" : "timeline";
        var label = _returnTag == "dictations" ? "Back to Dictations" : "Back to Timeline";
        BackLabel.Text = label;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(BackButton, label);
        // macOS opens the activity chart on meetings when the meetings card was clicked.
        if (section == "meetings") ActivityModeBar.SelectedItem = ActivityModeBar.Items[1];
    }

    /// <summary>macOS scrolls to the section once the snapshot has loaded.</summary>
    private void ScrollToSection()
    {
        if (!ViewModel.HasData || _section is not { } section) return;
        _section = null;
        FrameworkElement target = section switch
        {
            "pace" => BreakdownCard,
            "streak" => StreaksCard,
            _ => ActivityCard,
        };
        DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            target.StartBringIntoView(new BringIntoViewOptions
            {
                AnimationDesired = new UISettings().AnimationsEnabled,
                VerticalAlignmentRatio = 0,
                VerticalOffset = ContentStack.Spacing
            }));
    }

    private void BackToTimeline_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => GoBack();

    private void Escape_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        GoBack();
    }

    private void GoBack() => (App.Window as MainWindow)?.ShellPage?.NavigateTo(_returnTag);
}
