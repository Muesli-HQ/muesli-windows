using CommunityToolkit.Mvvm.ComponentModel;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.ViewModels;

/// <summary>
/// Presentation state for the Shortcuts page. Every edit changes its own field of the latest saved
/// settings, and the controls show the result, so a change that worked says nothing more. The status
/// bar is for what the controls cannot show: a refusal, a shortcut that is not listening, or a side
/// effect the user did not ask for.
/// </summary>
/// <param name="settingsContext">Settings persistence.</param>
/// <param name="reapplyHotkey">
/// Re-registers the live push-to-talk hook from the saved settings and returns null on success or
/// the host's failure text. Saving alone does not change the running hook: the WH_KEYBOARD_LL hook
/// is installed once from <c>App.OnLaunched</c> (App.xaml.cs:197) and
/// <c>WinUiDictationContext.RegisterHotkey</c> (Services/WinUiDictationContext.cs:52-84) is not
/// called again, so without this the page would report a new gesture while the old one stayed live
/// until restart - and the old gesture, still hooked, was swallowed before it could be captured.
/// </param>
/// <param name="reapplyMeetingHotkey">
/// Re-installs (or removes) the meeting shortcut's hook from the saved settings; null on success or
/// when it is off, otherwise why it is not listening.
/// </param>
public partial class ShortcutsPageViewModel(
    WinUiSettingsContext settingsContext,
    Func<string?>? reapplyHotkey = null,
    Func<string?>? reapplyMeetingHotkey = null) : ObservableObject
{
    private const string Push = "push";
    private const string Meeting = "meeting";

    private MuesliSettings _settings = new();
    private bool _loaded;
    private string _captureTarget = Push;

    /// <summary>The shortcut an open message says is not listening; only getting it working closes that.</summary>
    private string? _notListening;
    private bool _meetingRegistrationFailed;

    [ObservableProperty] public partial string Hotkey { get; private set; } = "F8";
    [ObservableProperty] public partial IReadOnlyList<string> HotkeyParts { get; private set; } = ["F8"];
    [ObservableProperty] public partial string CapturePrompt { get; private set; } = "Change…";
    [NotifyPropertyChangedFor(nameof(IsCapturingPush), nameof(IsCapturingMeeting))]
    [ObservableProperty] public partial bool IsCapturing { get; private set; }
    [ObservableProperty] public partial bool MeetingHotkeyEnabled { get; private set; }
    [ObservableProperty] public partial string MeetingHotkey { get; private set; } = MeetingRecordingShortcut.DefaultGesture;
    [ObservableProperty] public partial IReadOnlyList<string> MeetingHotkeyParts { get; private set; } = ["Ctrl", "Shift", "R"];
    [ObservableProperty] public partial string MeetingCapturePrompt { get; private set; } = "Change…";

    /// <summary>Which shortcut a key press is being recorded for: the keycap that shows the wash.</summary>
    public bool IsCapturingPush => IsCapturing && _captureTarget == Push;
    public bool IsCapturingMeeting => IsCapturing && _captureTarget == Meeting;
    [ObservableProperty] public partial string StatusMessage { get; private set; } = "";
    [ObservableProperty] public partial bool IsStatusOpen { get; set; }
    [ObservableProperty] public partial bool IsStatusError { get; private set; }
    [NotifyPropertyChangedFor(nameof(ComputerUseShortcutState))]
    [ObservableProperty] public partial bool ComputerUseEnabled { get; private set; }
    [NotifyPropertyChangedFor(nameof(ComputerUseShortcutState))]
    [ObservableProperty] public partial bool ComputerUseConfigured { get; private set; }
    [NotifyPropertyChangedFor(nameof(ComputerUseShortcutState))]
    [ObservableProperty] public partial string ComputerUseConfigurationReason { get; private set; } = "";

    /// <summary>The saved activation delay. The page shows it and reports edits to <see cref="SetHoldThreshold"/>.</summary>
    [ObservableProperty] public partial int HoldThresholdMs { get; private set; } = HotkeyTriggerTiming.DefaultThresholdMilliseconds;
    [NotifyPropertyChangedFor(nameof(PushToTalkDescription))]
    [ObservableProperty] public partial bool HandsFreeEnabled { get; private set; }

    /// <summary>macOS "Recording mode": Press to toggle is on and the shortcut allows it.</summary>
    [NotifyPropertyChangedFor(nameof(PushToTalkDescription), nameof(IsHoldToTalk))]
    [ObservableProperty] public partial bool IsPressToToggle { get; private set; }

    public bool IsHoldToTalk => !IsPressToToggle;

    /// <summary>macOS "Push to talk dictation": the shortcut is listened for.</summary>
    [NotifyPropertyChangedFor(nameof(CanEditDictationShortcut), nameof(CanEditHoldThreshold), nameof(CanChangeDictationShortcut))]
    [ObservableProperty] public partial bool PushToTalkEnabled { get; private set; } = true;

    /// <summary>As on macOS, a switched-off shortcut's controls are dimmed until it is on again.</summary>
    public bool CanEditDictationShortcut => PushToTalkEnabled && !IsCapturing;

    /// <summary>The change button also cancels its own capture, so only a meeting capture disables it.</summary>
    public bool CanChangeDictationShortcut => PushToTalkEnabled && !IsCapturingMeeting;

    public bool CanEditHoldThreshold => PushToTalkEnabled && !IsCapturing;

    /// <summary>macOS "Reset to Defaults" is only offered when something differs from the defaults.</summary>
    [ObservableProperty] public partial bool CanResetToDefaults { get; private set; }

    public void Load()
    {
        _loaded = true;
        Show(settingsContext.Load());
    }

    /// <summary>
    /// Shows a change saved elsewhere (Settings, Chat, setup) while this page is open. Values that did
    /// not change raise nothing, so a half-typed delay stays, and a shortcut being recorded carries on.
    /// </summary>
    public void Refresh()
    {
        if (_loaded) Show(settingsContext.Load());
    }

    private void Show(MuesliSettings settings)
    {
        _settings = settings;
        ApplyHotkey(settings.Hotkey);
        ApplyMeetingHotkey(settings.MeetingRecordingHotkey);
        MeetingHotkeyEnabled = settings.MeetingRecordingHotkeyEnabled;
        ComputerUseEnabled = settings.ComputerUseEnabled;
        HandsFreeEnabled = settings.EnableDoubleTapDictation;
        IsPressToToggle = DictationRecordingModes.IsToggleActive(settings);
        HoldThresholdMs = settings.HotkeyTriggerThresholdMs;
        PushToTalkEnabled = settings.EnablePushToTalk;
        RefreshCanReset();
        ComputerUseConfigured = ComputerUseConfiguration.TryValidate(settings, settings.ResolvedOpenAIApiKey, out var reason);
        ComputerUseConfigurationReason = ComputerUseConfigured ? "" : reason;
        OnPropertyChanged(nameof(ComputerUseNeedsConfiguration));
    }

    /// <summary>
    /// Saves one edit and shows what is now in effect. A failure says why; the page puts its control
    /// back to the value shown here.
    /// </summary>
    private bool TrySave(Func<MuesliSettings, MuesliSettings> change)
    {
        try
        {
            Show(settingsContext.Update(change));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowStatus($"That change could not be saved: {exception.Message}", isError: true);
            return false;
        }

        CloseStatus();
        return true;
    }

    /// <summary>
    /// Turns the dictation shortcut on or off. The dictation context listens for settings changes,
    /// so its keys reach other apps straight away when it is off; dictation still starts from the
    /// dashboard and the tray.
    /// </summary>
    public void SetPushToTalkEnabled(bool enabled)
    {
        if (enabled != PushToTalkEnabled) TrySave(settings => settings with { EnablePushToTalk = enabled });
    }

    /// <summary>
    /// macOS resetShortcutDefaults for the shortcuts Windows has: the dictation shortcut, Hold to
    /// talk and the activation delay. Push to talk and hands-free keep their switches, as on macOS.
    /// </summary>
    public void ResetToDefaults()
    {
        var defaults = new MuesliSettings();
        if (!TrySave(settings => settings with
            {
                Hotkey = defaults.Hotkey,
                DictationRecordingMode = defaults.DictationRecordingMode,
                HotkeyTriggerThresholdMs = defaults.HotkeyTriggerThresholdMs
            })) return;
        ReportListening(Push, reapplyHotkey?.Invoke(), $"Shortcuts reset, but {Hotkey} is not listening yet: ");
    }

    private void RefreshCanReset()
    {
        var defaults = new MuesliSettings();
        CanResetToDefaults = !IsCapturing && (
            !string.Equals(_settings.Hotkey, defaults.Hotkey, StringComparison.OrdinalIgnoreCase) ||
            DictationRecordingModes.Normalize(_settings.DictationRecordingMode) != defaults.DictationRecordingMode ||
            _settings.HotkeyTriggerThresholdMs != defaults.HotkeyTriggerThresholdMs);
    }

    partial void OnIsCapturingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEditDictationShortcut));
        OnPropertyChanged(nameof(CanEditHoldThreshold));
        OnPropertyChanged(nameof(CanChangeDictationShortcut));
        RefreshCanReset();
    }

    public string PushToTalkDescription => IsPressToToggle
        ? "Press to start recording, press again to transcribe"
        : HandsFreeEnabled
            ? "Hold to record, release to transcribe, or double-tap to lock hands-free"
            : "Hold to record, release to transcribe";

    /// <summary>
    /// Saves the recording mode. As on macOS, Press to toggle is refused until the shortcut is a
    /// modifier + key; the dictation context reads the mode on every press, so no re-registration.
    /// </summary>
    public void SetRecordingMode(bool pressToToggle)
    {
        if (pressToToggle == IsPressToToggle) return;
        if (pressToToggle && !DictationRecordingModes.IsCombination(settingsContext.Load().Hotkey))
        {
            ShowStatus(DictationRecordingModes.ToggleNeedsCombination, isError: true);
            return;
        }

        var mode = pressToToggle ? DictationRecordingModes.PressToToggle : DictationRecordingModes.HoldToTalk;
        TrySave(settings => settings with { DictationRecordingMode = mode });
    }

    public string CaptureCancelHint => "Escape cancels capture";

    /// <summary>
    /// Ctrl+Shift+F8 is genuinely registered for the whole session by
    /// <c>WinUiComputerUseContext.RegisterVoiceShortcut</c>, so this row describes a working
    /// shortcut with a precondition. When the required configuration is incomplete the row says so
    /// with the exact validation reason and offers a route to Settings.
    /// </summary>
    public string ComputerUseShortcutState
    {
        get
        {
            if (!ComputerUseConfigured)
            {
                return string.IsNullOrWhiteSpace(ComputerUseConfigurationReason)
                    ? "Not configured. Computer Use needs an OpenAI planner, an allowed app, and privacy observation off."
                    : ComputerUseConfigurationReason;
            }

            return ComputerUseEnabled
                ? "Focus an allowed app, then press to start and again to finish a command."
                : "Turn it on to use the shortcut.";
        }
    }

    public bool ComputerUseNeedsConfiguration => !ComputerUseConfigured;

    /// <summary>macOS "Toggle meeting recording on/off", with what the shortcut is doing now.</summary>
    public string MeetingHotkeyDescription => MeetingHotkeyEnabled && _meetingRegistrationFailed
        ? $"{MeetingHotkey} is saved, but Windows is not listening for it."
        : MeetingHotkeyEnabled
        ? $"Press {MeetingHotkey} anywhere to start a meeting, and again to stop it."
        : "Toggle meeting recording on/off";

    partial void OnMeetingHotkeyEnabledChanged(bool value) => OnPropertyChanged(nameof(MeetingHotkeyDescription));
    partial void OnMeetingHotkeyChanged(string value) => OnPropertyChanged(nameof(MeetingHotkeyDescription));

    /// <summary>
    /// Turns the meeting shortcut on or off. Turning it on is refused when the saved keys clash
    /// with dictation; a shortcut Windows will not install is turned back off with the reason.
    /// </summary>
    public void SetMeetingHotkeyEnabled(bool enabled)
    {
        Refresh();
        if (enabled == MeetingHotkeyEnabled) return;
        if (enabled && MeetingRecordingShortcut.Problem(_settings.MeetingRecordingHotkey, _settings.Hotkey) is { } problem)
        {
            ShowStatus(problem, isError: true);
            return;
        }

        if (!TrySave(settings => settings with { MeetingRecordingHotkeyEnabled = enabled })) return;
        var failure = reapplyMeetingHotkey?.Invoke();
        if (enabled && failure is not null)
        {
            if (!TrySave(settings => settings with { MeetingRecordingHotkeyEnabled = false }))
            {
                ReportListening(Meeting, $"{failure} {StatusMessage}");
                return;
            }
            reapplyMeetingHotkey?.Invoke();
            ReportListening(Meeting, null);
            ShowStatus($"The meeting shortcut could not be turned on: {failure}", isError: true);
            return;
        }
        ReportListening(Meeting, null);
    }

    /// <summary>
    /// Enables or disables Computer Use from the Shortcuts page, using the same validation as
    /// Settings. An incomplete configuration keeps it off and reports the reason instead.
    /// </summary>
    public void SetComputerUseEnabled(bool enabled)
    {
        Refresh();
        if (enabled == ComputerUseEnabled) return;
        if (enabled && !ComputerUseConfigured)
        {
            ShowStatus(ComputerUseConfigurationReason, isError: true);
            return;
        }

        TrySave(settings => settings with { ComputerUseEnabled = enabled });
    }

    /// <summary>
    /// Enables double-tap (hands-free) dictation. The dictation context reads
    /// <c>EnableDoubleTapDictation</c> from settings on every key event, so saving is enough to
    /// change the live gesture without re-registering the hook.
    /// </summary>
    public void SetHandsFreeEnabled(bool enabled)
    {
        if (enabled != HandsFreeEnabled) TrySave(settings => settings with { EnableDoubleTapDictation = enabled });
    }

    /// <summary>
    /// Saves the activation delay the user entered. The page passes the number field's own new value:
    /// WinUI raises ValueChanged before a two-way binding updates its source, so reading the delay
    /// back from this view model saved the previous one. A cleared field keeps the saved delay, and
    /// filling the field from settings is not an edit.
    /// </summary>
    public void SetHoldThreshold(double entered)
    {
        if (!_loaded || HotkeyTriggerTiming.FromInput(entered) is not { } threshold || threshold == HoldThresholdMs) return;
        TrySave(settings => settings with { HotkeyTriggerThresholdMs = threshold });
    }

    public void BeginCapture(string target = Push)
    {
        _captureTarget = target;
        IsCapturing = true;
        if (target == Meeting) MeetingCapturePrompt = "Press shortcut…";
        else CapturePrompt = "Press shortcut…";
        CloseStatus();
    }

    public void CancelCapture()
    {
        IsCapturing = false;
        CapturePrompt = "Change…";
        MeetingCapturePrompt = "Change…";
    }

    /// <summary>The key the page is recording is for the meeting shortcut.</summary>
    public bool IsMeetingCaptureTarget => _captureTarget == Meeting;

    /// <summary>On layouts with AltGr, Right Alt types characters, so holding it to dictate takes that away.</summary>
    public const string AltGrNote =
        " On keyboard layouts with AltGr, Right Alt also types special characters; pick another key if you use them.";

    public void ApplyCapturedGesture(string gesture)
    {
        try
        {
            if (_captureTarget == Meeting)
            {
                ApplyMeetingGesture(gesture);
                return;
            }
            if (_captureTarget != Push)
            {
                throw new InvalidOperationException("Only the dictation and meeting shortcuts can be customized.");
            }

            var current = settingsContext.Load();
            var parsed = HotkeyGestureParser.Parse(gesture);
            if (MeetingRecordingShortcut.TakesMeetingShortcut(parsed.DisplayName, current))
            {
                throw new InvalidOperationException($"{parsed.DisplayName} is the meeting shortcut. Choose a different dictation shortcut.");
            }
            if (HotkeyGestureParser.IsEscape(parsed.VirtualKey))
            {
                throw new InvalidOperationException("Escape is reserved for cancelling an active dictation.");
            }
            if (!HotkeyConflictProbe.IsAdvisoryRegistrationAvailable(parsed.DisplayName))
            {
                throw new InvalidOperationException("Windows reports that this shortcut is already registered by another app.");
            }

            // Press to toggle needs a modifier + key; a single key goes back to Hold to talk so
            // releasing it still ends a recording.
            var leavesToggle = DictationRecordingModes.Normalize(current.DictationRecordingMode) == DictationRecordingModes.PressToToggle &&
                               !DictationRecordingModes.IsCombination(parsed.DisplayName);
            if (!TrySave(settings => settings with
                {
                    Hotkey = parsed.DisplayName,
                    DictationRecordingMode = leavesToggle ? DictationRecordingModes.HoldToTalk : settings.DictationRecordingMode
                })) return;
            var failure = reapplyHotkey?.Invoke();
            ReportListening(Push, failure);
            // The keycap shows the new shortcut; only what it does not show is worth a message.
            var note = (leavesToggle ? " Press to toggle needs a modifier + key, so dictation is back to Hold to talk." : "") +
                       (HotkeyGestureParser.IsRightAlt(parsed) ? AltGrNote : "");
            if (failure is null && note.Length > 0) ShowStatus($"Dictation shortcut changed to {Hotkey}.{note}");
        }
        catch (Exception exception)
        {
            ShowStatus(exception.Message, isError: true);
        }
        finally
        {
            CancelCapture();
        }
    }

    /// <summary>
    /// Saves a recorded meeting shortcut. It must be a modifier + key that dictation does not use;
    /// when the shortcut is on, the live hook moves to the new keys at once.
    /// </summary>
    private void ApplyMeetingGesture(string gesture)
    {
        if (MeetingRecordingShortcut.Problem(gesture, settingsContext.Load().Hotkey) is { } problem)
            throw new InvalidOperationException(problem);
        var parsed = HotkeyGestureParser.Parse(gesture);
        if (!HotkeyConflictProbe.IsAdvisoryRegistrationAvailable(parsed.DisplayName))
            throw new InvalidOperationException("Windows reports that this shortcut is already registered by another app.");

        if (!TrySave(settings => settings with { MeetingRecordingHotkey = parsed.DisplayName })) return;
        ReportListening(Meeting, MeetingHotkeyEnabled ? reapplyMeetingHotkey?.Invoke() : null);
    }

    private void ApplyMeetingHotkey(string value)
    {
        try
        {
            value = HotkeyGestureParser.Parse(value).DisplayName;
        }
        catch (InvalidOperationException)
        {
            // Shown as saved, so the user can see what to replace.
        }

        if (value == MeetingHotkey) return;
        MeetingHotkey = value;
        MeetingHotkeyParts = SplitHotkey(value);
    }

    private void ApplyHotkey(string value)
    {
        var name = HotkeyGestureParser.Parse(value).DisplayName;
        if (name == Hotkey) return;
        Hotkey = name;
        HotkeyParts = SplitHotkey(name);
    }

    private static IReadOnlyList<string> SplitHotkey(string displayName)
    {
        var parts = displayName.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? [displayName] : parts;
    }

    /// <summary>Reports a saved shortcut Windows is not delivering, or closes that report once it is.</summary>
    private void ReportListening(string shortcut, string? failure, string? lead = null)
    {
        if (shortcut == Meeting)
        {
            _meetingRegistrationFailed = failure is not null;
            OnPropertyChanged(nameof(MeetingHotkeyDescription));
        }
        if (failure is null)
        {
            if (_notListening == shortcut) _notListening = null;
            CloseStatus();
            return;
        }

        ShowStatus((lead ?? $"{(shortcut == Meeting ? MeetingHotkey : Hotkey)} was saved, but it is not listening yet: ") + failure, isError: true);
        _notListening = shortcut;
    }

    /// <summary>Closes an outdated message, except that a shortcut is still not listening.</summary>
    private void CloseStatus()
    {
        if (_notListening is null) IsStatusOpen = false;
    }

    private void ShowStatus(string message, bool isError = false)
    {
        _notListening = null;
        IsStatusError = isError;
        StatusMessage = message;
        IsStatusOpen = true;
    }
}
