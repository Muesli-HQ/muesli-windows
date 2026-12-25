using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Muesli.Windows.Services.Appearance;
using Muesli.Windows.Services.Shell;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class SettingsPage : Page
{
    public const string AppFormattingLink = "app-formatting";

    private static int _lastSection;
    private int? _linkedSection;
    private bool _linkedToAppFormatting;

    public SettingsPageViewModel ViewModel { get; } = new(
        App.Settings,
        App.Library,
        App.Startup,
        App.Dialogs,
        App.ComputerUse,
        App.Dictation,
        App.ApplyMeetingDetection);

    private void NumberBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (double.IsNaN(args.NewValue)) sender.Value = args.OldValue;
    }

    public SettingsPage()
    {
        InitializeComponent();
        SummaryProviderRows.Attach(ViewModel);
        CleanupProviderRows.Attach(ViewModel);
        OpenAIDictationConnection.Attach(ViewModel);
        GeminiDictationConnection.Attach(ViewModel);
        AppFormatting.Used += MarkAppFormattingSeen;
        AppFormattingNewBadge.Visibility = BoolToVisibility(NewFeatures.IsNew(App.Settings.Load(), NewFeatures.AppFormatting));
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
            if (args.PropertyName is nameof(ViewModel.ThemeIndex)) CheckSelectedTheme();
        };
        Loaded += async (_, _) =>
        {
            await ViewModel.LoadAsync();
            ShowAccentSwatches();
            CheckSelectedTheme();
            ViewModel.ReapplyPickerSelections();
            ViewModel.BeginTracking();
            ApplyResponsiveLayout(ActualWidth);
            // Loading applies the selection written in the markup, over the one a link to a section asked for.
            if (_linkedSection is { } section) SectionBar.SelectedItem = SectionBar.Items[section];
            _linkedSection = null;
            UpdateSections();
            if (_linkedToAppFormatting) DispatcherQueue.TryEnqueue(ScrollToAppFormatting);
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

    private void MarkAppFormattingSeen()
    {
        AppFormattingNewBadge.Visibility = Visibility.Collapsed;
        if (NewFeatures.IsNew(App.Settings.Load(), NewFeatures.AppFormatting))
            App.Settings.TrySave(settings => NewFeatures.MarkSeen(settings, NewFeatures.AppFormatting));
    }

    private void ScrollToAppFormatting()
    {
        _linkedToAppFormatting = false;
        UpdateLayout();
        var top = AppFormattingHeading.TransformToVisual(SettingsContent).TransformPoint(default).Y;
        ContentScroller.ChangeView(null, top, null, disableAnimation: true);
    }

    private void Theme_Checked(object sender, RoutedEventArgs e) =>
        ViewModel.ThemeIndex = AppThemes.IndexOf(ThemeOrder[ThemeChoices.Children.IndexOf((UIElement)sender)]);

    private void CheckSelectedTheme()
    {
        var theme = AppThemes.All.ElementAtOrDefault(ViewModel.ThemeIndex) ?? AppThemes.FollowWindows;
        ((RadioButton)ThemeChoices.Children[Array.IndexOf(ThemeOrder, theme)]).IsChecked = true;
    }

    private static readonly string[] ThemeOrder = [AppThemes.Light, AppThemes.FollowWindows, AppThemes.Dark, AppThemes.UltraDark];

    private void TestMicrophone_Click(object sender, RoutedEventArgs e) => ViewModel.TestMicrophoneCommand.Execute(null);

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
        ShowIndicatorColor();
    }

    private void CheckSelectedAccent()
    {
        ShowIndicatorColor();
        if (AccentSwatches.Children.ElementAtOrDefault(ViewModel.RecordingColorIndex) is RadioButton swatch) swatch.IsChecked = true;
    }

    private void ShowIndicatorColor() => IndicatorStyles.ShowRecordingColor(
        SettingsPageViewModel.RecordingColors.ElementAtOrDefault(ViewModel.RecordingColorIndex).Hex ?? App.Settings.Load().RecordingColorHex);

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
            "dictation" or AppFormattingLink => 1,
            "computer-use" => 2,
            "meetings" => 3,
            "appearance" => 4,
            "experimental" => 5,
            _ => -1
        };
        OpenSection(index);
        _linkedToAppFormatting = key == AppFormattingLink;
        if (_linkedToAppFormatting && IsLoaded) DispatcherQueue.TryEnqueue(ScrollToAppFormatting);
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

    public static string Seconds(int count) => count == 1 ? "second" : "seconds";

    public static string Retries(int count) => count == 1 ? "retry" : "retries";

    private void SectionBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        ViewModel.SectionIndex = sender.SelectedItem is null ? 0 : sender.Items.IndexOf(sender.SelectedItem);
        UpdateSections();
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
        if (ViewModel.ShowDictation) AppFormatting.Open();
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

    private void ApplyResponsiveLayout(double contentWidth)
    {
        if (contentWidth <= 0) return;
        SettingsContent.Padding = MuesliPageMetrics.ContentPadding(contentWidth);
        DataActions.Orientation = MuesliPageMetrics.IsCompact(contentWidth) ? Orientation.Vertical : Orientation.Horizontal;
    }
}
