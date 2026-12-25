using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class GlobalShortcutPolicyTests
{
    [Theory]
    [InlineData("A")]
    [InlineData("7")]
    [InlineData("Space")]
    [InlineData("Enter")]
    [InlineData("Left")]
    [InlineData("Home")]
    [InlineData("Shift+A")]
    [InlineData("Shift+Space")]
    [InlineData("Ctrl+C")]
    [InlineData("Ctrl+V")]
    [InlineData("Ctrl+Home")]
    [InlineData("Ctrl+Shift+Enter")]
    [InlineData("Alt+Tab")]
    [InlineData("Ctrl+Alt+Delete")]
    [InlineData("Escape")]
    [InlineData("Ctrl+Shift+Escape")]
    public void KeysThatPeopleTypeWithAreRefused(string gesture) => Assert.False(Allows(gesture));

    [Theory]
    [InlineData("F8")]
    [InlineData("F24")]
    [InlineData("Shift+F5")]
    [InlineData("Right Ctrl")]
    [InlineData("Right Alt")]
    [InlineData("Right Shift")]
    [InlineData("Right Win")]
    [InlineData("Ctrl+Space")]
    [InlineData("Ctrl+1")]
    [InlineData("Ctrl+Up")]
    [InlineData("Ctrl+Shift+R")]
    [InlineData("Ctrl+Alt+M")]
    [InlineData("Alt+Space")]
    [InlineData("Win+J")]
    [InlineData("Win+Shift+F9")]
    public void KeysThatDoNotTypeAreAccepted(string gesture) => Assert.True(Allows(gesture));

    [Fact]
    public void EveryDefaultShortcutIsAccepted()
    {
        var defaults = new MuesliSettings();

        Assert.All([defaults.Hotkey, defaults.QuillHotkey, defaults.MeetingRecordingHotkey, defaults.ComputerUseHotkey],
            gesture => Assert.True(Allows(gesture)));
    }

    [Theory]
    [InlineData("A")]
    [InlineData("Ctrl+D")]
    [InlineData("Shift+M")]
    public void AShortcutSavedUnderTheOldRulesStaysAsItIs(string gesture)
    {
        var directory = Directory.CreateTempSubdirectory("muesli-saved-shortcut-");
        try
        {
            var store = new SettingsStore(Path.Combine(directory.FullName, "windows-settings.json"), new InMemorySecretStore());
            store.Save(new MuesliSettings { Hotkey = gesture, QuillHotkey = gesture });
            var loaded = store.Load();

            Assert.Equal(gesture, loaded.Hotkey);
            Assert.Equal(gesture, loaded.QuillHotkey);
            Assert.Equal(gesture, HotkeyGestureParser.Parse(loaded.Hotkey).DisplayName);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ASavedMeetingShortcutWithShiftAloneCanStillBeTurnedOn() =>
        Assert.Null(MeetingRecordingShortcut.Problem("Shift+M", "F8"));

    private static bool Allows(string gesture) => GlobalShortcutPolicy.Allows(HotkeyGestureParser.Parse(gesture));
}
