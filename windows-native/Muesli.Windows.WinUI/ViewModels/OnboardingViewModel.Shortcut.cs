using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.ViewModels;

/// <summary>One key of the keyboard drawn on the shortcut step.</summary>
public sealed partial class OnboardingKeyViewModel(ShortcutKey key) : ObservableObject
{
    /// <summary>One letter key and the gap beside it, so every row of 15 units ends at the same edge.</summary>
    private const double Unit = 36, Gap = 4;

    public ShortcutKey Key { get; } = key;
    public string Label => Key.Label;
    public double Width => Key.Width * Unit - Gap;
    public string AutomationId => $"OnboardingKey_{Key.Id}";

    /// <summary>Part of the shortcut in effect, or of the one being chosen.</summary>
    [NotifyPropertyChangedFor(nameof(IsLit), nameof(KeyOpacity), nameof(AccessibleName))]
    [ObservableProperty] public partial bool IsSelected { get; set; }

    /// <summary>Down on the real keyboard while a shortcut is being recorded.</summary>
    [NotifyPropertyChangedFor(nameof(IsLit), nameof(KeyOpacity))]
    [ObservableProperty] public partial bool IsHeld { get; set; }

    /// <summary>Choosing this key can lead to a shortcut; the other keys are dimmed.</summary>
    [NotifyPropertyChangedFor(nameof(KeyOpacity))]
    [ObservableProperty] public partial bool IsAvailable { get; set; }

    public bool IsLit => IsSelected || IsHeld;
    public double KeyOpacity => IsAvailable || IsLit ? 1 : 0.35;
    public string AccessibleName => IsSelected ? $"{Key.AccessibleName}, selected" : Key.AccessibleName;
}

public sealed partial class OnboardingKeyRow(IEnumerable<ShortcutKey> keys)
{
    public IReadOnlyList<OnboardingKeyViewModel> Keys { get; } = [.. keys.Select(key => new OnboardingKeyViewModel(key))];
}

// The shortcut step (macOS OnboardingKeyPicker): pick the key on a drawn keyboard or press it, and
// choose between holding and toggling. A choice is checked and saved at once, so what the key cap
// shows is what muesli listens for.
public partial class OnboardingViewModel
{
    private readonly DictationShortcutBuilder _shortcut = new();

    public IReadOnlyList<OnboardingKeyRow> KeyboardRows { get; } =
        [.. ShortcutKeyboard.Rows(KeyboardLayoutKeys.VirtualKey, KeyboardLayoutKeys.Label).Select(row => new OnboardingKeyRow(row))];

    /// <summary>F13 to F24, for remappers and programmable keys; most keyboards do not have them.</summary>
    public IReadOnlyList<OnboardingKeyRow> ExtendedKeyRows { get; } = [new(ShortcutKeyboard.ExtendedFunctionKeys)];

    [NotifyPropertyChangedFor(nameof(ExtendedKeysLabel))]
    [ObservableProperty] public partial bool ShowExtendedKeys { get; private set; }
    public string ExtendedKeysLabel => ShowExtendedKeys ? "Hide F13–F24" : "Show F13–F24";

    public string ShortcutDisplay => _shortcut.Display;
    public string ShortcutPrompt => _shortcut.Prompt;
    public bool IsToggleShortcut => _shortcut.Toggle;
    public bool ShowShortcutReady => HotkeyReady && _shortcut.CanContinue;
    public bool ShowCheckShortcut => !HotkeyReady && _shortcut.CanContinue;

    /// <summary>The recorder is listening for the next key on the real keyboard.</summary>
    [ObservableProperty] public partial bool IsRecordingHotkey { get; private set; }
    public string ChangeShortcutLabel => IsRecordingHotkey ? "Cancel" : "Press shortcut keys…";

    partial void OnIsRecordingHotkeyChanged(bool value)
    {
        OnPropertyChanged(nameof(ChangeShortcutLabel));
        if (value) _shortcut.StartRecording();
        else _shortcut.StopRecording();
        PauseShortcuts(value);
        RefreshShortcutPicker();
    }

    /// <summary>While a shortcut is recorded, pressing the current ones must not start a dictation or a meeting.</summary>
    private void PauseShortcuts(bool paused)
    {
        _dictation.PauseHotkey(paused);
        if (App.MeetingHotkey is { } meeting) meeting.Paused = paused;
    }

    [RelayCommand]
    private void ToggleHotkeyRecording()
    {
        IsRecordingHotkey = !IsRecordingHotkey;
        if (IsRecordingHotkey) ApplyStatus("");
    }

    public void CancelHotkeyRecording() => IsRecordingHotkey = false;

    /// <summary>Lights the key on the drawn keyboard while it is down on the real one.</summary>
    public void ShowPhysicalKey(RecorderKey key, bool down)
    {
        _shortcut.PhysicalKey(key, down);
        foreach (var drawn in AllKeys) drawn.IsHeld = _shortcut.IsHeld(drawn.Key);
    }

    /// <summary>A shortcut the recorder captured is checked and saved straight away.</summary>
    public void ApplyRecordedHotkey(string gesture)
    {
        IsRecordingHotkey = false;
        CommitShortcut(gesture, _shortcut.Toggle);
    }

    [RelayCommand]
    private void PressKey(OnboardingKeyViewModel? key)
    {
        if (key is null || !key.IsAvailable) return;
        ApplyStatus("");
        if (_shortcut.Press(key.Key) is { } gesture) CommitShortcut(gesture, _shortcut.Toggle);
        else RefreshShortcutPicker();
    }

    [RelayCommand]
    private void ToggleExtendedKeys() => ShowExtendedKeys = !ShowExtendedKeys;

    /// <summary>Hold to talk or Press to toggle. A toggle needs a combination, so F8 alone waits for a new one.</summary>
    public void ChooseShortcutMode(bool toggle)
    {
        if (toggle == _shortcut.Toggle) return;
        IsRecordingHotkey = false;
        ApplyStatus("");
        if (!_shortcut.ChooseToggle(toggle)) RefreshShortcutPicker();
        else if (!CommitShortcut(_shortcut.Shortcut, toggle))
        {
            _shortcut.Cancel();
            RefreshShortcutPicker();
        }
    }

    [RelayCommand]
    private void CheckHotkey() => CommitShortcut(SelectedHotkey, _shortcut.Toggle);

    /// <summary>
    /// Checks a shortcut, saves it with its mode and starts listening. When any of that fails, the
    /// shortcut and mode that were in effect stay saved and listening.
    /// </summary>
    private bool CommitShortcut(string gesture, bool toggle)
    {
        var name = gesture;
        var mode = toggle ? DictationRecordingModes.PressToToggle : DictationRecordingModes.HoldToTalk;
        string? problem;
        try
        {
            var current = _settings.Load();
            problem = DictationShortcutPolicy.Problem(gesture, toggle, current, HotkeyConflictProbe.IsAdvisoryRegistrationAvailable,
                inUse: string.Equals(gesture, current.Hotkey, StringComparison.OrdinalIgnoreCase));
            if (problem is null)
            {
                name = HotkeyGestureParser.Parse(gesture).DisplayName;
                problem = DictationShortcutPolicy.Apply(name, mode, _settings.Update, () =>
                {
                    _dictation.RegisterHotkey();
                    return _dictation.IsHotkeyRegistered ? null : $"muesli can't listen for {name}. Choose another shortcut.";
                });
            }
        }
        catch (Exception exception) { problem = $"The shortcut could not be saved. {exception.Message}"; }

        if (problem is not null)
        {
            // Another key that was refused says nothing about the shortcut that is still in effect.
            if (string.Equals(name, SelectedHotkey, StringComparison.OrdinalIgnoreCase) && toggle == DictationRecordingModes.IsToggleActive(_draft.Current))
            {
                _progress = _progress with { HotkeyVerified = false, VerifiedHotkey = "" };
                PersistProgress();
            }
            ApplyStatus(problem, isError: true);
            NotifyReadyBindings();
            return false;
        }

        _draft.Current = _draft.Current with { Hotkey = name, DictationRecordingMode = mode };
        SaveDraft();
        ShowSavedShortcut();
        _progress = _progress with
        {
            HotkeyVerified = true,
            VerifiedHotkey = name,
            // "Shortcut ready" says it worked; only Right Alt needs a word.
            LastStatus = HotkeyGestureParser.IsRightAlt(HotkeyGestureParser.Parse(name)) ? ShortcutsPageViewModel.AltGrNote.Trim() : ""
        };
        PersistProgress();
        ApplyStatus(_progress.LastStatus);
        NotifyReadyBindings();
        return true;
    }

    /// <summary>Shows the shortcut and mode the draft holds, dropping one that was only half chosen.</summary>
    private void ShowSavedShortcut()
    {
        SelectedHotkey = string.IsNullOrWhiteSpace(_draft.Current.Hotkey) ? "F8" : _draft.Current.Hotkey;
        _shortcut.Show(SelectedHotkey, DictationRecordingModes.IsToggleActive(_draft.Current));
        if (ExtendedKeyRows[0].Keys.Any(key => _shortcut.IsSelected(key.Key))) ShowExtendedKeys = true;
        RefreshShortcutPicker();
    }

    private IEnumerable<OnboardingKeyViewModel> AllKeys => KeyboardRows.Concat(ExtendedKeyRows).SelectMany(row => row.Keys);

    private void RefreshShortcutPicker()
    {
        foreach (var key in AllKeys)
        {
            key.IsSelected = _shortcut.IsSelected(key.Key);
            key.IsHeld = _shortcut.IsHeld(key.Key);
            key.IsAvailable = _shortcut.CanPress(key.Key, _draft.Current);
        }
        NotifyShortcutBindings();
    }

    private void NotifyShortcutBindings()
    {
        OnPropertyChanged(nameof(ShortcutDisplay));
        OnPropertyChanged(nameof(ShortcutPrompt));
        OnPropertyChanged(nameof(IsToggleShortcut));
        OnPropertyChanged(nameof(ShowShortcutReady));
        OnPropertyChanged(nameof(ShowCheckShortcut));
        NextCommand.NotifyCanExecuteChanged();
    }
}
