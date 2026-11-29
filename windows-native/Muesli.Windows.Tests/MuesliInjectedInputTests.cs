using System.Runtime.InteropServices;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

/// <summary>Muesli's own paste keystrokes are output, never a press of its dictation shortcut.</summary>
public sealed class MuesliInjectedInputTests
{
    [Fact]
    public void The_hook_recognises_only_input_carrying_the_marker()
    {
        var hookStruct = Marshal.AllocHGlobal(32);
        try
        {
            // KBDLLHOOKSTRUCT: vkCode, scanCode, flags, time (four DWORDs), then dwExtraInfo.
            Marshal.WriteInt32(hookStruct, 0, 0x56);
            Marshal.WriteIntPtr(hookStruct, MuesliInjectedInput.HookExtraInfoOffset, (IntPtr)(nint)(nuint)MuesliInjectedInput.Marker);
            Assert.True(MuesliInjectedInput.IsMarked(hookStruct));

            // A user's key, or a UI test pressing the shortcut, carries no marker.
            Marshal.WriteIntPtr(hookStruct, MuesliInjectedInput.HookExtraInfoOffset, IntPtr.Zero);
            Assert.False(MuesliInjectedInput.IsMarked(hookStruct));
        }
        finally
        {
            Marshal.FreeHGlobal(hookStruct);
        }
    }

    [Fact]
    public void Paste_input_is_marked_and_the_settings_schema_was_bumped()
    {
        var adapters = File.ReadAllText(TestRepositoryLayout.Combine("windows-native", "Muesli.Windows.Platform", "Services", "ActiveAppPasteWindowsAdapters.cs"));
        Assert.DoesNotContain("ExtraInfo = UIntPtr.Zero", adapters, StringComparison.Ordinal);
        Assert.Contains("ExtraInfo = MuesliInjectedInput.Marker", adapters, StringComparison.Ordinal);
        Assert.True(MuesliSettings.CurrentSchemaVersion >= 12);
    }
}
