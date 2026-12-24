using CommunityToolkit.Mvvm.ComponentModel;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.ViewModels;

/// <summary>
/// Presentation state for the Shortcuts page.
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
/// <param name="reapplyComputerUseHotkey">Re-registers the Computer Use shortcut; null on success.</param>
/// <param name="reapplyQuillHotkey">Re-registers the Quill shortcut; null on success.</param>
public partial class ShortcutsPageViewModel(
    WinUiSettingsContext settingsContext,
    Func<string?>? reapplyHotkey = null,
    Func<string?>? reapplyMeetingHotkey = null,
    Func<string?>? reapplyComputerUseHotkey = null,
    Func<string?>? reapplyQuillHotkey = null) : ObservableObject
{
    private MuesliSettings _settings = new();
    private string _captureTarget = "push";

    [ObservableProperty] public partial string Hotkey { get; private set; } = "F8";
    [ObservableProperty] public partial IReadOnlyList<string> HotkeyParts { get; private set; } = ["F8"];
    [ObservableProperty] public partial string CapturePrompt { get; private set; } = "Change…";
    [NotifyPropertyChangedFor(nameof(IsCapturingPush), nameof(IsCapturingMeeting), nameof(IsCapturingComputerUse), nameof(IsCapturingQuill))]
    [ObservableProperty] public partial bool IsCapturing { get; private set; }
    [ObservableProperty] public partial bool MeetingHotkeyEnabled { get; private set; }
    [ObservableProperty] public partial string MeetingHotkey { get; private set; } = MeetingRecordingShortcut.DefaultGesture;
    [ObservableProperty] public partial IReadOnlyList<string> MeetingHotkeyParts { get; private set; } = ["Ctrl", "Shift", "R"];
    [ObservableProperty] public partial string MeetingCapturePrompt { get; private set; } = "Change…";

    /// <summary>Which shortcut a key press is being recorded for: the keycap that shows the wash.</summary>
    public bool IsCapturingPush => IsCapturing && _captureTarget == "push";
    public bool IsCapturingMeeting => IsCapturing && _captureTarget == "meeting";
    public bool IsCapturingComputerUse => IsCapturing && _captureTarget == "computer-use";
    public bool IsCapturingQuill => IsCapturing && _captureTarget == "quill";
    [ObservableProperty] public partial IReadOnlyList<string> ComputerUseHotkeyParts { get; private set; } = SplitHotkey(ComputerUseConfiguration.DefaultHotkey);
    [ObservableProperty] public partial string ComputerUseCapturePrompt { get; private set; } = "Change…";
    [ObservableProperty] public partial bool QuillEnabled { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<string> QuillHotkeyParts { get; private set; } = SplitHotkey(new MuesliSettings().QuillHotkey);
    [ObservableProperty] public partial string QuillCapturePrompt { get; private set; } = "Change…";
    [ObservableProperty] public partial string StatusMessage { get; private set; } = "";
    [ObservableProperty] public partial bool IsStatusOpen { get; set; }
    [ObservableProperty] public partial bool IsStatusError { get; private set; }
    [NotifyPropertyChangedFor(nameof(ComputerUseShortcutState))]
    [ObservableProperty] public partial bool ComputerUseEnabled { get; private set; }
    [NotifyPropertyChangedFor(nameof(ComputerUseShortcutState))]
    [ObservableProperty] public partial bool ComputerUseConfigured { get; private set; }
    [NotifyPropertyChangedFor(nameof(ComputerUseShortcutState))]
    [ObservableProperty] public partial string ComputerUseConfigurationReason { get; private set; } = "";
    [ObservableProperty] public partial int HoldThresholdMs { get; set; } = HotkeyTriggerTiming.DefaultThresholdMilliseconds;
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

    /// <summary>The change button also cancels its own capture, so only another shortcut's capture disables it.</summary>
    public bool CanChangeDictationShortcut => PushToTalkEnabled && (!IsCapturing || IsCapturingPush);

    public bool CanEditHoldThreshold => PushToTalkEnabled && !IsCapturing;

    /// <summary>macOS "Reset to Defaults" is only offered when something differs from the defaults.</summary>
    [ObservableProperty] public partial bool CanResetToDefaults { get; private set; }

    /// <summary>
    /// Turns the dictation shortcut on or off. The dictation context listens for settings changes,
    /// so its keys reach other apps straight away when it is off; dictation still starts from the
    /// dashboard and the tray.
    /// </summary>
    public void SetPushToTalkEnabled(bool enabled)
    {
        if (enabled == PushToTalkEnabled) return;
        _settings = settingsContext.Load() with { EnablePushToTalk = enabled };
        settingsContext.Save(_settings);
        PushToTalkEnabled = enabled;
        ShowStatus(enabled
            ? $"Dictation shortcut on. {DictationRecordingModes.StartVerb(IsPressToToggle)} {Hotkey} to dictate."
            : $"Dictation shortcut off. {Hotkey} works as usual in other apps; start dictation from the dashboard or the tray.");
    }

    /// <summary>
    /// macOS resetShortcutDefaults: every shortcut's keys, Hold to talk and the activation delay.
    /// Switches stay as they are, as on macOS.
    /// </summary>
    public void ResetToDefaults()
    {
        var defaults = new MuesliSettings();
        _settings = settingsContext.Load() with
        {
            Hotkey = defaults.Hotkey,
            DictationRecordingMode = defaults.DictationRecordingMode,
            HotkeyTriggerThresholdMs = defaults.HotkeyTriggerThresholdMs,
            MeetingRecordingHotkey = defaults.MeetingRecordingHotkey,
            ComputerUseHotkey = defaults.ComputerUseHotkey,
            QuillHotkey = defaults.QuillHotkey
        };
        settingsContext.Save(_settings);
        ApplyHotkey(_settings.Hotkey);
        ApplyMeetingHotkey(_settings.MeetingRecordingHotkey);
        ShowOtherHotkeys();
        IsPressToToggle = DictationRecordingModes.IsToggleActive(_settings);
        HoldThresholdMs = _settings.HotkeyTriggerThresholdMs;
        RefreshCanReset();
        var failures = new[] { reapplyHotkey?.Invoke(), reapplyMeetingHotkey?.Invoke(), reapplyComputerUseHotkey?.Invoke(), reapplyQuillHotkey?.Invoke() };
        var failure = failures.FirstOrDefault(item => item is not null);
        ShowStatus(failure is null
                ? $"Shortcuts reset. Hold {Hotkey} to dictate."
                : $"Shortcuts reset, but one is not listening yet: {failure}",
            isError: failure is not null);
    }

    private void RefreshCanReset()
    {
        var defaults = new MuesliSettings();
        CanResetToDefaults = !IsCapturing && (
            !string.Equals(_settings.Hotkey, defaults.Hotkey, StringComparison.OrdinalIgnoreCase) ||
            !SameKeys(_settings.MeetingRecordingHotkey, defaults.MeetingRecordingHotkey) ||
            !SameKeys(_settings.ComputerUseHotkey, defaults.ComputerUseHotkey) ||
            !SameKeys(_settings.QuillHotkey, defaults.QuillHotkey) ||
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
        if (pressToToggle && !DictationRecordingModes.IsCombination(_settings.Hotkey))
        {
            ShowStatus(DictationRecordingModes.ToggleNeedsCombination, isError: true);
            return;
        }

        var mode = pressToToggle ? DictationRecordingModes.PressToToggle : DictationRecordingModes.HoldToTalk;
        _settings = settingsContext.Load() with { DictationRecordingMode = mode };
        settingsContext.Save(_settings);
        IsPressToToggle = DictationRecordingModes.IsToggleActive(_settings);
        RefreshCanReset();
        ShowStatus(pressToToggle
            ? $"Press to toggle: press {Hotkey} to start dictating and again to stop."
            : $"Hold to talk: hold {Hotkey} to dictate.");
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
    public string MeetingHotkeyDescription => MeetingHotkeyEnabled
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
        _settings = settingsContext.Load();
        if (enabled == _settings.MeetingRecordingHotkeyEnabled)
        {
            MeetingHotkeyEnabled = enabled;
            return;
        }
        if (enabled && (MeetingRecordingShortcut.Problem(_settings.MeetingRecordingHotkey, _settings.Hotkey)
                ?? Clash("meeting", _settings.MeetingRecordingHotkey)) is { } problem)
        {
            MeetingHotkeyEnabled = false;
            ShowStatus(problem, isError: true);
            return;
        }

        _settings = _settings with { MeetingRecordingHotkeyEnabled = enabled };
        settingsContext.Save(_settings);
        var failure = reapplyMeetingHotkey?.Invoke();
        if (enabled && failure is not null)
        {
            _settings = _settings with { MeetingRecordingHotkeyEnabled = false };
            settingsContext.Save(_settings);
            reapplyMeetingHotkey?.Invoke();
            MeetingHotkeyEnabled = false;
            ShowStatus($"The meeting shortcut could not be turned on: {failure}", isError: true);
            return;
        }
        MeetingHotkeyEnabled = enabled;
        ShowStatus(enabled
            ? $"Meeting shortcut on. Press {MeetingHotkey} to start a meeting and again to stop it."
            : "Meeting shortcut off.");
    }

    public string QuillState => QuillUnavailable() is { } unavailable
        ? unavailable
        : !QuillEnabled ? "Turn it on to use the shortcut."
        : QuillBackendIndex == 0 ? "Hold, speak, release. Everything runs on this PC."
        : "Hold, speak, release. Your instruction is transcribed on this PC; ChatGPT writes the rewrite.";

    private string? QuillUnavailable() => WinUiQuillContext.Unavailable(_settings, App.ComputerUse.ChatGpt.IsSignedIn);

    /// <summary>macOS Quill writing model: 0 = on this PC (Qwen Basic), 1 = ChatGPT.</summary>
    [ObservableProperty] public partial int QuillBackendIndex { get; private set; }

    public void SetQuillBackend(int index)
    {
        var backend = index == 1 ? QuillBackends.ChatGpt : QuillBackends.Local;
        if (QuillBackends.Normalize(_settings.QuillBackend) == backend) return;
        _settings = _settings with { QuillBackend = backend };
        settingsContext.Save(_settings);
        QuillBackendIndex = index == 1 ? 1 : 0;
        OnPropertyChanged(nameof(QuillState));
        ShowStatus(QuillUnavailable() ?? (backend == QuillBackends.Local ? "Quill now writes on this PC." : "Quill now writes with ChatGPT."),
            isError: QuillUnavailable() is not null);
    }

    public void Load()
    {
        _settings = settingsContext.Load();
        ApplyHotkey(_settings.Hotkey);
        ApplyMeetingHotkey(_settings.MeetingRecordingHotkey);
        MeetingHotkeyEnabled = _settings.MeetingRecordingHotkeyEnabled;
        ShowOtherHotkeys();
        QuillEnabled = _settings.QuillEnabled;
        QuillBackendIndex = QuillBackends.Normalize(_settings.QuillBackend) == QuillBackends.ChatGpt ? 1 : 0;
        OnPropertyChanged(nameof(QuillState));
        ComputerUseEnabled = _settings.ComputerUseEnabled;
        HandsFreeEnabled = _settings.EnableDoubleTapDictation;
        IsPressToToggle = DictationRecordingModes.IsToggleActive(_settings);
        HoldThresholdMs = _settings.HotkeyTriggerThresholdMs;
        PushToTalkEnabled = _settings.EnablePushToTalk;
        RefreshCanReset();
        RefreshComputerUseConfiguration();
    }

    /// <summary>Re-reads the shared Computer Use configuration and the exact validation reason.</summary>
    public void RefreshComputerUseConfiguration()
    {
        _settings = settingsContext.Load();
        ComputerUseConfigured = ComputerUseConfiguration.TryValidate(
            _settings, App.ComputerUse.ChatGpt.IsSignedIn, out var reason);
        ComputerUseConfigurationReason = ComputerUseConfigured ? "" : reason;
        OnPropertyChanged(nameof(ComputerUseNeedsConfiguration));
        OnPropertyChanged(nameof(ComputerUseShortcutState));
    }

    /// <summary>
    /// Enables or disables Computer Use from the Shortcuts page, using the same validation as
    /// Settings. An incomplete configuration keeps it off and reports the reason instead.
    /// </summary>
    public void SetComputerUseEnabled(bool enabled)
    {
        RefreshComputerUseConfiguration();
        if (enabled && !ComputerUseConfigured)
        {
            ComputerUseEnabled = false;
            ShowStatus(ComputerUseConfigurationReason, isError: true);
            return;
        }

        _settings = _settings with { ComputerUseEnabled = enabled };
        settingsContext.Save(_settings);
        ComputerUseEnabled = enabled;
        OnPropertyChanged(nameof(ComputerUseShortcutState));
        ShowStatus(enabled
            ? "Computer Use shortcut enabled."
            : "Computer Use shortcut disabled.");
    }

    /// <summary>Turns Quill on or off. Like macOS, it stays off until its selected writing model is set up.</summary>
    public void SetQuillEnabled(bool enabled)
    {
        if (enabled && (QuillUnavailable() ?? Clash("quill", _settings.QuillHotkey)) is { } unavailable)
        {
            QuillEnabled = false;
            ShowStatus(unavailable, isError: true);
            return;
        }
        _settings = _settings with { QuillEnabled = enabled };
        settingsContext.Save(_settings);
        QuillEnabled = enabled;
        OnPropertyChanged(nameof(QuillState));
        var failure = reapplyQuillHotkey?.Invoke();
        var keys = HotkeyGestureParser.Parse(_settings.QuillHotkey).DisplayName;
        if (!enabled) ShowStatus("Quill disabled.");
        else ShowStatus(failure is null ? $"Quill is on. Highlight text, hold {keys} and say how to change it." : $"Quill could not start: {failure}", failure is not null);
    }

    /// <summary>
    /// Enables double-tap (hands-free) dictation. The dictation context reads
    /// <c>EnableDoubleTapDictation</c> from settings on every key event, so saving is enough to
    /// change the live gesture without re-registering the hook.
    /// </summary>
    public void SetHandsFreeEnabled(bool enabled)
    {
        _settings = _settings with { EnableDoubleTapDictation = enabled };
        settingsContext.Save(_settings);
        HandsFreeEnabled = enabled;
        ShowStatus(enabled
            ? "Hands-free dictation enabled. Double-tap the shortcut to start and stop."
            : "Hands-free dictation disabled.");
    }

    public void BeginCapture(string target = "push")
    {
        _captureTarget = target;
        IsCapturing = true;
        if (target == "meeting") MeetingCapturePrompt = "Press shortcut…";
        else if (target == "computer-use") ComputerUseCapturePrompt = "Press shortcut…";
        else if (target == "quill") QuillCapturePrompt = "Press shortcut…";
        else CapturePrompt = "Press shortcut…";
        IsStatusOpen = false;
    }

    public void CancelCapture()
    {
        IsCapturing = false;
        CapturePrompt = "Change…";
        MeetingCapturePrompt = "Change…";
        ComputerUseCapturePrompt = "Change…";
        QuillCapturePrompt = "Change…";
    }

    public string CaptureTarget => _captureTarget;

    /// <summary>On layouts with AltGr, Right Alt types characters, so holding it to dictate takes that away.</summary>
    public const string AltGrNote =
        " On keyboard layouts with AltGr, Right Alt also types special characters; pick another key if you use them.";

    public void ApplyCapturedGesture(string gesture)
    {
        try
        {
            if (_captureTarget == "meeting")
            {
                ApplyMeetingGesture(gesture);
                return;
            }
            var parsed = HotkeyGestureParser.Parse(gesture);
            if (Clash(_captureTarget, parsed.DisplayName) is { } clash)
            {
                throw new InvalidOperationException(clash);
            }
            if (HotkeyGestureParser.IsEscape(parsed.VirtualKey))
            {
                throw new InvalidOperationException("Escape is reserved for cancelling an active dictation.");
            }
            if (!HotkeyConflictProbe.IsAdvisoryRegistrationAvailable(parsed.DisplayName))
            {
                throw new InvalidOperationException("Windows reports that this shortcut is already registered by another app.");
            }

            if (_captureTarget == "computer-use")
            {
                _settings = _settings with { ComputerUseHotkey = parsed.DisplayName };
                SaveOtherHotkey("Computer Use", parsed.DisplayName, _settings.ComputerUseEnabled, reapplyComputerUseHotkey);
                return;
            }
            if (_captureTarget == "quill")
            {
                _settings = _settings with { QuillHotkey = parsed.DisplayName };
                SaveOtherHotkey("Quill", parsed.DisplayName, _settings.QuillEnabled, reapplyQuillHotkey);
                return;
            }

            // Press to toggle needs a modifier + key; a single key goes back to Hold to talk so
            // releasing it still ends a recording.
            var leavesToggle = DictationRecordingModes.Normalize(_settings.DictationRecordingMode) == DictationRecordingModes.PressToToggle &&
                               !DictationRecordingModes.IsCombination(parsed.DisplayName);
            _settings = _settings with
            {
                Hotkey = parsed.DisplayName,
                DictationRecordingMode = leavesToggle ? DictationRecordingModes.HoldToTalk : _settings.DictationRecordingMode
            };
            settingsContext.Save(_settings);
            ApplyHotkey(parsed.DisplayName);
            IsPressToToggle = DictationRecordingModes.IsToggleActive(_settings);
            RefreshCanReset();
            var failure = reapplyHotkey?.Invoke();
            ShowStatus(
                failure is null
                    ? $"Dictation shortcut changed to {Hotkey}.{(leavesToggle ? " Press to toggle needs a modifier + key, so dictation is back to Hold to talk." : string.Empty)}{(HotkeyGestureParser.IsRightAlt(parsed) ? AltGrNote : string.Empty)}"
                    : $"{Hotkey} was saved, but it is not listening yet: {failure}",
                isError: failure is not null);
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

    public void ApplyHoldThreshold()
    {
        var threshold = HotkeyTriggerTiming.ClampMilliseconds(HoldThresholdMs);
        if (threshold == _settings.HotkeyTriggerThresholdMs)
        {
            HoldThresholdMs = threshold;
            return;
        }

        _settings = _settings with { HotkeyTriggerThresholdMs = threshold };
        settingsContext.Save(_settings);
        HoldThresholdMs = threshold;
        RefreshCanReset();
        ShowStatus($"Hold threshold set to {threshold} ms.");
    }

    /// <summary>
    /// Saves a recorded meeting shortcut. It must be a modifier + key that dictation does not use;
    /// when the shortcut is on, the live hook moves to the new keys at once.
    /// </summary>
    private void ApplyMeetingGesture(string gesture)
    {
        _settings = settingsContext.Load();
        if ((MeetingRecordingShortcut.Problem(gesture, _settings.Hotkey) ?? Clash("meeting", gesture)) is { } problem)
            throw new InvalidOperationException(problem);
        var parsed = HotkeyGestureParser.Parse(gesture);
        if (!HotkeyConflictProbe.IsAdvisoryRegistrationAvailable(parsed.DisplayName))
            throw new InvalidOperationException("Windows reports that this shortcut is already registered by another app.");

        _settings = _settings with { MeetingRecordingHotkey = parsed.DisplayName };
        settingsContext.Save(_settings);
        ApplyMeetingHotkey(parsed.DisplayName);
        var failure = _settings.MeetingRecordingHotkeyEnabled ? reapplyMeetingHotkey?.Invoke() : null;
        ShowStatus(
            failure is not null ? $"{MeetingHotkey} was saved, but it is not listening yet: {failure}"
            : _settings.MeetingRecordingHotkeyEnabled ? $"Meeting shortcut changed to {MeetingHotkey}."
            : $"Meeting shortcut set to {MeetingHotkey}. Turn it on to use it.",
            isError: failure is not null);
    }

    private void SaveOtherHotkey(string name, string keys, bool enabled, Func<string?>? reapply)
    {
        settingsContext.Save(_settings);
        ShowOtherHotkeys();
        RefreshCanReset();
        var failure = reapply?.Invoke();
        ShowStatus(
            failure is not null ? $"{keys} was saved, but it is not listening yet: {failure}"
            : enabled ? $"{name} shortcut changed to {keys}."
            : $"{name} shortcut set to {keys}. Turn {name} on to use it.",
            isError: failure is not null);
    }

    private void ShowOtherHotkeys()
    {
        ComputerUseHotkeyParts = SplitHotkey(HotkeyGestureParser.Parse(_settings.ComputerUseHotkey).DisplayName);
        QuillHotkeyParts = SplitHotkey(HotkeyGestureParser.Parse(_settings.QuillHotkey).DisplayName);
    }

    private string? Clash(string target, string gesture)
    {
        foreach (var (owner, name, value, listening) in new[]
        {
            ("push", "dictation", _settings.Hotkey, true),
            ("meeting", "meeting recording", _settings.MeetingRecordingHotkey, _settings.MeetingRecordingHotkeyEnabled),
            ("computer-use", "Computer Use", _settings.ComputerUseHotkey, true),
            ("quill", "Quill", _settings.QuillHotkey, _settings.QuillEnabled)
        })
        {
            if (owner != target && listening && SameKeys(value, gesture))
                return $"{HotkeyGestureParser.Parse(value).DisplayName} is the {name} shortcut. Choose a different one.";
        }
        return null;
    }

    private static bool SameKeys(string first, string second) =>
        HotkeyGestureParser.Parse(first).DisplayName.Equals(HotkeyGestureParser.Parse(second).DisplayName, StringComparison.OrdinalIgnoreCase);

    private void ApplyMeetingHotkey(string value)
    {
        try
        {
            var parsed = HotkeyGestureParser.Parse(value);
            MeetingHotkey = parsed.DisplayName;
            MeetingHotkeyParts = SplitHotkey(parsed.DisplayName);
        }
        catch (InvalidOperationException)
        {
            MeetingHotkey = value;
            MeetingHotkeyParts = SplitHotkey(value);
        }
    }

    private void ApplyHotkey(string value)
    {
        var parsed = HotkeyGestureParser.Parse(value);
        Hotkey = parsed.DisplayName;
        HotkeyParts = SplitHotkey(parsed.DisplayName);
    }

    private static IReadOnlyList<string> SplitHotkey(string displayName)
    {
        var parts = displayName.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? [displayName] : parts;
    }

    private void ShowStatus(string message, bool isError = false)
    {
        StatusMessage = message;
        IsStatusError = isError;
        IsStatusOpen = true;
    }
}
