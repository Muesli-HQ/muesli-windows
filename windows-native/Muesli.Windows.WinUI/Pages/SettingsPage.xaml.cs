using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Muesli.Windows.Services.Appearance;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class SettingsPage : Page
{
    /// <summary>Value controls that carry the responsive right-hand width, cached after first layout.</summary>
    private List<FrameworkElement>? _valueControls;

    private static int _lastSection;
    private int? _linkedSection;

    public SettingsPageViewModel ViewModel { get; } = new(
        App.Settings,
        App.Library,
        App.Startup,
        App.Dialogs,
        App.ComputerUse,
        App.Dictation,
        App.ApplyMeetingDetection);

    public SettingsPage()
    {
        InitializeComponent();
        SummaryProviderRows.Attach(ViewModel);
        CleanupProviderRows.Attach(ViewModel);
        InitializeCotypist();
        InitializeStorage();
        Unloaded += (_, _) => ViewModel.Dispose();
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(ViewModel.ShowGeneral) or
                nameof(ViewModel.ShowDictation) or
                nameof(ViewModel.ShowComputerUse) or
                nameof(ViewModel.ShowMeetings) or
                nameof(ViewModel.ShowAppearance) or
                nameof(ViewModel.ShowExperimental) or
                nameof(ViewModel.IsStatusError))
            {
                UpdateSections();
            }

            if (args.PropertyName is nameof(ViewModel.RecordingColorIndex)) CheckSelectedAccent();
        };
        Loaded += async (_, _) =>
        {
            await ViewModel.LoadAsync();
            ShowAccentSwatches();
            ViewModel.ReapplyPickerSelections();
            ViewModel.BeginTracking();
            // Rebuild once the whole template is up, in case a SizeChanged fired against a
            // partially realised tree before Loaded and cached an incomplete list.
            _valueControls = null;
            ApplyResponsiveLayout(ActualWidth);
            // Loading applies the selection written in the markup, over the one a link to a section asked for.
            if (_linkedSection is { } section) SectionBar.SelectedItem = SectionBar.Items[section];
            _linkedSection = null;
            UpdateSections();
            await ViewModel.CheckMicrophonePermissionAsync();
        };
        SizeChanged += (_, args) => ApplyResponsiveLayout(args.NewSize.Width);
        // LostFocus bubbles, so one handler covers every text and key field: leaving a field saves
        // it at once instead of waiting out the typing pause.
        SettingsContent.LostFocus += (_, args) =>
        {
            if (args.OriginalSource is TextBox or PasswordBox)
            {
                ViewModel.FlushPendingEdits(syncText: true);
            }
        };
        ActualThemeChanged += (_, _) =>
        {
            ViewModel.RefreshPermissionPresentation();
            ShowAccentSwatches();
        };
    }

    public static Brush PermissionDot(bool granted, bool missing) => Themes.ThemeBrushes.Get(
        granted ? "MuesliSuccessBrush" : missing ? "MuesliErrorBrush" : "MuesliTextTertiaryBrush");

    private void ShowAccentSwatches()
    {
        AccentSwatches.Children.Clear();
        for (var index = 0; index < SettingsPageViewModel.RecordingColors.Length; index++)
        {
            var choice = index;
            var (hex, name) = SettingsPageViewModel.RecordingColors[choice];
            var roles = MuesliAccentRoles.For(hex, ActualTheme != ElementTheme.Light);
            var swatch = new RadioButton
            {
                Style = (Style)Resources["AccentSwatchStyle"],
                GroupName = "AccentColor",
                Background = new SolidColorBrush(Opaque(roles.Fill)),
                Foreground = new SolidColorBrush(Opaque(roles.OnFill)),
                IsChecked = choice == ViewModel.RecordingColorIndex
            };
            AutomationProperties.SetName(swatch, name);
            ToolTipService.SetToolTip(swatch, choice == 0 ? "Default (adaptive blue)" : name);
            swatch.Checked += (_, _) => ViewModel.RecordingColorIndex = choice;
            AccentSwatches.Children.Add(swatch);
        }
    }

    private void CheckSelectedAccent()
    {
        if (AccentSwatches.Children.ElementAtOrDefault(ViewModel.RecordingColorIndex) is RadioButton swatch) swatch.IsChecked = true;
    }

    private static global::Windows.UI.Color Opaque(int rgb) =>
        global::Windows.UI.Color.FromArgb(0xFF, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    /// <summary>
    /// Lets another page deep-link a Settings section (for example the Shortcuts page's
    /// "Configure in Settings" action for Computer Use).
    /// </summary>
    private void ManageCleanupPresets_Click(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(CleanupPresetsPage));

    private void ManageTemplates_Click(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(MeetingTemplatesPage));

    private void ViewCleanupModels_Click(object sender, RoutedEventArgs e)
    {
        ModelsPage.OpenCleanupTabNext();
        (App.Window as MainWindow)?.ShellPage?.NavigateTo("models");
    }

    private void ManageAppFormatting_Click(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(DictationFormattingPage));

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.NavigationMode == NavigationMode.Back)
        {
            OpenSection(_lastSection);
            return;
        }
        if (e.Parameter is not string key) return;
        var index = key switch
        {
            "general" => 0,
            "dictation" => 1,
            "computer-use" => 2,
            "meetings" => 3,
            "appearance" => 4,
            "experimental" => 5,
            _ => -1
        };
        OpenSection(index);
    }

    private void OpenSection(int index)
    {
        if (index < 0 || index >= SectionBar.Items.Count) return;
        _linkedSection = index;
        SectionBar.SelectedItem = SectionBar.Items[index];
        ViewModel.SectionIndex = index;
        UpdateSections();
    }

    /// <summary>
    /// Text that is still waiting out its typing pause is saved before the page goes away.
    /// </summary>
    protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
    {
        base.OnNavigatingFrom(e);
        ViewModel.FlushPendingEdits();
        _lastSection = ViewModel.SectionIndex;
    }

    public static Visibility BoolToVisibility(bool value) =>
        value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility InvertBoolToVisibility(bool value) =>
        value ? Visibility.Collapsed : Visibility.Visible;

    public static string Minutes(int count) => count == 1 ? "minute" : "minutes";

    private void SectionBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        ViewModel.SectionIndex = sender.SelectedItem is null ? 0 : sender.Items.IndexOf(sender.SelectedItem);
        UpdateSections();
        // With the header pinned (P5-10), a retained scroll offset would open the next tab
        // mid-page with no way to tell that you are not at its top.
        ContentScroller.ChangeView(null, 0, null, disableAnimation: true);
        if (ViewModel.ShowDictation || ViewModel.ShowMeetings)
        {
            ViewModel.ReapplyPickerSelections();
        }
    }

    private void UpdateSections()
    {
        GeneralPanel.Visibility = ViewModel.ShowGeneral ? Visibility.Visible : Visibility.Collapsed;
        DictationPanel.Visibility = ViewModel.ShowDictation ? Visibility.Visible : Visibility.Collapsed;
        ComputerUsePanel.Visibility = ViewModel.ShowComputerUse ? Visibility.Visible : Visibility.Collapsed;
        MeetingsPanel.Visibility = ViewModel.ShowMeetings ? Visibility.Visible : Visibility.Collapsed;
        AppearancePanel.Visibility = ViewModel.ShowAppearance ? Visibility.Visible : Visibility.Collapsed;
        ExperimentalPanel.Visibility = ViewModel.ShowExperimental ? Visibility.Visible : Visibility.Collapsed;
        StatusBar.Severity = ViewModel.IsStatusError ? InfoBarSeverity.Error : InfoBarSeverity.Success;
    }

    private async void OpenPermissionSettings_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not SettingsPermissionItem item || !item.CanOpenSystemSettings)
        {
            return;
        }

        _ = await global::Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:privacy-microphone"));
    }

    /// <summary>
    /// P5-11. The export folder used to be an unexplained empty field with no way to pick one.
    /// </summary>
    private async void BrowseExportFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = await App.FilePickers.PickFolderAsync("Choose the meeting notes export folder");
            if (!string.IsNullOrWhiteSpace(folder))
            {
                ViewModel.AutoExportMarkdownDirectory = folder;
                ViewModel.FlushPendingEdits();
            }
        }
        catch (Exception exception)
        {
            ViewModel.ReportFolderPickerFailure(exception.Message);
        }
    }

    /// <summary>
    /// Gutter, reading-width column and value-control widths for the current *content* width.
    /// </summary>
    /// <remarks>
    /// Two things are deliberate here.
    /// <para>
    /// The padding comes verbatim from <see cref="MuesliPageMetrics.ContentPadding"/> and the
    /// header's horizontal margin from <see cref="MuesliPageMetrics.Gutter"/>, which App.xaml
    /// documents as the sibling-alignment half of the same token. This page previously keyed its
    /// own 840/1008/1280 breakpoints off the *window* width, which is why its gutter drifted from
    /// the other pages (P1-04).
    /// </para>
    /// <para>
    /// P5-03: the header and the scroll column are pinned to one computed width, so the tab strip
    /// no longer tracks the widest card of whichever tab happens to be visible.
    /// </para>
    /// </remarks>
    private void ApplyResponsiveLayout(double contentWidth)
    {
        if (contentWidth <= 0)
        {
            return;
        }

        var padding = MuesliPageMetrics.ContentPadding(contentWidth);
        SettingsContent.Padding = padding;

        var maxWidth = Token("MuesliPageContentMaxWidth", 1040d);
        SettingsContent.Width = Math.Min(contentWidth, maxWidth);
        SettingsHeader.Width = Math.Max(0, SettingsContent.Width - padding.Left - padding.Right);
        SettingsHeader.Margin = new Thickness(
            MuesliPageMetrics.Gutter(contentWidth),
            HeaderTopMargin,
            MuesliPageMetrics.Gutter(contentWidth),
            HeaderBottomMargin);

        var compact = MuesliPageMetrics.IsCompact(contentWidth);
        var medium = MuesliPageMetrics.IsMedium(contentWidth);
        var valueWidth = compact ? 196d : medium ? 240d : 300d;
        foreach (var control in ValueControls())
        {
            control.MinWidth = valueWidth;
            control.MaxWidth = Math.Max(valueWidth, 360);
            PlaceControl(control, belowLabel: SettingsHeader.Width < StackedRowWidth);
        }

        DataActions.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
        PushToTalkHost.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
        ExportFolderHost.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
        ExportFolderHost.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
    }

    private static void PlaceControl(FrameworkElement control, bool belowLabel)
    {
        if (control.Parent is not Grid { ColumnDefinitions.Count: 2 } row || row.Children.Count != 2) return;
        if (belowLabel && row.RowDefinitions.Count == 0)
        {
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        Grid.SetRow(control, belowLabel ? 1 : 0);
        Grid.SetColumn(control, belowLabel ? 0 : 1);
        Grid.SetColumnSpan(control, belowLabel ? 2 : 1);
        control.HorizontalAlignment = belowLabel ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        control.Margin = new Thickness(0, belowLabel ? 8 : 0, 0, 0);
    }

    private const double StackedRowWidth = 540;
    private const double HeaderTopMargin = 8;
    private const double HeaderBottomMargin = 14;

    /// <summary>
    /// Every <see cref="ComboBox"/> plus the text boxes tagged as value controls. All six section
    /// panels are declared inline and only collapsed, so one walk sees them all; the lazily
    /// realised permission rows contain neither kind of control.
    /// </summary>
    private List<FrameworkElement> ValueControls()
    {
        if (_valueControls is { Count: > 0 })
        {
            return _valueControls;
        }

        _valueControls = [];
        foreach (var element in Descendants(this))
        {
            switch (element)
            {
                case ComboBox picker:
                    _valueControls.Add(picker);
                    break;
                case TextBox { Tag: "value" } box:
                    _valueControls.Add(box);
                    break;
                case PasswordBox key:
                    _valueControls.Add(key);
                    break;
            }
        }

        return _valueControls;
    }

    private static double Token(string key, double fallback) =>
        Application.Current?.Resources is { } resources &&
        resources.TryGetValue(key, out var value) &&
        value is double typed
            ? typed
            : fallback;

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in Descendants(child))
            {
                yield return descendant;
            }
        }
    }
}
