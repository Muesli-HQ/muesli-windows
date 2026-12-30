using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.Tests;

/// <summary>
/// The Shortcuts page saves each edit as its own field, says nothing when a change worked, and keeps
/// what needs the user's attention on screen.
/// </summary>
public sealed class ShortcutsPageViewModelTests : IDisposable
{
    private readonly TestDirectory _directory = new();
    private readonly WinUiLibraryContext _library;
    private readonly WinUiSettingsContext _settings;
    private int _saves;

    public ShortcutsPageViewModelTests()
    {
        _library = new WinUiLibraryContext(MuesliProfilePaths.Isolated(_directory.Path));
        _settings = new WinUiSettingsContext(_library, new InMemorySecretStore());
        _settings.Changed += (_, _) => _saves++;
    }

    public void Dispose()
    {
        _library.Dispose();
        _directory.Dispose();
    }

    private ShortcutsPageViewModel Loaded(Func<string?>? reapplyHotkey = null, Func<string?>? reapplyMeeting = null)
    {
        var page = new ShortcutsPageViewModel(_settings, reapplyHotkey, reapplyMeeting);
        page.Load();
        return page;
    }

    /// <summary>What a restarted app would read.</summary>
    private MuesliSettings OnDisk() => new WinUiSettingsContext(_library, new InMemorySecretStore()).Load();

    [Fact]
    public void Every_activation_delay_edit_is_saved_from_the_first_one_on()
    {
        var page = Loaded();
        Assert.Equal(250, page.HoldThresholdMs);

        foreach (var delay in new[] { 275, 300, 250 })
        {
            page.SetHoldThreshold(delay);

            Assert.Equal(delay, page.HoldThresholdMs);
            Assert.Equal(delay, OnDisk().HotkeyTriggerThresholdMs);
            Assert.Equal(delay, Loaded().HoldThresholdMs);
        }

        Assert.Equal(3, _saves);
        Assert.False(page.IsStatusOpen);
    }

    [Theory]
    [InlineData(1, 50)]
    [InlineData(-275, 50)]
    [InlineData(99999, 2000)]
    [InlineData(275.5, 276)]
    [InlineData(double.NaN, 300)]
    [InlineData(double.PositiveInfinity, 300)]
    public void An_out_of_range_delay_is_brought_into_range_and_a_cleared_one_keeps_the_saved_value(double entered, int expected)
    {
        _settings.Update(settings => settings with { HotkeyTriggerThresholdMs = 300 });
        var page = Loaded();

        page.SetHoldThreshold(entered);

        Assert.Equal(expected, page.HoldThresholdMs);
        Assert.Equal(expected, OnDisk().HotkeyTriggerThresholdMs);
    }

    [Fact]
    public void Filling_the_page_saves_nothing()
    {
        _settings.Update(settings => settings with { HotkeyTriggerThresholdMs = 700 });
        _saves = 0;
        var page = new ShortcutsPageViewModel(_settings);

        // The number field reports its markup value before the page has loaded, then the saved one.
        page.SetHoldThreshold(0);
        page.Load();
        page.SetHoldThreshold(page.HoldThresholdMs);
        page.SetHandsFreeEnabled(page.HandsFreeEnabled);
        page.SetPushToTalkEnabled(page.PushToTalkEnabled);
        page.SetRecordingMode(page.IsPressToToggle);

        Assert.Equal(0, _saves);
        Assert.Equal(700, OnDisk().HotkeyTriggerThresholdMs);
    }

    [Fact]
    public void An_edit_here_keeps_a_change_made_elsewhere_since_the_page_opened()
    {
        var page = Loaded();
        _settings.Update(settings => settings with { Theme = "light", SoundEnabled = !settings.SoundEnabled });
        var elsewhere = _settings.Load();

        page.SetHandsFreeEnabled(!page.HandsFreeEnabled);

        Assert.Equal("light", OnDisk().Theme);
        Assert.Equal(elsewhere.SoundEnabled, OnDisk().SoundEnabled);
        Assert.Equal(page.HandsFreeEnabled, OnDisk().EnableDoubleTapDictation);
    }

    [Fact]
    public void A_change_made_elsewhere_shows_without_saving_or_ending_a_capture()
    {
        var page = Loaded();
        page.BeginCapture();
        _settings.Update(settings => settings with { HotkeyTriggerThresholdMs = 450, EnableDoubleTapDictation = !settings.EnableDoubleTapDictation });
        _saves = 0;

        page.Refresh();

        Assert.Equal(450, page.HoldThresholdMs);
        Assert.Equal(_settings.Load().EnableDoubleTapDictation, page.HandsFreeEnabled);
        Assert.True(page.IsCapturingPush);
        Assert.Equal(0, _saves);
    }

    [Fact]
    public void An_unrelated_change_elsewhere_leaves_a_half_typed_delay_alone()
    {
        var page = Loaded();
        var raised = new List<string?>();
        page.PropertyChanged += (_, args) => raised.Add(args.PropertyName);
        _settings.Update(settings => settings with { Theme = "light" });

        page.Refresh();

        Assert.DoesNotContain(nameof(page.HoldThresholdMs), raised);
        Assert.DoesNotContain(nameof(page.HotkeyParts), raised);
    }

    [Fact]
    public void Press_to_toggle_is_refused_with_a_reason_until_the_shortcut_is_a_combination()
    {
        var page = Loaded();

        page.SetRecordingMode(pressToToggle: true);

        Assert.False(page.IsPressToToggle);
        Assert.True(page is { IsStatusOpen: true, IsStatusError: true });
        Assert.Equal(DictationRecordingModes.ToggleNeedsCombination, page.StatusMessage);
        Assert.Equal(0, _saves);

        _settings.Update(settings => settings with { Hotkey = "Ctrl+Shift+F9" });
        page.Refresh();
        page.SetRecordingMode(pressToToggle: true);

        Assert.True(page.IsPressToToggle);
        Assert.False(page.IsStatusOpen);
    }

    [Fact]
    public void A_shortcut_that_is_not_listening_stays_reported_until_it_works()
    {
        var failure = "Windows refused the hook.";
        var page = Loaded(reapplyHotkey: () => failure);
        page.SetHoldThreshold(400);

        page.ResetToDefaults();
        Assert.True(page is { IsStatusOpen: true, IsStatusError: true });
        Assert.Contains(failure, page.StatusMessage, StringComparison.Ordinal);

        // An unrelated edit that worked must not hide it.
        page.SetHandsFreeEnabled(!page.HandsFreeEnabled);
        Assert.True(page.IsStatusOpen);

        failure = null;
        page.SetHoldThreshold(400);
        page.ResetToDefaults();
        Assert.False(page.IsStatusOpen);
        Assert.Equal(250, OnDisk().HotkeyTriggerThresholdMs);
    }

    [Fact]
    public void A_meeting_shortcut_windows_refuses_is_turned_back_off_with_the_reason()
    {
        var page = Loaded(reapplyMeeting: () => _settings.Load().MeetingRecordingHotkeyEnabled ? "In use." : null);

        page.SetMeetingHotkeyEnabled(true);

        Assert.False(page.MeetingHotkeyEnabled);
        Assert.False(OnDisk().MeetingRecordingHotkeyEnabled);
        Assert.True(page is { IsStatusOpen: true, IsStatusError: true });
        Assert.Contains("In use.", page.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Rejected_meeting_hook_and_failed_rollback_report_both_errors()
    {
        FileStream? locked = null;
        var page = Loaded(reapplyMeeting: () =>
        {
            if (!_settings.Load().MeetingRecordingHotkeyEnabled) return null;
            locked = File.Open(_library.Profile.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.None);
            return "Registration refused.";
        });

        try { page.SetMeetingHotkeyEnabled(true); }
        finally { locked?.Dispose(); }

        Assert.True(page.MeetingHotkeyEnabled);
        Assert.True(OnDisk().MeetingRecordingHotkeyEnabled);
        Assert.True(page.IsStatusError && page.IsStatusOpen);
        Assert.Contains("Registration refused.", page.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("could not be saved", page.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("not listening", page.MeetingHotkeyDescription, StringComparison.Ordinal);
        page.SetHoldThreshold(300);
        Assert.True(page.IsStatusOpen);
        page.SetMeetingHotkeyEnabled(false);
        Assert.False(page.IsStatusOpen);
        Assert.False(page.MeetingHotkeyEnabled);
    }

    [Fact]
    public void An_edit_that_cannot_be_saved_shows_the_saved_value_and_why()
    {
        File.WriteAllText(_library.Profile.SettingsPath, "{ \"SchemaVersion\": 999 }");
        var page = Loaded();
        var saved = page.HoldThresholdMs;

        page.SetHoldThreshold(saved + 25);

        Assert.Equal(saved, page.HoldThresholdMs);
        Assert.True(page is { IsStatusOpen: true, IsStatusError: true });
        Assert.Contains("could not be saved", page.StatusMessage, StringComparison.Ordinal);
    }
}
