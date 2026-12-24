using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;
using Muesli.Windows.WinUI.Themes;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class DictationRow : UserControl
{
    private const string CopyIcon = "\uE8C8";
    private const string TraceIcon = "\uE9D5";
    private const string DoneIcon = "\uE73E";
    private const string ExpandIcon = "\uE70D";
    private const string CollapseIcon = "\uE70E";
    private const int SnippetLength = 90;
    private const double HeightTolerance = 4;
    private static readonly TimeSpan ConfirmationTime = TimeSpan.FromSeconds(1.6);
    private static readonly TimeSpan ResizeSettleTime = TimeSpan.FromMilliseconds(150);
    private static (string Id, string Message)? _corrected;

    public static readonly DependencyProperty ItemProperty = DependencyProperty.Register(
        nameof(Item), typeof(PersistedDictation), typeof(DictationRow), new PropertyMetadata(null, (owner, _) => ((DictationRow)owner).Show()));

    private readonly RowActionReveal _reveal;
    private readonly DispatcherQueueTimer _confirmationEnd;
    private readonly DispatcherQueueTimer _resizeEnd;
    private ComputerUseRun? _run;
    private string? _recordingPath;
    private bool _showsFullText;
    private bool _showsTrail;

    public DictationRow()
    {
        InitializeComponent();
        _reveal = new RowActionReveal(this, Actions);
        _confirmationEnd = Timer(ConfirmationTime, HideConfirmation);
        _resizeEnd = Timer(ResizeSettleTime, FitFullText);
        InitializeCorrection();
        Loaded += (_, _) =>
        {
            App.Dictation.Changed += OnDictationChanged;
            ShowRecording();
        };
        Unloaded += (_, _) =>
        {
            App.Dictation.Changed -= OnDictationChanged;
            _resizeEnd.Stop();
            HideConfirmation();
            CloseCorrection();
        };
        ActualThemeChanged += (_, _) => ShowRun();
    }

    public PersistedDictation? Item
    {
        get => (PersistedDictation?)GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    public void Activate()
    {
        if (_run is not null) ToggleTrail();
        else Copy();
    }

    private void Show()
    {
        HideConfirmation();
        CloseCorrection();
        _showsFullText = false;
        _showsTrail = false;
        if (Item is not { } item) return;
        TimeLabel.Text = HistoryFormat.Time(item.Timestamp);
        Preview.Text = item.Text;
        FullText.Text = item.Text;
        AppIcon.Target = HistoryApps.Of(item.AppId, item.AppName);
        var isCommand = item.ModelProfile == ComputerUseConfiguration.HistoryLabel;
        CommandBadge.Visibility = Visible(isCommand);
        _run = isCommand ? ComputerUseRun.Load(App.Library.Profile.RootDirectory, item.Id) : null;
        ShowRun();
        ShowText();
        DispatcherQueue.TryEnqueue(ShowText);
        ShowRecording();
        if (_corrected is { } corrected && corrected.Id == item.Id)
        {
            _corrected = null;
            Confirm(corrected.Message, null);
        }
    }

    private void ShowText()
    {
        var overflows = Preview.IsTextTrimmed;
        var measured = Preview.ActualWidth > 0;
        var showsFull = _showsFullText || (measured && !overflows);
        FullText.Visibility = Visible(showsFull);
        Preview.Opacity = showsFull ? 0 : 1;
        Preview.IsHitTestVisible = !showsFull;
        AutomationProperties.SetAccessibilityView(Preview, showsFull ? AccessibilityView.Raw : AccessibilityView.Content);
        MoreButton.Visibility = Visible(overflows);
        MoreButton.Content = _showsFullText ? "Show less" : "Show more";
        AutomationProperties.SetName(MoreButton, _showsFullText ? "Collapse dictation text" : "Show full dictation text");
    }

    private void Preview_IsTextTrimmedChanged(TextBlock sender, IsTextTrimmedChangedEventArgs args) => ShowText();

    private void FullText_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.PreviousSize.Width > 0 && e.NewSize.Width != e.PreviousSize.Width) _resizeEnd.Start();
    }

    private void FitFullText()
    {
        var isTooTall = _showsFullText || FullText.ActualHeight > Preview.ActualHeight + HeightTolerance;
        if (!isTooTall || FullText.Visibility != Visibility.Visible || FullText.FocusState != FocusState.Unfocused) return;
        var text = FullText.Text;
        FullText.Text = "";
        FullText.Text = text;
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        _showsFullText = !_showsFullText;
        ShowText();
    }

    private void ShowRun()
    {
        var hasRun = Visible(_run is not null);
        RunStatus.Visibility = hasRun;
        DetailsButton.Visibility = hasRun;
        CopyTraceButton.Visibility = hasRun;
        CopyTraceMenuItem.Visibility = hasRun;
        _reveal.Pin(_run is not null || _confirmationEnd.IsRunning);
        if (_run is { } run)
        {
            RunStatus.Text = run.StatusLabel;
            RunStatus.Foreground = ThemeBrushes.Get(run.Status switch
            {
                "done" => "MuesliSuccessTextBrush",
                "confirm" or "timed_out" => "MuesliWarningTextBrush",
                "failed" => "MuesliDestructiveTextBrush",
                _ => "MuesliTextTertiaryBrush"
            });
            var details = _showsTrail ? "Hide details" : "Show details";
            DetailsGlyph.Glyph = _showsTrail ? CollapseIcon : ExpandIcon;
            AutomationProperties.SetName(DetailsButton, details);
            ToolTipService.SetToolTip(DetailsButton, details);
        }

        if (_showsTrail && _run is { } shown)
        {
            FindName(nameof(Trail));
            TrailSteps.ItemsSource = shown.Steps;
        }

        if (Trail is not null) Trail.Visibility = Visible(_showsTrail);
    }

    private void ToggleTrail()
    {
        _showsTrail = !_showsTrail;
        ShowRun();
    }

    private void Details_Click(object sender, RoutedEventArgs e) => ToggleTrail();

    private void Copy_Click(object sender, RoutedEventArgs e) => Copy();

    private void CopyTrace_Click(object sender, RoutedEventArgs e)
    {
        if (Item is { } item && _run is { } run) CopyText(run.TraceText(item.Text), "Trace copied", CopyTraceGlyph);
    }

    private void Copy()
    {
        if (Item is { } item) CopyText(item.Text, "Copied", CopyGlyph);
    }

    private async void CopyText(string text, string confirmation, FontIcon glyph)
    {
        try
        {
            await App.Clipboard.SetTextAsync(text);
            Confirm(confirmation, glyph);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await App.Dialogs.ShowWarningAsync(WinUiClipboardService.DescribeFailure(exception), "Could not copy the dictation");
        }
    }

    private void Confirm(string message, FontIcon? glyph)
    {
        HideConfirmation();
        Confirmation.Text = message;
        Confirmation.Visibility = Visibility.Visible;
        if (glyph is not null)
        {
            glyph.Glyph = DoneIcon;
            glyph.Foreground = Confirmation.Foreground;
        }

        _confirmationEnd.Start();
        _reveal.Pin(true);
        FrameworkElementAutomationPeer.FromElement(Confirmation)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void HideConfirmation()
    {
        _confirmationEnd.Stop();
        Confirmation.Visibility = Visibility.Collapsed;
        CopyGlyph.Glyph = CopyIcon;
        CopyTraceGlyph.Glyph = TraceIcon;
        CopyGlyph.ClearValue(IconElement.ForegroundProperty);
        CopyTraceGlyph.ClearValue(IconElement.ForegroundProperty);
        _reveal.Pin(_run is not null);
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Item is not { } item) return;
        var recording = _recordingPath is null ? "" : " Its saved recording is deleted too.";
        try
        {
            var choice = await App.Dialogs.ConfirmAsync(
                $"Are you sure you want to delete this dictation?{recording} This cannot be undone.\n\n{HistoryFormat.Time(item.Timestamp)} · “{Snippet(item.Text)}”",
                "Delete Dictation");
            if (choice != AppDialogChoice.Primary) return;
            FocusNeighbour();
            App.Library.DeleteDictation(item.Id);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await App.Dialogs.ShowWarningAsync(exception.Message, "Could not delete the dictation");
        }
    }

    private void FocusNeighbour()
    {
        DependencyObject? container = this;
        while (container is not null and not ListViewItem) container = VisualTreeHelper.GetParent(container);
        if (container is null || ItemsControl.ItemsControlFromItemContainer(container) is not ListViewBase list) return;
        var index = list.IndexFromContainer(container);
        var neighbour = list.ContainerFromIndex(index + 1) ?? (index > 0 ? list.ContainerFromIndex(index - 1) : null);
        (neighbour as Control)?.Focus(FocusState.Programmatic);
    }

    private static string Snippet(string text)
    {
        var single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= SnippetLength ? single : single[..SnippetLength].TrimEnd() + "…";
    }

    private static Visibility Visible(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private DispatcherQueueTimer Timer(TimeSpan interval, Action elapsed)
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = interval;
        timer.IsRepeating = false;
        timer.Tick += (_, _) => elapsed();
        return timer;
    }
}
