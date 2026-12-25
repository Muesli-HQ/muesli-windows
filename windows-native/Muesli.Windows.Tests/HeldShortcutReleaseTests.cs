using System.Reflection;
using System.Runtime.InteropServices;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class HeldShortcutReleaseTests
{
    private const int KeyDown = 0x100;
    private const int KeyUp = 0x101;
    private const int LetterA = 0x41;

    [Theory]
    [InlineData("F9", false, 1, 0)]
    [InlineData("Right Ctrl", false, 1, 0)]
    [InlineData("F9", true, 0, 1)]
    [InlineData("Right Ctrl", true, 0, 1)]
    public void AnotherKeyDuringTheHoldAlwaysEndsIt(string gesture, bool watchesOtherKeys, int releases, int otherKeys)
    {
        var (started, released, interrupted) = (0, 0, 0);
        var service = new GlobalHotkeyService();
        var parsed = HotkeyGestureParser.Parse(gesture);
        Set("_gesture", parsed);
        Set("_onDown", () => { started++; });
        Set("_onUp", () => { released++; });
        if (watchesOtherKeys) Set("_onOtherKey", () => { interrupted++; });
        if (HotkeyGestureParser.IsModifierOnly(parsed)) Set("_modifierHold", new ModifierHoldTracker(parsed.VirtualKey));

        Press(parsed.VirtualKey, KeyDown);
        Press(LetterA, KeyDown);
        Press(LetterA, KeyUp);
        Press(parsed.VirtualKey, KeyUp);

        Assert.Equal((1, releases, otherKeys), (started, released, interrupted));

        void Set(string field, object value) =>
            typeof(GlobalHotkeyService).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, value);

        void Press(int key, int message)
        {
            var data = Marshal.AllocHGlobal(32);
            try
            {
                Marshal.Copy(new byte[32], 0, data, 32);
                Marshal.WriteInt32(data, key);
                typeof(GlobalHotkeyService).GetMethod("HookCallback", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(service, [0, (IntPtr)message, data]);
            }
            finally { Marshal.FreeHGlobal(data); }
        }
    }
}
