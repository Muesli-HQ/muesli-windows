using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class MeetingRecordingShortcutTests
{
    [Theory]
    [InlineData("Ctrl+Shift+R")]
    [InlineData("Ctrl+Alt+M")]
    [InlineData("Win+Shift+F9")]
    public void AModifierPlusKeyThatDictationDoesNotUseIsAccepted(string gesture)
    {
        Assert.Null(MeetingRecordingShortcut.Problem(gesture, "Right Ctrl"));
    }

    [Theory]
    [InlineData("F8")]
    [InlineData("Right Ctrl")]
    [InlineData("R")]
    public void ALoneKeyIsRefusedBecauseItWouldStartCaptureOnOrdinaryTyping(string gesture)
    {
        Assert.Equal(MeetingRecordingShortcut.NeedsCombination, MeetingRecordingShortcut.Problem(gesture, "F9"));
    }

    [Fact]
    public void TheDictationShortcutCannotAlsoBeTheMeetingShortcut()
    {
        Assert.Contains("dictation shortcut", MeetingRecordingShortcut.Problem("Ctrl+Shift+D", "Ctrl+Shift+D"), StringComparison.Ordinal);
        Assert.Contains("dictation shortcut", MeetingRecordingShortcut.Problem("shift+ctrl+d", "Ctrl+Shift+D"), StringComparison.Ordinal);
    }

    [Fact]
    public void ADictationShortcutOnlyCollidesWithAMeetingShortcutThatIsOn()
    {
        var on = new MuesliSettings { MeetingRecordingHotkeyEnabled = true, MeetingRecordingHotkey = "Ctrl+Shift+R" };

        Assert.True(MeetingRecordingShortcut.TakesMeetingShortcut("Ctrl+Shift+R", on));
        Assert.False(MeetingRecordingShortcut.TakesMeetingShortcut("Ctrl+Shift+D", on));
        Assert.False(MeetingRecordingShortcut.TakesMeetingShortcut("Ctrl+Shift+R", on with { MeetingRecordingHotkeyEnabled = false }));
    }

    [Fact]
    public void ASettingsFileWithoutTheShortcutLoadsItOffWithTheMacDefault()
    {
        var directory = Directory.CreateTempSubdirectory("muesli-meeting-shortcut-");
        try
        {
            var path = Path.Combine(directory.FullName, "windows-settings.json");
            File.WriteAllText(path, """{"SchemaVersion":13,"Hotkey":"F8"}""");
            var loaded = new SettingsStore(path, new InMemorySecretStore()).Load();
            Assert.False(loaded.MeetingRecordingHotkeyEnabled);
            Assert.Equal("Ctrl+Shift+R", loaded.MeetingRecordingHotkey);

            File.WriteAllText(path, """{"SchemaVersion":13,"MeetingRecordingHotkey":null}""");
            Assert.Equal("Ctrl+Shift+R", new SettingsStore(path, new InMemorySecretStore()).Load().MeetingRecordingHotkey);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
