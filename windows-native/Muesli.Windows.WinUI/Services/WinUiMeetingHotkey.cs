using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Services;

/// <summary>
/// The global meeting recording shortcut (macOS <c>meetingRecordingHotkeyMonitor</c>). It is a
/// second keyboard hook beside the dictation one, so the dictation shortcut's hold, double-tap and
/// cancel handling is untouched. A press toggles: it starts a meeting, or stops the one recording.
/// </summary>
public sealed class WinUiMeetingHotkey(WinUiSettingsContext settings, IUiDispatcher dispatcher, Func<Task> toggle) : IDisposable
{
    private readonly GlobalHotkeyService _hotkey = new();
    private readonly AppLogService _log = new();

    public bool IsRegistered { get; private set; }

    /// <summary>
    /// Installs the saved shortcut when it is turned on, or removes it. Returns null when the
    /// shortcut is listening or off, otherwise why it is not, so the page never claims it works.
    /// </summary>
    public string? Register()
    {
        _hotkey.Dispose();
        IsRegistered = false;
        var current = settings.Load();
        if (!current.MeetingRecordingHotkeyEnabled) return null;
        if (MeetingRecordingShortcut.Problem(current.MeetingRecordingHotkey, current.Hotkey) is { } problem)
        {
            _log.Info($"Meeting shortcut not registered: {problem}");
            return problem;
        }

        try
        {
            _hotkey.Register(
                current.MeetingRecordingHotkey,
                () => dispatcher.TryEnqueue(() => _ = ToggleAsync()),
                () => { });
            IsRegistered = true;
            _log.Info($"Meeting shortcut registered. gesture={current.MeetingRecordingHotkey}");
            return null;
        }
        catch (Exception exception)
        {
            _log.Error("Meeting shortcut could not be registered.", exception);
            return exception.Message;
        }
    }

    /// <summary>Lets every key through while the Shortcuts page records a new shortcut.</summary>
    public bool Paused
    {
        get => _hotkey.Paused;
        set => _hotkey.Paused = value;
    }

    private async Task ToggleAsync()
    {
        try { await toggle(); }
        catch (Exception exception) { _log.Error("The meeting shortcut could not start or stop the meeting.", exception); }
    }

    public void Dispose() => _hotkey.Dispose();
}
