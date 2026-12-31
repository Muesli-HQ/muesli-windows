using Muesli.Windows.WinUI.Themes;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;
using Muesli.Windows.WinUI.ViewModels;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Windows.Graphics;
using Windows.System;

namespace Muesli.Windows.WinUI;

public sealed class OnboardingBoolVisConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var visible = value is true or Microsoft.UI.Xaml.Media.ImageSource;
        if (Invert) visible = !visible;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

public sealed partial class OnboardingWindow : Window
{
    // macOS OnboardingWindowController: a 640 x 520 window. Windows steps carry more controls, so
    // the default is a little taller; ResizeForDpi clamps to the work area and the content scrolls.
    private const double DefaultWidthDip = 640;
    // P8-02: the permissions step is the tallest, and at 700 DIP its last row was cut in half by the
    // fixed footer. 780 DIP clears it on a 1080p/125 % display; ResizeForDpi clamps to the work area
    // so a shorter display still gets a window that fits and the ScrollViewer keeps the overflow
    // reachable.
    private const double DefaultHeightDip = 600;
    private const double MinimumWidthDip = 560;
    private const double MinimumHeightDip = 520;
    private const double RailWidthDip = 236;

    private readonly IntPtr _hwnd;
    private double _effectiveWidthDip = DefaultWidthDip;
    private double _effectiveHeightDip = DefaultHeightDip;
    private uint _lastDpi;
    private bool _resizingForDpi;
    private readonly HotkeyRecorder _hotkeyRecorder = new();

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    public OnboardingViewModel ViewModel { get; }

    // Decode off the UI thread and retain no app artwork in the user's library.
    private async void ImportIconChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not Image image) return;
        image.Source = null;
        if (args.NewValue is not SetupImportCardViewModel card || card.IconPath is not { } path) return;
        try
        {
            var bytes = await Task.Run(() => AppIconCache.ReadIconPng(path));
            if (bytes is null) return;
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            if (ReferenceEquals(image.DataContext, card)) image.Source = bitmap;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // An uninstall, a missing resource or an unreadable icon leaves the generic glyph.
        }
    }

    public OnboardingWindow()
    {
        ViewModel = new OnboardingViewModel(
            App.Settings,
            App.Startup,
            App.Dictation,
            App.Models,
            new OnboardingProgressStore(App.Library.Profile.OnboardingProgressPath),
            new SetupImportViewModel(
                App.Library.LoadDictionary,
                App.Library.SaveDictionary,
                new WinUiFilePickerService(() => _hwnd),
                SetupImportSource.Detect(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles))));
        InitializeComponent();
        ShowShortcutMode();
        // A development slot names itself in the taskbar preview and Alt+Tab; other builds keep
        // the welcome title from XAML.
        if (Muesli.Windows.Core.Profiles.MuesliDevSlot.Current is not null)
        {
            Title = Muesli.Windows.Core.Profiles.MuesliDevSlot.AppDisplayName;
        }
        RootGrid.DataContext = ViewModel;
        ViewModel.Completed += (_, finished) =>
        {
            Completed = finished;
            Close();
        };
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ViewModel.Step))
            {
                // A retained offset would open the next step mid-card with no cue that anything sits
                // above, the same reason Prompt 5 reset the Settings scroller on tab change.
                ContentScroller.ChangeView(null, 0, null, true);
                UpdateScrollAffordance();
                ViewModel.CancelHotkeyRecording();
            }
            else if (args.PropertyName == nameof(ViewModel.IsRecordingHotkey))
            {
                ApplyRecordingChrome();
            }
            else if (args.PropertyName == nameof(ViewModel.IsToggleShortcut))
            {
                // Queued: a mode that was refused is put back while the selector still reports the click.
                DispatcherQueue.TryEnqueue(ShowShortcutMode);
            }
            else if (args.PropertyName == nameof(ViewModel.MicrophoneLevel))
            {
                ApplyMicrophoneLevel(ViewModel.MicrophoneLevel);
            }
        };
        RootGrid.PreviewKeyDown += RootGrid_PreviewKeyDown;
        RootGrid.PreviewKeyUp += RootGrid_PreviewKeyUp;
        Activated += (_, args) =>
        {
            // The keys go to another window now, so the recorder would wait with both shortcuts paused.
            if (args.WindowActivationState == WindowActivationState.Deactivated) ViewModel.CancelHotkeyRecording();
        };

        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _lastDpi = GetDpiForWindow(_hwnd);
        // P8-03: without this the OS paints the system-accent DWM title bar and setup reads as a
        // different product from the dashboard, which has extended into its own title bar since P1-02.
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        ResizeForDpi(_lastDpi, forceDefaultSize: true);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = true;
            presenter.IsResizable = true;
        }

        AppWindow.Changed += AppWindow_Changed;
        Closed += (_, _) => ViewModel.Dispose();
        RootGrid.ActualThemeChanged += (_, _) => App.ApplyCaptionButtonColors(AppWindow, RootGrid.ActualTheme);
        RootGrid.Loaded += (_, _) =>
        {
            App.ApplyCaptionButtonColors(AppWindow, RootGrid.ActualTheme);
            ResizeForDpi(GetDpiForWindow(_hwnd), forceDefaultSize: false);
            ApplyCompactLayout(RootGrid.ActualWidth);
            UpdateScrollAffordance();
        };
        // The ScrollViewer's own SizeChanged does not fire when the step swaps one card stack for a
        // taller one, so the content panel drives the same re-evaluation.
        ContentColumn.SizeChanged += ContentScroller_SizeChanged;
    }

    public bool Completed { get; private set; }

    public static VerticalAlignment StepAlignment(int step) =>
        step is OnboardingSteps.Welcome or OnboardingSteps.Ready
            ? VerticalAlignment.Center : VerticalAlignment.Top;

    public static Visibility ToVisibility(bool value) =>
        value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility ToInvertedVisibility(bool value) =>
        value ? Visibility.Collapsed : Visibility.Visible;

    public static bool Not(bool value) => !value;

    public Visibility BoolToVisibility(bool value) => ToVisibility(value);

    /// <summary>Ready checklist: a filled check when done, an empty circle otherwise.</summary>
    public static string CheckGlyph(bool done) => done ? "\uEC61" : "\uEA3A";

    public static Microsoft.UI.Xaml.Media.Brush CheckBrush(bool done) =>
        ThemeBrushes.Get(done ? "MuesliSuccessBrush" : "MuesliTextTertiaryBrush", ElementTheme.Dark);

    /// <summary>An unfinished row names its action with a chevron, in the accent, like a link.</summary>
    public static string ActionText(string gateLabel) => gateLabel + "  ›";

    private void UseCase_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id }) ViewModel.ToggleUseCaseCommand.Execute(id);
    }

    private void ModelChoice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: OnboardingModelChoice choice })
        {
            ViewModel.SelectModelChoiceCommand.Execute(choice);
        }
    }

    private void ShortcutKey_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: OnboardingKeyViewModel key }) ViewModel.PressKeyCommand.Execute(key);
    }

    private void ShortcutModeBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is { } chosen) ViewModel.ChooseShortcutMode(chosen == ToggleModeItem);
    }

    private void ShowShortcutMode()
    {
        var mode = ViewModel.IsToggleShortcut ? ToggleModeItem : HoldModeItem;
        if (ShortcutModeBar.SelectedItem != mode) ShortcutModeBar.SelectedItem = mode;
    }

    /// <summary>
    /// "Press shortcut keys…" listens for the next key, as the macOS recorder does. Preview events run
    /// before the focused button sees the key, so Space and Enter record instead of clicking it.
    /// </summary>
    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!ViewModel.IsRecordingHotkey) return;
        e.Handled = true;
        if (e.Key == VirtualKey.Escape)
        {
            ViewModel.CancelHotkeyRecording();
            return;
        }
        ViewModel.ShowPhysicalKey(HotkeyRecorder.ToKey(e), down: true);
        if (_hotkeyRecorder.KeyDown(e) is { } gesture) ViewModel.ApplyRecordedHotkey(gesture);
    }

    private void RootGrid_PreviewKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (!ViewModel.IsRecordingHotkey) return;
        e.Handled = true;
        ViewModel.ShowPhysicalKey(HotkeyRecorder.ToKey(e), down: false);
        if (_hotkeyRecorder.KeyUp(e) is { } gesture) ViewModel.ApplyRecordedHotkey(gesture);
    }

    /// <summary>While listening, the key cap takes the accent tint (macOS .tinted).</summary>
    /// <summary>
    /// Lights the signal bars up to the current level, like a phone's signal indicator: the first
    /// bar for any sound, all six for loud speech. Only opacity changes, so colours stay themed.
    /// </summary>
    private void ApplyMicrophoneLevel(double level)
    {
        var bars = MicrophoneMeter.Children;
        for (var index = 0; index < bars.Count; index++)
        {
            if (bars[index] is Grid { Children.Count: > 1 } bar)
            {
                bar.Children[1].Opacity = level >= (index + 1) / (bars.Count + 1.0) ? 1 : 0;
            }
        }
    }

    /// <summary>The tint itself is markup (theme brushes follow this dark window); start a fresh capture.</summary>
    private void ApplyRecordingChrome()
    {
        if (ViewModel.IsRecordingHotkey) _hotkeyRecorder.Reset();
    }

    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        ApplyCompactLayout(e.NewSize.Width);

    private void ApplyCompactLayout(double width)
    {
        // macOS onboarding has no step rail: the bottom-bar dots carry progress.
        var compact = true;
        var stackedFooter = width > 0 && width < 520;
        StepRail.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        RailSplitter.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        RailColumn.Width = compact ? new GridLength(0) : new GridLength(RailWidthDip);
        // Shared gutter and vertical rhythm (App.xaml:26-45 contract) rather than this window's own
        // 20/32 pair. The rail-visibility threshold above stays local because it is a structural
        // choice, not a padding one. The old bottom padding of 8 (0 when compact) is what let the
        // permissions list sit flush against the footer bar and read as clipped (P8-02).
        var contentWidth = Math.Max(0, width - (compact ? 0 : RailWidthDip + 1));
        var padding = MuesliPageMetrics.ContentPadding(contentWidth);
        ContentColumn.Padding = padding;
        FooterBar.Padding = new Thickness(32, 16, 32, 16);
        TitleText.FontSize = 26;

        FooterActions.Orientation = stackedFooter ? Orientation.Vertical : Orientation.Horizontal;
        SkipButton.HorizontalAlignment = stackedFooter ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        NextButton.HorizontalAlignment = stackedFooter ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        FinishButton.HorizontalAlignment = stackedFooter ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
    }

    // P8-02: the permissions step is taller than the window, and a WinUI ScrollViewer offers no
    // persistent cue that content continues below the fold — its ScrollBar stays in the NoIndicator
    // visual state until the pointer enters the region, so with a fixed footer bar the cut last row
    // reads as a layout bug rather than as scrollable content. MoreBelowButton is an explicit,
    // focusable, screen-reader-visible affordance driven by these members: shown only while the
    // scroller genuinely has unseen content below, and invoking it pages down.
    private void ContentScroller_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e) =>
        UpdateScrollAffordance();

    private void ContentScroller_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateScrollAffordance();

    private void MoreBelow_Click(object sender, RoutedEventArgs e)
    {
        var viewport = ContentScroller.ViewportHeight;
        var advance = viewport > 0 ? viewport * 0.85 : 240;
        var target = Math.Min(ContentScroller.ScrollableHeight, ContentScroller.VerticalOffset + advance);
        ContentScroller.ChangeView(null, target, null);
    }

    private void UpdateScrollAffordance()
    {
        // One DIP of slack: both figures are doubles and a fully scrolled viewer can land a
        // fraction short of the end, which would otherwise leave the cue permanently visible.
        var hasMoreBelow = ContentScroller.ScrollableHeight > 1 &&
                           ContentScroller.VerticalOffset < ContentScroller.ScrollableHeight - 1;
        var visibility = hasMoreBelow ? Visibility.Visible : Visibility.Collapsed;
        if (MoreBelowButton.Visibility == visibility)
        {
            return;
        }

        // Never collapse the control that currently holds keyboard focus: hand focus to the footer
        // action the user would have reached next instead of stranding it on a hidden element.
        if (!hasMoreBelow && MoreBelowButton.FocusState != FocusState.Unfocused)
        {
            var next = NextButton.Visibility == Visibility.Visible ? NextButton : FinishButton;
            next.Focus(FocusState.Programmatic);
        }

        MoreBelowButton.Visibility = visibility;
    }

    private void GrantPermission_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: OnboardingPermissionItem item })
        {
            ViewModel.OpenPermissionSettingsCommand.Execute(item);
        }
    }

    private void PrepareModel_Click(object sender, RoutedEventArgs e) =>
        ExecuteModelCommand(sender, ViewModel.PrepareModelCommand);

    private void VerifyModel_Click(object sender, RoutedEventArgs e) =>
        ExecuteModelCommand(sender, ViewModel.VerifyModelCommand);

    private void RetryModel_Click(object sender, RoutedEventArgs e) =>
        ExecuteModelCommand(sender, ViewModel.RetryModelCommand);

    private void CancelModel_Click(object sender, RoutedEventArgs e) =>
        ExecuteModelCommand(sender, ViewModel.CancelModelCommand);

    private static void ExecuteModelCommand(object sender, IRelayCommand command)
    {
        if (sender is FrameworkElement { DataContext: OnboardingModelRoleItem item } && command.CanExecute(item))
        {
            command.Execute(item);
        }
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_resizingForDpi) return;

        var dpi = GetDpiForWindow(_hwnd);
        var scale = Math.Max(1d, dpi / 96d);
        var dpiChanged = dpi != _lastDpi;
        if (args.DidSizeChange && !dpiChanged)
        {
            _effectiveWidthDip = Math.Max(MinimumWidthDip, sender.Size.Width / scale);
            _effectiveHeightDip = Math.Max(MinimumHeightDip, sender.Size.Height / scale);
            if (sender.Size.Width < _effectiveWidthDip * scale ||
                sender.Size.Height < _effectiveHeightDip * scale)
            {
                ResizeForDpi(dpi, forceDefaultSize: false);
            }
        }

        if (dpiChanged)
        {
            _lastDpi = dpi;
            ResizeForDpi(dpi, forceDefaultSize: false);
        }
    }

    /// <summary>
    /// Applies the current effective size at the given DPI, clamped to the monitor's work area.
    /// </summary>
    /// <remarks>
    /// Same defect class as P1-03, which <c>MainWindow.ResizeForDpi</c> (MainWindow.xaml.cs:103-181)
    /// already fixed: this window only called <see cref="AppWindow.Resize"/>, so a fresh profile
    /// opened setup at 1025x875 px from 224,224 on a 1020 px work area — 79 px of the footer, and
    /// therefore Next/Finish, off the bottom of the screen. The clamp and the centred default-size
    /// placement are copied from that implementation rather than re-derived.
    /// </remarks>
    private void ResizeForDpi(uint dpi, bool forceDefaultSize)
    {
        var scale = Math.Max(1d, dpi / 96d);
        if (forceDefaultSize)
        {
            _effectiveWidthDip = DefaultWidthDip;
            _effectiveHeightDip = DefaultHeightDip;
        }

        var width = Math.Max(MinimumWidthDip, _effectiveWidthDip);
        var height = Math.Max(MinimumHeightDip, _effectiveHeightDip);
        var widthPixels = (int)Math.Round(width * scale);
        var heightPixels = (int)Math.Round(height * scale);

        var workArea = TryGetWorkArea();
        if (workArea is { } area && area.Width > 0 && area.Height > 0)
        {
            widthPixels = Math.Min(widthPixels, area.Width);
            heightPixels = Math.Min(heightPixels, area.Height);
            _effectiveWidthDip = Math.Max(MinimumWidthDip, widthPixels / scale);
            _effectiveHeightDip = Math.Max(MinimumHeightDip, heightPixels / scale);
        }

        _resizingForDpi = true;
        try
        {
            if (workArea is { } bounds && bounds.Width > 0 && bounds.Height > 0)
            {
                var maxLeft = Math.Max(bounds.X, bounds.X + bounds.Width - widthPixels);
                var maxTop = Math.Max(bounds.Y, bounds.Y + bounds.Height - heightPixels);
                var left = forceDefaultSize
                    ? bounds.X + Math.Max(0, (bounds.Width - widthPixels) / 2)
                    : Math.Clamp(AppWindow.Position.X, bounds.X, maxLeft);
                var top = forceDefaultSize
                    ? bounds.Y + Math.Max(0, (bounds.Height - heightPixels) / 2)
                    : Math.Clamp(AppWindow.Position.Y, bounds.Y, maxTop);
                AppWindow.MoveAndResize(new RectInt32(left, top, widthPixels, heightPixels));
            }
            else
            {
                AppWindow.Resize(new SizeInt32(widthPixels, heightPixels));
            }
        }
        finally
        {
            _resizingForDpi = false;
        }
    }

    /// <summary>
    /// Work area (screen minus taskbar) of the display the window is on, in physical pixels. Returns
    /// null when no display resolves so sizing falls back to the previous behaviour rather than failing.
    /// </summary>
    private RectInt32? TryGetWorkArea()
    {
        try
        {
            return DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest)?.WorkArea;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
