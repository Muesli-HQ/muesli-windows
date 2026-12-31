using System.Runtime.InteropServices;

namespace Muesli.Windows.Services;

/// <summary>What the character keys mean in the user's current Windows keyboard layout.</summary>
public static class KeyboardLayoutKeys
{
    private const uint ScanCodeToVirtualKey = 1, VirtualKeyToCharacter = 2;

    /// <summary>The virtual key sent by the key at a scan code, or 0.</summary>
    public static int VirtualKey(int scanCode) => (int)MapVirtualKey((uint)scanCode, ScanCodeToVirtualKey);

    /// <summary>The character printed on a key, or null.</summary>
    public static string? Label(int virtualKey)
    {
        // The top bit only marks an accent key that waits for the next letter.
        var character = MapVirtualKey((uint)virtualKey, VirtualKeyToCharacter) & 0xFFFF;
        return character == 0 ? null : ((char)character).ToString();
    }

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static extern uint MapVirtualKey(uint code, uint mapType);
}
