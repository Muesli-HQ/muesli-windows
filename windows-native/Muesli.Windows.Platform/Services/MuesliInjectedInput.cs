namespace Muesli.Windows.Services;

/// <summary>
/// Marks keyboard input Muesli itself sends (the paste chord and typed text) through
/// <c>KEYBDINPUT.dwExtraInfo</c>, so its own keyboard hook can let that input through. Without it, a
/// paste chord equal to the dictation shortcut (say both are Ctrl+Shift+V) would be swallowed by the
/// hook as a shortcut press: nothing pasted, and in Press to toggle mode a new recording started.
/// Input from other software, including UI tests that press the shortcut, carries no marker and is
/// handled as before.
/// </summary>
internal static class MuesliInjectedInput
{
    /// <summary>"MSLI" in ASCII; any value other apps are unlikely to use.</summary>
    public static readonly UIntPtr Marker = new(0x4D534C49);

    /// <summary>KBDLLHOOKSTRUCT.dwExtraInfo sits after four DWORDs on both x86 and x64.</summary>
    public const int HookExtraInfoOffset = 16;

    public static bool IsMarked(IntPtr hookStruct) =>
        hookStruct != IntPtr.Zero &&
        (nuint)System.Runtime.InteropServices.Marshal.ReadIntPtr(hookStruct, HookExtraInfoOffset) == Marker;
}
