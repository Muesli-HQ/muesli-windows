using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

/// <summary>Setup's shortcut picker: the drawn keyboard, the shortcut being built, and what may be saved.</summary>
public sealed class DictationShortcutTests
{
    private static readonly MuesliSettings Settings = new() { MeetingRecordingHotkey = "Ctrl+Shift+R", MeetingRecordingHotkeyEnabled = true };
    private static readonly IReadOnlyList<ShortcutKey> Keys = [.. ShortcutKeyboard.Rows().SelectMany(row => row)];

    private static ShortcutKey Key(string id) => Keys.Concat(ShortcutKeyboard.ExtendedFunctionKeys).Single(key => key.Id == id);

    [Fact]
    public void Every_drawn_row_ends_at_the_same_edge_and_every_key_has_its_own_id()
    {
        Assert.All(ShortcutKeyboard.Rows(), row => Assert.Equal(15, row.Sum(key => key.Width), 6));
        Assert.Equal(15, ShortcutKeyboard.ExtendedFunctionKeys.Sum(key => key.Width), 6);
        Assert.Distinct(Keys.Concat(ShortcutKeyboard.ExtendedFunctionKeys).Select(key => key.Id));
    }

    [Fact]
    public void Every_key_that_names_a_shortcut_sends_the_key_it_shows()
    {
        foreach (var key in Keys.Concat(ShortcutKeyboard.ExtendedFunctionKeys).Where(key => key.Gesture is not null))
            Assert.Equal(key.VirtualKey, HotkeyGestureParser.Parse(key.Gesture).VirtualKey);
    }

    [Fact]
    public void Keys_follow_the_windows_layout_and_not_the_us_one()
    {
        // AZERTY: the key at Q's place sends A, and the one beside L sends M.
        var azerty = ShortcutKeyboard.Rows(
            scanCode => scanCode switch { 0x10 => 'A', 0x1E => 'Q', 0x27 => 'M', _ => 0 },
            virtualKey => virtualKey == 0xBC ? ";" : null).SelectMany(row => row).ToDictionary(key => key.Id);

        Assert.Equal(("A", (int)'A', "A"), (azerty["KeyQ"].Label, azerty["KeyQ"].VirtualKey, azerty["KeyQ"].Gesture));
        Assert.Equal(("Q", "Q"), (azerty["KeyA"].Label, azerty["KeyA"].Gesture));
        Assert.Equal(("M", "M"), (azerty["Semicolon"].Label, azerty["Semicolon"].Gesture));
        Assert.Equal(";", azerty["Comma"].Label);
        Assert.Null(azerty["Comma"].Gesture);
        // An unknown key keeps its usual place.
        Assert.Equal("W", azerty["KeyW"].Gesture);
    }

    [Theory]
    [InlineData("F8", false)]
    [InlineData("F13", false)]
    [InlineData("Right Ctrl", false)]
    [InlineData("Right Alt", false)]
    [InlineData("Ctrl+Space", true)]
    [InlineData("Ctrl+Shift+D", true)]
    [InlineData("Ctrl+Alt+M", false)]
    [InlineData("Shift+F9", true)]
    [InlineData("Win+F9", true)]
    public void Shortcuts_dictation_can_take_are_accepted(string gesture, bool toggle) =>
        Assert.Null(DictationShortcutPolicy.Problem(gesture, toggle, Settings, _ => true));

    [Theory]
    [InlineData("Play", "can't use that key")]
    [InlineData("F25", "can't use that key")]
    [InlineData("", "can't use that key")]
    [InlineData("CapsLock", "used for typing")]
    [InlineData("Esc", "Escape is reserved")]
    [InlineData("Ctrl+Esc", "Escape is reserved")]
    [InlineData("D", "used for typing")]
    [InlineData("Space", "used for typing")]
    [InlineData("Shift+D", "used for typing")]
    [InlineData("Enter", "used for typing")]
    [InlineData("Ctrl+C", "Many apps use")]
    [InlineData("Ctrl+Enter", "Many apps use")]
    [InlineData("Alt+Left", "Many apps use")]
    [InlineData("Win+L", "Windows uses")]
    [InlineData("Win+Shift+S", "Windows uses")]
    [InlineData("Alt+Tab", "Windows uses")]
    [InlineData("Alt+F4", "Windows uses")]
    [InlineData("Alt+Space", "Windows uses")]
    [InlineData("Ctrl+Alt+Delete", "Windows uses")]
    [InlineData("Ctrl+Win+Right", "Windows uses")]
    [InlineData("Ctrl+Win+D", "Windows uses")]
    [InlineData("Ctrl+Shift+R", "meeting shortcut")]
    public void Reserved_and_conflicting_shortcuts_say_why(string gesture, string reason) =>
        Assert.Contains(reason, DictationShortcutPolicy.Problem(gesture, false, Settings, _ => true));

    [Fact]
    public void A_shortcut_another_app_has_is_refused_and_only_a_possible_one_is_asked_about()
    {
        Assert.Contains("Another app is already using F8", DictationShortcutPolicy.Problem("F8", false, Settings, _ => false));
        Assert.NotNull(DictationShortcutPolicy.Problem("Ctrl+C", false, Settings, _ => throw new InvalidOperationException("asked")));
        // With the meeting shortcut off, its keys are free.
        Assert.Null(DictationShortcutPolicy.Problem("Ctrl+Shift+R", false, Settings with { MeetingRecordingHotkeyEnabled = false }));
    }

    [Fact]
    public void A_shortcut_already_chosen_in_settings_can_be_kept_when_it_still_works()
    {
        Assert.Null(DictationShortcutPolicy.Problem("Ctrl+M", false, Settings, _ => true, inUse: true));
        Assert.Contains("meeting shortcut", DictationShortcutPolicy.Problem("Ctrl+Shift+R", false, Settings, _ => true, inUse: true));
        Assert.Contains("Another app", DictationShortcutPolicy.Problem("Ctrl+M", false, Settings, _ => false, inUse: true));
        Assert.Contains("Escape is reserved", DictationShortcutPolicy.Problem("Esc", false, Settings, _ => true, inUse: true));
    }

    [Theory]
    [InlineData("F8")]
    [InlineData("Right Ctrl")]
    public void A_toggle_needs_a_combination(string gesture) =>
        Assert.Equal(DictationRecordingModes.ToggleNeedsCombination, DictationShortcutPolicy.Problem(gesture, true, Settings));

    [Fact]
    public void One_click_chooses_a_hold_key()
    {
        var builder = Showing("F8", toggle: false);
        Assert.True(builder.IsSelected(Key("F8")));

        Assert.Equal("F9", builder.Press(Key("F9")));
        Assert.Equal("Right Ctrl", builder.Press(Key("RightCtrl")));
        Assert.True(builder.CanContinue);
    }

    [Fact]
    public void A_modifier_starts_a_combination_that_the_next_key_completes()
    {
        var builder = Showing("F8", toggle: false);

        Assert.Null(builder.Press(Key("LeftCtrl")));
        Assert.Null(builder.Press(Key("LeftShift")));
        Assert.Equal("Ctrl + Shift + …", builder.Display);
        Assert.False(builder.CanContinue);
        Assert.True(builder.IsSelected(Key("LeftCtrl")));
        Assert.False(builder.IsSelected(Key("F8")));
        // Only the keys that can finish it are offered.
        Assert.True(builder.CanPress(Key("KeyD"), Settings));
        Assert.False(builder.CanPress(Key("KeyR"), Settings));
        Assert.False(builder.CanPress(Key("Escape"), Settings));
        Assert.False(builder.CanPress(Key("Comma"), Settings));

        Assert.Equal("Ctrl+Shift+D", builder.Press(Key("KeyD")));
    }

    [Fact]
    public void Clicking_a_modifier_again_takes_it_back()
    {
        var builder = Showing("F8", toggle: false);
        builder.Press(Key("LeftCtrl"));
        builder.Press(Key("LeftCtrl"));

        Assert.True(builder.CanContinue);
        Assert.Equal("F8", builder.Display);
        Assert.False(builder.CanPress(Key("KeyD"), Settings));
    }

    [Fact]
    public void Choosing_toggle_with_a_single_key_waits_for_a_combination()
    {
        var builder = Showing("F8", toggle: false);

        Assert.False(builder.ChooseToggle(true));
        Assert.False(builder.CanContinue);
        Assert.False(builder.CanPress(Key("F9"), Settings));
        // The right Ctrl now starts the combination instead of being the shortcut.
        Assert.Null(builder.Press(Key("RightCtrl")));
        Assert.Equal("Ctrl+Space", builder.Press(Key("Space")));

        builder.Cancel();
        Assert.False(builder.Toggle);
        Assert.True(builder.CanContinue);
    }

    [Fact]
    public void Choosing_toggle_with_a_combination_can_be_saved_at_once()
    {
        var builder = Showing("Ctrl+Shift+D", toggle: false);
        Assert.True(builder.ChooseToggle(true));
        Assert.True(builder.ChooseToggle(false));
    }

    [Fact]
    public void Recording_lights_the_keys_that_are_down_and_ignores_clicks()
    {
        var builder = Showing("F8", toggle: false);
        var rightCtrl = new RecorderKey(0x11, true, 0x1D, false);
        builder.PhysicalKey(rightCtrl, down: true);
        Assert.False(builder.IsHeld(Key("RightCtrl")));

        builder.StartRecording();
        builder.PhysicalKey(rightCtrl, down: true);
        Assert.True(builder.IsHeld(Key("RightCtrl")));
        Assert.False(builder.IsHeld(Key("LeftCtrl")));
        Assert.Null(builder.Press(Key("F9")));
        Assert.False(builder.CanPress(Key("F9"), Settings));
        Assert.False(builder.CanContinue);

        builder.PhysicalKey(rightCtrl, down: false);
        Assert.False(builder.IsHeld(Key("RightCtrl")));
        builder.StopRecording();
        Assert.True(builder.CanContinue);
    }

    [Fact]
    public void A_saved_shortcut_keeps_its_mode_with_it()
    {
        var saved = Settings with { Hotkey = "F8" };
        Assert.Null(DictationShortcutPolicy.Apply("Ctrl+Space", DictationRecordingModes.PressToToggle, change => saved = change(saved), () => null));
        Assert.Equal(("Ctrl+Space", DictationRecordingModes.PressToToggle), (saved.Hotkey, saved.DictationRecordingMode));
    }

    [Fact]
    public void A_shortcut_windows_refuses_leaves_the_working_one_saved_and_listening()
    {
        var saved = Settings with { Hotkey = "Ctrl+Space", DictationRecordingMode = DictationRecordingModes.PressToToggle };
        var listened = new List<string>();
        var failure = DictationShortcutPolicy.Apply("F9", DictationRecordingModes.HoldToTalk, change => saved = change(saved), () =>
        {
            listened.Add(saved.Hotkey);
            return saved.Hotkey == "F9" ? "refused" : null;
        });

        Assert.Equal("refused", failure);
        Assert.Equal(("Ctrl+Space", DictationRecordingModes.PressToToggle), (saved.Hotkey, saved.DictationRecordingMode));
        Assert.Equal(["F9", "Ctrl+Space"], listened);
    }

    [Fact]
    public void A_listener_that_throws_also_restores_the_working_shortcut()
    {
        var saved = Settings with { Hotkey = "F8" };
        Assert.Throws<InvalidOperationException>(() => DictationShortcutPolicy.Apply(
            "F9", DictationRecordingModes.HoldToTalk, change => saved = change(saved),
            () => saved.Hotkey == "F9" ? throw new InvalidOperationException() : null));
        Assert.Equal("F8", saved.Hotkey);
    }

    private static DictationShortcutBuilder Showing(string shortcut, bool toggle)
    {
        var builder = new DictationShortcutBuilder();
        builder.Show(shortcut, toggle);
        return builder;
    }
}
