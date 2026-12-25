using CommunityToolkit.Mvvm.ComponentModel;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.ViewModels;

public sealed partial class ShortcutMessage : ObservableObject
{
    [NotifyPropertyChangedFor(nameof(IsShown), nameof(IsWarning), nameof(IsNote))]
    [ObservableProperty] public partial string Text { get; private set; } = "";
    [NotifyPropertyChangedFor(nameof(IsWarning), nameof(IsNote))]
    [ObservableProperty] public partial bool IsError { get; private set; }

    public bool IsShown => Text.Length > 0;
    public bool IsWarning => IsShown && IsError;
    public bool IsNote => IsShown && !IsError;

    public void Show(string text, bool isError)
    {
        IsError = isError;
        Text = text;
    }

    public void Clear() => Show("", isError: false);
}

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
    private string _captureTarget = "push";

    private MuesliSettings Settings => settingsContext.Load();

    private bool Save(ShortcutMessage target, Func<MuesliSettings, MuesliSettings> change) =>
        settingsContext.TrySave(change, problem => ShowMessage(target, problem, isError: true));

    [ObservableProperty] public partial string Hotkey { get; private set; } = "F8";
    [ObservableProperty] public partial IReadOnlyList<string> HotkeyParts { get; private set; } = ["F8"];
    [ObservableProperty] public partial string CapturePrompt { get; private set; } = "Change…";
    [NotifyPropertyChangedFor(nameof(IsCapturingPush), nameof(IsCapturingMeeting), nameof(IsCapturingComputerUse), nameof(IsCapturingQuill))]
    [NotifyPropertyChangedFor(nameof(DictationHint), nameof(MeetingHint), nameof(QuillHint), nameof(ComputerUseShortcutState))]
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
    public ShortcutMessage DictationMessage { get; } = new();
    public ShortcutMessage QuillMessage { get; } = new();
    public ShortcutMessage MeetingMessage { get; } = new();
    public ShortcutMessage HandsFreeMessage { get; } = new();
    public ShortcutMessage ResetMessage { get; } = new();

    private const string CombinationHint = "Press a modifier + key, such as Ctrl+Shift+D.";
    private const string MeetingShortcutHint = "Press a modifier + key, such as Ctrl+Shift+R.";
    private bool _enableToggleAfterCapture;
    private bool _captureRejected;

    public string DictationHint => Hint(_enableToggleAfterCapture ? CombinationHint : GlobalShortcutPolicy.Format, IsCapturingPush);
    public string MeetingHint => Hint(MeetingShortcutHint, IsCapturingMeeting);
    public string QuillHint => Hint(GlobalShortcutPolicy.Format, IsCapturingQuill);

    private string Hint(string format, bool capturing) =>
        !capturing ? format : (_captureRejected ? "Shortcut not accepted. " : "") + format + " Esc to cancel.";
    [NotifyPropertyChangedFor(nameof(ComputerUseShortcutState))]
    [ObservableProperty] public partial bool ComputerUseEnabled { get; private set; }
    [NotifyPropertyChangedFor(nameof(ComputerUseShortcutState))]
    [ObservableProperty] public partial bool ComputerUseConfigured { get; private set; }
    [NotifyPropertyChangedFor(nameof(ComputerUseShortcutState))]
    [ObservableProperty] public partial string ComputerUseConfigurationReason { get; private set; } = "";
    [ObservableProperty] public partial int HoldThresholdMs { get; private set; } = HotkeyTriggerTiming.DefaultThresholdMilliseconds;
    [NotifyPropertyChangedFor(nameof(PushToTalkDescription))]
    [ObservableProperty] public partial bool HandsFreeEnabled { get; private set; }

    /// <summary>macOS "Recording mode": Press to toggle is on and the shortcut allows it.</summary>
    [NotifyPropertyChangedFor(nameof(PushToTalkDescription), nameof(IsHoldToTalk), nameof(CanUseHandsFree), nameof(HandsFreeDescription))]
    [ObservableProperty] public partial bool IsPressToToggle { get; private set; }

    public bool IsHoldToTalk => !IsPressToToggle;

    /// <summary>macOS "Push to talk dictation": the shortcut is listened for.</summary>
    [NotifyPropertyChangedFor(nameof(CanEditDictationShortcut), nameof(CanEditHoldThreshold), nameof(CanChangeDictationShortcut))]
    [NotifyPropertyChangedFor(nameof(IsPushToTalkOff), nameof(CanUseHandsFree), nameof(HandsFreeDescription))]
    [ObservableProperty] public partial bool PushToTalkEnabled { get; private set; } = true;

    public bool IsPushToTalkOff => !PushToTalkEnabled;
    public bool CanUseHandsFree => PushToTalkEnabled && IsHoldToTalk;
    public string HandsFreeDescription =>
        !PushToTalkEnabled ? "Turn on Dictation above to use Hands-Free Mode."
        : IsPressToToggle ? "Not needed with Press to toggle. To use it, set Recording mode to Hold to talk."
        : "Double-tap the dictation shortcut to start; tap again to stop";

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
        if (enabled == PushToTalkEnabled || !Save(DictationMessage, settings => settings with { EnablePushToTalk = enabled })) return;
        PushToTalkEnabled = enabled;
        ShowMessage(DictationMessage, enabled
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
        if (!Save(ResetMessage, settings => settings with
        {
            Hotkey = defaults.Hotkey,
            DictationRecordingMode = defaults.DictationRecordingMode,
            HotkeyTriggerThresholdMs = defaults.HotkeyTriggerThresholdMs,
            MeetingRecordingHotkey = defaults.MeetingRecordingHotkey,
            ComputerUseHotkey = defaults.ComputerUseHotkey,
            QuillHotkey = defaults.QuillHotkey
        })) return;
        ApplyHotkey(defaults.Hotkey);
        ApplyMeetingHotkey(defaults.MeetingRecordingHotkey);
        ShowOtherHotkeys();
        IsPressToToggle = DictationRecordingModes.IsToggleActive(defaults);
        HoldThresholdMs = defaults.HotkeyTriggerThresholdMs;
        RefreshCanReset();
        var failures = new[] { reapplyHotkey?.Invoke(), reapplyMeetingHotkey?.Invoke(), reapplyComputerUseHotkey?.Invoke(), reapplyQuillHotkey?.Invoke() };
        var failure = failures.FirstOrDefault(item => item is not null);
        ShowMessage(ResetMessage, failure is null
                ? $"Shortcuts reset. Hold {Hotkey} to dictate."
                : $"Shortcuts reset, but one is not listening yet: {failure}",
            isError: failure is not null);
    }

    private void RefreshCanReset()
    {
        var defaults = new MuesliSettings();
        var settings = Settings;
        CanResetToDefaults = !IsCapturing && (
            !string.Equals(settings.Hotkey, defaults.Hotkey, StringComparison.OrdinalIgnoreCase) ||
            !SameKeys(settings.MeetingRecordingHotkey, defaults.MeetingRecordingHotkey) ||
            !SameKeys(settings.ComputerUseHotkey, defaults.ComputerUseHotkey) ||
            !SameKeys(settings.QuillHotkey, defaults.QuillHotkey) ||
            DictationRecordingModes.Normalize(settings.DictationRecordingMode) != defaults.DictationRecordingMode ||
            settings.HotkeyTriggerThresholdMs != defaults.HotkeyTriggerThresholdMs);
    }

    partial void OnIsCapturingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEditDictationShortcut));
        OnPropertyChanged(nameof(CanEditHoldThreshold));
        OnPropertyChanged(nameof(CanChangeDictationShortcut));
        RefreshCanReset();
    }

    public string PushToTalkDescription => IsPressToToggle
        ? "Press once to record, press again to transcribe"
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
        if (pressToToggle && !DictationRecordingModes.IsCombination(Settings.Hotkey))
        {
            BeginCapture();
            _enableToggleAfterCapture = true;
            OnPropertyChanged(nameof(DictationHint));
            return;
        }

        var mode = pressToToggle ? DictationRecordingModes.PressToToggle : DictationRecordingModes.HoldToTalk;
        if (!Save(DictationMessage, settings => settings with { DictationRecordingMode = mode })) return;
        IsPressToToggle = pressToToggle;
        RefreshCanReset();
        ShowMessage(DictationMessage, pressToToggle
            ? $"Press to toggle: press {Hotkey} to start dictating and again to stop."
            : $"Hold to talk: hold {Hotkey} to dictate.");
    }
    /// <summary>
    /// When the required configuration is incomplete the row says so
    /// with the exact validation reason and offers a route to Settings.
    /// </summary>
    public string ComputerUseShortcutState
    {
        get
        {
            if (IsCapturingComputerUse) return Hint(GlobalShortcutPolicy.Format, capturing: true);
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
        var saved = Settings;
        if (enabled == saved.MeetingRecordingHotkeyEnabled)
        {
            MeetingHotkeyEnabled = enabled;
            return;
        }
        if (enabled && (MeetingRecordingShortcut.Problem(saved.MeetingRecordingHotkey, saved.Hotkey)
                ?? Clash("meeting", saved.MeetingRecordingHotkey)) is { } problem)
        {
            MeetingHotkeyEnabled = false;
            ShowMessage(MeetingMessage, problem, isError: true);
            return;
        }

        if (!Save(MeetingMessage, settings => settings with { MeetingRecordingHotkeyEnabled = enabled })) return;
        var failure = reapplyMeetingHotkey?.Invoke();
        if (enabled && failure is not null)
        {
            Save(MeetingMessage, settings => settings with { MeetingRecordingHotkeyEnabled = false });
            reapplyMeetingHotkey?.Invoke();
            MeetingHotkeyEnabled = false;
            ShowMessage(MeetingMessage, $"The meeting shortcut could not be turned on: {failure}", isError: true);
            return;
        }
        MeetingHotkeyEnabled = enabled;
        ShowMessage(MeetingMessage, enabled
            ? $"Meeting shortcut on. Press {MeetingHotkey} to start a meeting and again to stop it."
            : "Meeting shortcut off.");
    }

    public string QuillState => QuillUnavailable() is { } unavailable
        ? QuillMessage.Text == unavailable ? "" : unavailable
        : !QuillEnabled ? "Turn it on to use the shortcut."
        : QuillBackendIndex == 0 ? "Hold, speak, release. Everything runs on this PC."
        : "Hold, speak, release. Your instruction is transcribed on this PC; ChatGPT writes the rewrite.";

    public bool NeedsQuillModel => QuillUnavailable() is not null && QuillBackendIndex == 0;
    public bool NeedsQuillSignIn => QuillUnavailable() is not null && QuillBackendIndex == 1;
    public bool CanSignOutOfChatGpt => QuillBackendIndex == 1 && App.ComputerUse.ChatGpt.IsSignedIn;

    public void SignOutOfChatGpt()
    {
        App.ComputerUse.SignOutOfChatGpt();
        NotifyQuillSetup();
    }

    public async Task SignInForQuillAsync()
    {
        await App.ComputerUse.SignInToChatGptAsync();
        var unavailable = QuillUnavailable();
        ShowMessage(QuillMessage, unavailable ?? "Signed in to ChatGPT. You can turn Quill on now.", isError: unavailable is not null);
        NotifyQuillSetup();
    }

    private void NotifyQuillSetup()
    {
        OnPropertyChanged(nameof(QuillState));
        OnPropertyChanged(nameof(NeedsQuillModel));
        OnPropertyChanged(nameof(NeedsQuillSignIn));
        OnPropertyChanged(nameof(CanSignOutOfChatGpt));
    }

    private string? QuillUnavailable() => WinUiQuillContext.Unavailable(Settings, App.ComputerUse.ChatGpt.IsSignedIn);

    /// <summary>macOS Quill writing model: 0 = on this PC (Qwen Basic), 1 = ChatGPT.</summary>
    [ObservableProperty] public partial int QuillBackendIndex { get; private set; }

    public void Load()
    {
        var settings = Settings;
        ApplyHotkey(settings.Hotkey);
        ApplyMeetingHotkey(settings.MeetingRecordingHotkey);
        MeetingHotkeyEnabled = settings.MeetingRecordingHotkeyEnabled;
        ShowOtherHotkeys();
        QuillEnabled = settings.QuillEnabled;
        QuillBackendIndex = QuillBackends.Normalize(settings.QuillBackend) == QuillBackends.ChatGpt ? 1 : 0;
        NotifyQuillSetup();
        ComputerUseEnabled = settings.ComputerUseEnabled;
        HandsFreeEnabled = settings.EnableDoubleTapDictation;
        IsPressToToggle = DictationRecordingModes.IsToggleActive(settings);
        HoldThresholdMs = settings.HotkeyTriggerThresholdMs;
        PushToTalkEnabled = settings.EnablePushToTalk;
        RefreshCanReset();
        RefreshComputerUseConfiguration();
    }

    /// <summary>Re-reads the shared Computer Use configuration and the exact validation reason.</summary>
    public void RefreshComputerUseConfiguration()
    {
        ComputerUseConfigured = ComputerUseConfiguration.TryValidate(
            Settings, App.ComputerUse.ChatGpt.IsSignedIn, out var reason);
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
        var problem = !ComputerUseConfigured ? ComputerUseConfigurationReason : Clash("computer-use", Settings.ComputerUseHotkey);
        if (enabled && problem is not null)
        {
            ComputerUseEnabled = false;
            ShowMessage(ResetMessage, problem, isError: true);
            return;
        }

        if (!Save(ResetMessage, settings => settings with { ComputerUseEnabled = enabled })) return;
        ComputerUseEnabled = enabled;
        OnPropertyChanged(nameof(ComputerUseShortcutState));
        ShowMessage(ResetMessage, enabled
            ? "Computer Use shortcut enabled."
            : "Computer Use shortcut disabled.");
    }

    /// <summary>Turns Quill on or off. Like macOS, it stays off until its selected writing model is set up.</summary>
    public void SetQuillEnabled(bool enabled)
    {
        if (enabled && (QuillUnavailable() ?? Clash("quill", Settings.QuillHotkey)) is { } unavailable)
        {
            QuillEnabled = false;
            ShowMessage(QuillMessage, unavailable, isError: true);
            return;
        }
        if (!Save(QuillMessage, settings => settings with { QuillEnabled = enabled })) return;
        QuillEnabled = enabled;
        OnPropertyChanged(nameof(QuillState));
        var failure = reapplyQuillHotkey?.Invoke();
        var keys = HotkeyGestureParser.Parse(Settings.QuillHotkey).DisplayName;
        if (!enabled) ShowMessage(QuillMessage, "Quill disabled.");
        else ShowMessage(QuillMessage, failure is null ? $"Quill is on. Highlight text, hold {keys} and say how to change it." : $"Quill could not start: {failure}", failure is not null);
    }

    /// <summary>
    /// Enables double-tap (hands-free) dictation. The dictation context reads
    /// <c>EnableDoubleTapDictation</c> from settings on every key event, so saving is enough to
    /// change the live gesture without re-registering the hook.
    /// </summary>
    public void SetHandsFreeEnabled(bool enabled)
    {
        if (!Save(HandsFreeMessage, settings => settings with { EnableDoubleTapDictation = enabled })) return;
        HandsFreeEnabled = enabled;
        ShowMessage(HandsFreeMessage, enabled
            ? "Hands-free dictation enabled. Double-tap the shortcut to start and stop."
            : "Hands-free dictation disabled.");
    }

    public void BeginCapture(string target = "push")
    {
        ClearMessages();
        _captureTarget = target;
        _enableToggleAfterCapture = false;
        SetCaptureRejected(false);
        IsCapturing = true;
        if (target == "meeting") MeetingCapturePrompt = CancelLabel;
        else if (target == "computer-use") ComputerUseCapturePrompt = CancelLabel;
        else if (target == "quill") QuillCapturePrompt = CancelLabel;
        else CapturePrompt = CancelLabel;
    }

    public void CancelCapture()
    {
        IsCapturing = false;
        _enableToggleAfterCapture = false;
        SetCaptureRejected(false);
        CapturePrompt = ChangeLabel;
        MeetingCapturePrompt = ChangeLabel;
        ComputerUseCapturePrompt = ChangeLabel;
        QuillCapturePrompt = ChangeLabel;
    }

    private const string ChangeLabel = "Change…";
    private const string CancelLabel = "Cancel";

    public string CaptureTarget => _captureTarget;

    /// <summary>On layouts with AltGr, Right Alt types characters, so holding it to dictate takes that away.</summary>
    public const string AltGrNote =
        " On keyboard layouts with AltGr, Right Alt also types special characters; pick another key if you use them.";

    public void ApplyCapturedGesture(string gesture)
    {
        var enableToggle = _enableToggleAfterCapture;
        var parsed = HotkeyGestureParser.Parse(gesture);
        var needsModifier = enableToggle || _captureTarget == "meeting";
        if (!GlobalShortcutPolicy.Allows(parsed) || needsModifier && parsed.Modifiers == HotkeyModifiers.None)
        {
            SetCaptureRejected(true);
            return;
        }

        try
        {
            if (_captureTarget == "meeting")
            {
                ApplyMeetingGesture(parsed.DisplayName);
                return;
            }
            if (Clash(_captureTarget, parsed.DisplayName) is { } clash)
            {
                throw new InvalidOperationException(clash);
            }
            if (!HotkeyConflictProbe.IsAdvisoryRegistrationAvailable(parsed.DisplayName))
            {
                throw new InvalidOperationException("Windows reports that this shortcut is already registered by another app.");
            }

            if (_captureTarget == "computer-use")
            {
                if (Save(CaptureMessage, settings => settings with { ComputerUseHotkey = parsed.DisplayName }))
                    ShowOtherHotkeyChange("Computer Use", parsed.DisplayName, Settings.ComputerUseEnabled, reapplyComputerUseHotkey);
                return;
            }
            if (_captureTarget == "quill")
            {
                if (Save(CaptureMessage, settings => settings with { QuillHotkey = parsed.DisplayName }))
                    ShowOtherHotkeyChange("Quill", parsed.DisplayName, Settings.QuillEnabled, reapplyQuillHotkey);
                return;
            }

            // Press to toggle needs a modifier + key; a single key goes back to Hold to talk so
            // releasing it still ends a recording.
            var leavesToggle = DictationRecordingModes.Normalize(Settings.DictationRecordingMode) == DictationRecordingModes.PressToToggle &&
                               !DictationRecordingModes.IsCombination(parsed.DisplayName);
            if (!Save(CaptureMessage, settings => settings with
            {
                Hotkey = parsed.DisplayName,
                DictationRecordingMode = leavesToggle ? DictationRecordingModes.HoldToTalk
                    : enableToggle ? DictationRecordingModes.PressToToggle
                    : settings.DictationRecordingMode
            })) return;
            ApplyHotkey(parsed.DisplayName);
            IsPressToToggle = DictationRecordingModes.IsToggleActive(Settings);
            RefreshCanReset();
            var failure = reapplyHotkey?.Invoke();
            ShowMessage(CaptureMessage,
                failure is null
                    ? $"Dictation shortcut changed to {Hotkey}.{(enableToggle ? " Press it to start dictating and again to stop." : string.Empty)}{(leavesToggle ? " Press to toggle needs a modifier + key, so dictation is back to Hold to talk." : string.Empty)}{(HotkeyGestureParser.IsRightAlt(parsed) ? AltGrNote : string.Empty)}"
                    : $"{Hotkey} was saved, but it is not listening yet: {failure}",
                isError: failure is not null);
        }
        catch (Exception exception)
        {
            ShowMessage(CaptureMessage, exception.Message, isError: true);
        }
        finally
        {
            CancelCapture();
        }
    }

    private void SetCaptureRejected(bool rejected)
    {
        _captureRejected = rejected;
        foreach (var hint in new[] { nameof(DictationHint), nameof(MeetingHint), nameof(QuillHint), nameof(ComputerUseShortcutState) })
            OnPropertyChanged(hint);
    }

    public void ApplyHoldThreshold(int milliseconds)
    {
        var threshold = HotkeyTriggerTiming.ClampMilliseconds(milliseconds);
        if (threshold == Settings.HotkeyTriggerThresholdMs ||
            !Save(DictationMessage, settings => settings with { HotkeyTriggerThresholdMs = threshold })) return;
        HoldThresholdMs = threshold;
        RefreshCanReset();
        ShowMessage(DictationMessage, $"Activation delay set to {threshold} ms.");
    }

    /// <summary>
    /// Saves a recorded meeting shortcut. It must be a modifier + key that dictation does not use;
    /// when the shortcut is on, the live hook moves to the new keys at once.
    /// </summary>
    private void ApplyMeetingGesture(string gesture)
    {
        if ((MeetingRecordingShortcut.Problem(gesture, Settings.Hotkey) ?? Clash("meeting", gesture)) is { } problem)
            throw new InvalidOperationException(problem);
        if (!HotkeyConflictProbe.IsAdvisoryRegistrationAvailable(gesture))
            throw new InvalidOperationException("Windows reports that this shortcut is already registered by another app.");

        if (!Save(MeetingMessage, settings => settings with { MeetingRecordingHotkey = gesture })) return;
        ApplyMeetingHotkey(gesture);
        var listens = Settings.MeetingRecordingHotkeyEnabled;
        var failure = listens ? reapplyMeetingHotkey?.Invoke() : null;
        ShowMessage(MeetingMessage,
            failure is not null ? $"{MeetingHotkey} was saved, but it is not listening yet: {failure}"
            : listens ? $"Meeting shortcut changed to {MeetingHotkey}."
            : $"Meeting shortcut set to {MeetingHotkey}. Turn it on to use it.",
            isError: failure is not null);
    }

    private void ShowOtherHotkeyChange(string name, string keys, bool enabled, Func<string?>? reapply)
    {
        ShowOtherHotkeys();
        RefreshCanReset();
        var failure = reapply?.Invoke();
        ShowMessage(CaptureMessage,
            failure is not null ? $"{keys} was saved, but it is not listening yet: {failure}"
            : enabled ? $"{name} shortcut changed to {keys}."
            : $"{name} shortcut set to {keys}. Turn {name} on to use it.",
            isError: failure is not null);
    }

    private void ShowOtherHotkeys()
    {
        ComputerUseHotkeyParts = SplitHotkey(HotkeyGestureParser.Parse(Settings.ComputerUseHotkey).DisplayName);
        QuillHotkeyParts = SplitHotkey(HotkeyGestureParser.Parse(Settings.QuillHotkey).DisplayName);
    }

    private string? Clash(string target, string gesture)
    {
        var settings = Settings;
        foreach (var (owner, name, value, listening) in new[]
        {
            ("push", "dictation", settings.Hotkey, true),
            ("meeting", "meeting recording", settings.MeetingRecordingHotkey, settings.MeetingRecordingHotkeyEnabled),
            ("computer-use", "Computer Use", settings.ComputerUseHotkey, settings.ComputerUseEnabled),
            ("quill", "Quill", settings.QuillHotkey, settings.QuillEnabled)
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

    private ShortcutMessage CaptureMessage => _captureTarget switch
    {
        "meeting" => MeetingMessage,
        "quill" => QuillMessage,
        "computer-use" => ResetMessage,
        _ => DictationMessage
    };

    private void ShowMessage(ShortcutMessage target, string message, bool isError = false)
    {
        ClearMessages();
        target.Show(message, isError);
        OnPropertyChanged(nameof(QuillState));
    }

    private void ClearMessages()
    {
        foreach (var message in new[] { DictationMessage, QuillMessage, MeetingMessage, HandsFreeMessage, ResetMessage }) message.Clear();
        OnPropertyChanged(nameof(QuillState));
    }
}
