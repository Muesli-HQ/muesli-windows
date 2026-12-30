using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Muesli.Windows.WinUI.Services;
using Muesli.Windows.WinUI.ViewModels;
using Windows.System;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class ShortcutsPage : Page
{
    private bool _ready;
    private readonly HotkeyRecorder _recorder = new();

    public ShortcutsPageViewModel ViewModel { get; } = new(App.Settings, ReapplyDictationHotkey, () => App.MeetingHotkey.Register());

    /// <summary>
    /// Re-installs the global push-to-talk hook from the saved gesture. Returns null when the hook
    /// is live, otherwise the host's own explanation so the page never claims a shortcut works when
    /// Windows refused it.
    /// </summary>
    private static string? ReapplyDictationHotkey()
    {
        App.Dictation.RegisterHotkey();
        return App.Dictation.IsHotkeyRegistered ? null : App.Dictation.Status;
    }

    public ShortcutsPage()
    {
        InitializeComponent();
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(ViewModel.IsStatusError) or nameof(ViewModel.IsStatusOpen) or nameof(ViewModel.StatusMessage))
            {
                StatusBar.Severity = ViewModel.IsStatusError ? InfoBarSeverity.Error : InfoBarSeverity.Informational;
                // The bar sits above the cards; bring it back when the page is scrolled past it.
                if (ViewModel.IsStatusOpen) DispatcherQueue.TryEnqueue(() => StatusBar.StartBringIntoView());
            }

            if (args.PropertyName is nameof(ViewModel.IsCapturing) or null)
            {
                // Pressing the current shortcut must record it, not start a dictation or a meeting.
                App.Dictation.PauseHotkey(ViewModel.IsCapturing);
                App.MeetingHotkey.Paused = ViewModel.IsCapturing;
            }
        };
        // Leaving the page mid-capture must give the shortcut back.
        Unloaded += (_, _) =>
        {
            App.Settings.Changed -= OnSettingsChanged;
            if (ViewModel.IsCapturing) ViewModel.CancelCapture();
        };
        Loaded += (_, _) =>
        {
            ViewModel.Load();
            ApplyResponsiveLayout(ActualWidth);
            _ready = true;
            App.Settings.Changed -= OnSettingsChanged;
            App.Settings.Changed += OnSettingsChanged;
        };
        SizeChanged += (_, args) => ApplyResponsiveLayout(args.NewSize.Width);
    }

    /// <summary>Shows a setting changed elsewhere, such as in Chat, while this page is open.</summary>
    private void OnSettingsChanged(object? sender, Muesli.Windows.Services.MuesliSettings settings)
    {
        if (DispatcherQueue.HasThreadAccess) ViewModel.Refresh();
        else DispatcherQueue.TryEnqueue(ViewModel.Refresh);
    }

    public static Visibility BoolToVisibility(bool value) =>
        value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility InvertBoolToVisibility(bool value) =>
        value ? Visibility.Collapsed : Visibility.Visible;

    public static bool Not(bool value) => !value;

    /// <summary>The recording-mode picker's index: 0 Hold to talk, 1 Press to toggle.</summary>
    public static int ModeIndex(bool pressToToggle) => pressToToggle ? 1 : 0;

    /// <summary>macOS hotkeyBadge prints the whole chord in one badge: "Ctrl + Shift + F8".</summary>
    public static string Keys(IReadOnlyList<string> parts) => string.Join(" + ", parts);

    private void ChangeShortcut_Click(object sender, RoutedEventArgs e)
    {
        _recorder.Reset();
        ViewModel.BeginCapture();
        Focus(FocusState.Programmatic);
    }

    // Each handler ends by showing the value in effect, so a control never keeps one that was refused
    // or could not be saved. Showing it raises the event again with nothing left to change.

    /// <summary>Persists double-tap (hands-free) enablement from this page once the user toggles it.</summary>
    private void HandsFree_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        ViewModel.SetHandsFreeEnabled(HandsFreeToggle.IsOn);
        HandsFreeToggle.IsOn = ViewModel.HandsFreeEnabled;
    }

    /// <summary>Turns the dictation shortcut on or off.</summary>
    private void PushToTalk_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        ViewModel.SetPushToTalkEnabled(PushToTalkToggle.IsOn);
        PushToTalkToggle.IsOn = ViewModel.PushToTalkEnabled;
    }

    /// <summary>Puts the dictation shortcut, its mode and its delay back to the defaults.</summary>
    private void ResetShortcuts_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ResetToDefaults();
        RecordingModePicker.SelectedIndex = ViewModel.IsPressToToggle ? 1 : 0;
    }

    /// <summary>Saves "Hold to talk" or "Press to toggle"; a refused toggle snaps the picker back.</summary>
    private void RecordingMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || RecordingModePicker.SelectedIndex < 0) return;
        ViewModel.SetRecordingMode(RecordingModePicker.SelectedIndex == 1);
        RecordingModePicker.SelectedIndex = ViewModel.IsPressToToggle ? 1 : 0;
    }

    /// <summary>Persists Computer Use enablement from this page once the user toggles it.</summary>
    private void ComputerUse_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        ViewModel.SetComputerUseEnabled(ComputerUseToggle.IsOn);
        ComputerUseToggle.IsOn = ViewModel.ComputerUseEnabled;
    }

    /// <summary>Routes to the Settings Computer Use section when the feature is not yet configured.</summary>
    private void ComputerUseConfigure_Click(object sender, RoutedEventArgs e)
    {
        (App.Window as MainWindow)?.ShellPage?.SyncRailSelection("settings");
        Frame?.Navigate(typeof(SettingsPage), "computer-use");
    }

    private void ChangeMeetingShortcut_Click(object sender, RoutedEventArgs e)
    {
        _recorder.Reset();
        ViewModel.BeginCapture("meeting");
        Focus(FocusState.Programmatic);
    }

    /// <summary>Turns the meeting shortcut on or off; a refused switch snaps back.</summary>
    private void MeetingShortcut_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_ready || MeetingShortcutToggle.IsOn == ViewModel.MeetingHotkeyEnabled) return;
        ViewModel.SetMeetingHotkeyEnabled(MeetingShortcutToggle.IsOn);
        MeetingShortcutToggle.IsOn = ViewModel.MeetingHotkeyEnabled;
    }

    private Button CaptureButton => ViewModel.IsMeetingCaptureTarget ? ChangeMeetingShortcutButton : ChangePushToTalkButton;

    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        if (!ViewModel.IsCapturing)
        {
            base.OnKeyDown(e);
            return;
        }

        e.Handled = true;
        if (e.Key == VirtualKey.Escape)
        {
            var button = CaptureButton;
            ViewModel.CancelCapture();
            button.Focus(FocusState.Programmatic);
            return;
        }
        Apply(_recorder.KeyDown(e));
    }

    protected override void OnKeyUp(KeyRoutedEventArgs e)
    {
        if (!ViewModel.IsCapturing)
        {
            base.OnKeyUp(e);
            return;
        }

        e.Handled = true;
        Apply(_recorder.KeyUp(e));
    }

    private void Apply(string? gesture)
    {
        if (gesture is null) return;
        var button = CaptureButton;
        ViewModel.ApplyCapturedGesture(gesture);
        button.Focus(FocusState.Programmatic);
    }

    private void HoldThreshold_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        ViewModel.SetHoldThreshold(args.NewValue);
        sender.Value = ViewModel.HoldThresholdMs;
    }

    private void ApplyResponsiveLayout(double width) =>
        ContentRoot.Padding = MuesliPageMetrics.ContentPadding(width);
}
