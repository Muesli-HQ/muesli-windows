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

    public ShortcutsPageViewModel ViewModel { get; } = new(App.Settings, ReapplyDictationHotkey, () => App.MeetingHotkey.Register(),
        App.ComputerUse.RegisterVoiceShortcut, App.Quill.RegisterShortcut);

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
            if (args.PropertyName is nameof(ViewModel.IsCapturing) or null)
            {
                // Pressing the current shortcut must record it, not act on it.
                App.Dictation.PauseHotkey(ViewModel.IsCapturing);
                IsTabStop = ViewModel.IsCapturing;
                App.MeetingHotkey.Paused = ViewModel.IsCapturing;
                App.ComputerUse.ShortcutPaused = ViewModel.IsCapturing;
                App.Quill.ShortcutPaused = ViewModel.IsCapturing;
            }
        };
        // Leaving the page mid-capture must give the shortcut back.
        Unloaded += (_, _) =>
        {
            App.Window.Activated -= OnWindowActivated;
            App.Window.VisibilityChanged -= OnWindowVisibilityChanged;
            EndCapture();
        };
        Loaded += (_, _) =>
        {
            App.Window.Activated += OnWindowActivated;
            App.Window.VisibilityChanged += OnWindowVisibilityChanged;
            ViewModel.Load();
            ApplyResponsiveLayout(ActualWidth);
            _ready = true;
        };
        SizeChanged += (_, args) => ApplyResponsiveLayout(args.NewSize.Width);
        foreach (var message in new[] { DictationMessage, QuillMessage, MeetingMessage, HandsFreeMessage, ResetMessage })
            message.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => BringIntoView(message));
    }

    private void BringIntoView(ContentControl message)
    {
        if (!_ready || message.Visibility != Visibility.Visible) return;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => message.StartBringIntoView());
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated) EndCapture();
    }

    private void OnWindowVisibilityChanged(object sender, WindowVisibilityChangedEventArgs args)
    {
        if (!args.Visible) EndCapture();
    }

    private void EndCapture()
    {
        if (ViewModel.IsCapturing) ViewModel.CancelCapture();
    }

    public static Visibility BoolToVisibility(bool value) =>
        value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility InvertBoolToVisibility(bool value) =>
        value ? Visibility.Collapsed : Visibility.Visible;

    public static bool Not(bool value) => !value;

    public static bool CanChange(bool capturing, bool capturingThis) => !capturing || capturingThis;

    /// <summary>The recording-mode picker's index: 0 Hold to talk, 1 Press to toggle.</summary>
    public static int ModeIndex(bool pressToToggle) => pressToToggle ? 1 : 0;

    /// <summary>macOS hotkeyBadge prints the whole chord in one badge: "Ctrl + Shift + F8".</summary>
    public static string Keys(IReadOnlyList<string> parts) => string.Join(" + ", parts);

    public static string Keycap(IReadOnlyList<string> parts, bool capturing) => capturing ? "Press shortcut…" : Keys(parts);

    public static string CaptureButtonName(bool capturing, string change) => capturing ? "Cancel recording" : change;

    public static Visibility TextToVisibility(string text) => BoolToVisibility(text.Length > 0);

    private void QuillModels_Click(object sender, RoutedEventArgs e)
    {
        ModelsPage.OpenCleanupTabNext();
        (App.Window as MainWindow)?.ShellPage?.NavigateTo("models");
    }

    private async void QuillSignIn_Click(object sender, RoutedEventArgs e) => await ViewModel.SignInForQuillAsync();

    private void QuillSignOut_Click(object sender, RoutedEventArgs e) => ViewModel.SignOutOfChatGpt();

    private void ChangeShortcut_Click(object sender, RoutedEventArgs e) => BeginCapture("push");

    private void ChangeMeetingShortcut_Click(object sender, RoutedEventArgs e) => BeginCapture("meeting");

    private void ChangeComputerUseShortcut_Click(object sender, RoutedEventArgs e) => BeginCapture("computer-use");

    private void ChangeQuillShortcut_Click(object sender, RoutedEventArgs e) => BeginCapture("quill");

    private void BeginCapture(string target)
    {
        if (ViewModel.IsCapturing)
        {
            ViewModel.CancelCapture();
            return;
        }

        _recorder.Reset();
        ViewModel.BeginCapture(target);
        Focus(FocusState.Programmatic);
    }

    /// <summary>Persists double-tap (hands-free) enablement from this page once the user toggles it.</summary>
    private void HandsFree_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_ready || HandsFreeToggle.IsOn == ViewModel.HandsFreeEnabled) return;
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
        if (!ViewModel.IsCapturing) return;
        _recorder.Reset();
        DispatcherQueue.TryEnqueue(() => Focus(FocusState.Programmatic));
    }

    /// <summary>Persists Computer Use enablement from this page once the user toggles it.</summary>
    private void ComputerUse_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_ready || ComputerUseToggle.IsOn == ViewModel.ComputerUseEnabled) return;
        ViewModel.SetComputerUseEnabled(ComputerUseToggle.IsOn);
        ComputerUseToggle.IsOn = ViewModel.ComputerUseEnabled;
    }

    /// <summary>Routes to the Settings Computer Use section when the feature is not yet configured.</summary>
    private void ComputerUseConfigure_Click(object sender, RoutedEventArgs e)
    {
        (App.Window as MainWindow)?.ShellPage?.SyncRailSelection("settings");
        Frame?.Navigate(typeof(SettingsPage), "computer-use");
    }

    private void Quill_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_ready || QuillToggle.IsOn == ViewModel.QuillEnabled) return;
        ViewModel.SetQuillEnabled(QuillToggle.IsOn);
        QuillToggle.IsOn = ViewModel.QuillEnabled;
    }

    /// <summary>Turns the meeting shortcut on or off; a refused switch snaps back.</summary>
    private void MeetingShortcut_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_ready || MeetingShortcutToggle.IsOn == ViewModel.MeetingHotkeyEnabled) return;
        ViewModel.SetMeetingHotkeyEnabled(MeetingShortcutToggle.IsOn);
        MeetingShortcutToggle.IsOn = ViewModel.MeetingHotkeyEnabled;
    }

    private Button CaptureButton => ViewModel.CaptureTarget switch
    {
        "meeting" => ChangeMeetingShortcutButton,
        "computer-use" => ChangeComputerUseButton,
        "quill" => ChangeQuillButton,
        _ => ChangePushToTalkButton
    };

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
        if (ViewModel.IsCapturing)
        {
            _recorder.Reset();
            return;
        }

        RecordingModePicker.SelectedIndex = ViewModel.IsPressToToggle ? 1 : 0;
        button.Focus(FocusState.Programmatic);
    }

    private void HoldThreshold_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!IsLoaded) return;
        if (!double.IsNaN(args.NewValue)) ViewModel.ApplyHoldThreshold((int)args.NewValue);
        sender.Value = ViewModel.HoldThresholdMs;
    }

    private void ApplyResponsiveLayout(double width)
    {
        if (width <= 0) return;
        ContentRoot.Padding = MuesliPageMetrics.ContentPadding(width);
    }
}
