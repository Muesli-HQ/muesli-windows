using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class SettingsPage : Page
{
    /// <summary>Value controls that carry the responsive right-hand width, cached after first layout.</summary>
    private List<FrameworkElement>? _valueControls;

    private bool _claudeCodeCheckHovered;
    private bool _claudeCodeCheckFocused;

    private void ClaudeCodeCheckButton_HoverChanged(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _claudeCodeCheckHovered = ClaudeCodeCheckButton.IsPointerOver;
        UpdateClaudeCodeCheckButton();
    }

    private void ClaudeCodeCheckButton_FocusChanged(object sender, RoutedEventArgs e)
    {
        // Keyboard users get the same reveal as the pointer: focusing the button offers the check.
        _claudeCodeCheckFocused = ClaudeCodeCheckButton.FocusState == FocusState.Keyboard;
        UpdateClaudeCodeCheckButton();
    }

    /// <summary>
    /// Green "Connected" while Claude Code is found and signed in; "Check again" when it is not,
    /// or while the pointer or keyboard focus is on the button.
    /// </summary>
    private void UpdateClaudeCodeCheckButton()
    {
        if (ClaudeCodeCheckButton is null) return;
        var showConnected = ViewModel.IsClaudeCodeConnected && !_claudeCodeCheckHovered && !_claudeCodeCheckFocused;
        ClaudeCodeCheckLabel.Text = showConnected ? "Connected" : "Check again";
        // Segoe Fluent CheckMark / Refresh.
        ClaudeCodeCheckIcon.Glyph = showConnected ? "" : "";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            ClaudeCodeCheckButton,
            ViewModel.IsClaudeCodeConnected ? "Claude Code connected. Check again" : "Check Claude Code again");
        if (showConnected)
        {
            var success = Themes.ThemeBrushes.Get("MuesliSuccessTextBrush", ActualTheme);
            ClaudeCodeCheckButton.Background = Themes.ThemeBrushes.Get("MuesliSuccessMutedBrush", ActualTheme);
            ClaudeCodeCheckButton.BorderBrush = success;
            ClaudeCodeCheckButton.Foreground = success;
            ClaudeCodeCheckIcon.Foreground = success;
            ClaudeCodeCheckLabel.Foreground = success;
        }
        else
        {
            ClaudeCodeCheckButton.ClearValue(Control.BackgroundProperty);
            ClaudeCodeCheckButton.ClearValue(Control.BorderBrushProperty);
            ClaudeCodeCheckButton.ClearValue(Control.ForegroundProperty);
            ClaudeCodeCheckIcon.ClearValue(IconElement.ForegroundProperty);
            ClaudeCodeCheckLabel.ClearValue(TextBlock.ForegroundProperty);
        }
    }

    private int? _linkedSection;

    public SettingsPageViewModel ViewModel { get; } = new(
        App.Settings,
        App.Library,
        App.Startup,
        App.Dialogs,
        App.ComputerUse,
        App.Dictation,
        App.LibraryDeletion);

    public SettingsPage()
    {
        InitializeComponent();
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

            if (args.PropertyName is nameof(ViewModel.IsClaudeCodeConnected))
            {
                UpdateClaudeCodeCheckButton();
            }
        };
        ActualThemeChanged += (_, _) => UpdateClaudeCodeCheckButton();
        Loaded += async (_, _) =>
        {
            // Loading applies the selection written in the markup, over the one a link to a section asked for.
            if (_linkedSection is { } section) SectionBar.SelectedItem = SectionBar.Items[section];
            _linkedSection = null;
            UpdateClaudeCodeCheckButton();
            await ViewModel.LoadAsync();
            // Rebuild once the whole template is up, in case a SizeChanged fired against a
            // partially realised tree before Loaded and cached an incomplete list.
            _valueControls = null;
            ApplyResponsiveLayout(ActualWidth);
            UpdateSections();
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
        ActualThemeChanged += (_, _) => ViewModel.RefreshPermissionPresentation();
    }

    /// <summary>
    /// Lets another page deep-link a Settings section (for example the Shortcuts page's
    /// "Configure in Settings" action for Computer Use).
    /// </summary>
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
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
    }

    public static Visibility BoolToVisibility(bool value) =>
        value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility InvertBoolToVisibility(bool value) =>
        value ? Visibility.Collapsed : Visibility.Visible;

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

    /// <summary>
    /// The field's own new value is saved, then the box shows the delay in effect: rounded, brought
    /// into range, or the saved one again after the field was cleared.
    /// </summary>
    private void HotkeyThreshold_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        ViewModel.SetActivationDelay(args.NewValue);
        sender.Value = ViewModel.HotkeyTriggerThresholdMs;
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
        var columnWidth = Math.Max(0, Math.Min(contentWidth - padding.Left - padding.Right, maxWidth));
        SettingsContent.MinWidth = columnWidth;
        SettingsHeader.Width = columnWidth;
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
        }

        DataActions.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
        ComputerUseLimitsHost.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
        ComputerUseActions.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
        PushToTalkHost.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
        ExportFolderHost.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
        ExportFolderHost.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
    }

    private const double HeaderTopMargin = 22;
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
