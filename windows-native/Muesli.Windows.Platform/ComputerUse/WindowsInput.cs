using System.Runtime.InteropServices;
using Muesli.Windows.Services;

namespace Muesli.Windows.ComputerUse;

/// <summary>Synthetic mouse, keyboard and clipboard input. Coordinates are physical screen pixels.</summary>
public static class WindowsInput
{
    public static void Click(double x, double y, long window, string button = "left", int clicks = 1)
    {
        MoveTo(x, y);
        var (down, up) = button.ToLowerInvariant() switch
        {
            "right" or "r" => (MouseRightDown, MouseRightUp),
            "middle" or "m" => (MouseMiddleDown, MouseMiddleUp),
            _ => (MouseLeftDown, MouseLeftUp),
        };
        for (var click = 0; click < Math.Clamp(clicks, 1, 3); click++)
        {
            RequireInFront(window);
            Send(Mouse(down), Mouse(up));
            Thread.Sleep(40);
        }
    }

    /// <summary>A zero-distance mouse move: counts as user input without any visible effect.</summary>
    public static void NudgeMouse() => Send(Mouse(MouseMove));

    public static void MoveTo(double x, double y)
    {
        SetCursorPos((int)Math.Round(x), (int)Math.Round(y));
        Thread.Sleep(30);
    }

    /// <summary>Scrolls at a point. <paramref name="notches"/> is positive for down/right.</summary>
    public static void Scroll(double x, double y, long window, int notches, bool horizontal)
    {
        MoveTo(x, y);
        RequireInFront(window);
        var flag = horizontal ? MouseHWheel : MouseWheel;
        // Wheel delta: positive scrolls up (vertical) or right (horizontal).
        var delta = horizontal ? notches * 120 : -notches * 120;
        Send(Mouse(flag, unchecked((uint)delta)));
        Thread.Sleep(80);
    }

    public static void Drag(double fromX, double fromY, double toX, double toY, long window)
    {
        MoveTo(fromX, fromY);
        RequireInFront(window);
        Send(Mouse(MouseLeftDown));
        const int steps = 12;
        for (var step = 1; step <= steps; step++)
        {
            SetCursorPos((int)Math.Round(fromX + (toX - fromX) * step / steps), (int)Math.Round(fromY + (toY - fromY) * step / steps));
            Send(Mouse(MouseMove));
            Thread.Sleep(15);
        }
        Send(Mouse(MouseLeftUp));
    }

    /// <summary>Presses a chord such as Ctrl+Shift+T: modifiers down in order, key, then release in reverse.</summary>
    public static void PressChord(IReadOnlyList<ushort> keys, long window)
    {
        RequireInFront(window);
        var inputs = keys.Select(key => Key(key, down: true)).Concat(keys.Reverse().Select(key => Key(key, down: false))).ToArray();
        Send(inputs);
        Thread.Sleep(60);
    }

    /// <summary>
    /// Types literal text as Unicode key packets, so case and symbols never depend on the Shift
    /// state (modern apps read Shift when they handle a key, which races a fast burst). Windows
    /// keeps one packet slot per thread, so after each character this waits for the app's UI
    /// thread to catch up; otherwise a busy app reads every queued packet as the last one.
    /// Newlines and tabs become Enter and Tab.
    /// </summary>
    public static void TypeText(string text, long window, CancellationToken cancellationToken) =>
        TypeText(text, () => GetForegroundWindow().ToInt64() == window, SendTyped, pauseMs => WaitForApp(new IntPtr(window), pauseMs), cancellationToken);

    internal static void TypeText(string text, Func<bool> isInFront, Action<string> send, Action<int> waitForApp, CancellationToken cancellationToken)
    {
        for (var index = 0; index < text.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (text[index] == '\r') continue;
            if (!isInFront()) throw new CuaWindowLostException();
            var length = char.IsHighSurrogate(text[index]) && index + 1 < text.Length ? 2 : 1;
            var typed = text.Substring(index, length);
            index += length - 1;
            send(typed);
            waitForApp(typed is "\n" or "\t" ? 25 : 4);
        }
    }

    private static void SendTyped(string typed)
    {
        if (typed is "\n" or "\t")
        {
            var key = typed == "\n" ? CuaKeys.Enter : CuaKeys.Tab;
            Send(Key(key, true), Key(key, false));
            return;
        }
        Send(typed.SelectMany(character => new[] { UnicodeKey(character, true), UnicodeKey(character, false) }).ToArray());
    }

    private static void RequireInFront(long window)
    {
        if (GetForegroundWindow().ToInt64() != window) throw new CuaWindowLostException();
    }

    /// <summary>Returns once the window's UI thread is pumping messages again, plus a short pause
    /// for the queued key to be handled.</summary>
    private static void WaitForApp(IntPtr window, int pauseMs)
    {
        SendMessageTimeoutW(window, 0 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero, 0x2 /* SMTO_ABORTIFHUNG */, 250, out _);
        Thread.Sleep(pauseMs);
    }

    /// <summary>
    /// Pastes text through the clipboard and then restores the user's clipboard text or image. macOS f5d21107 and
    /// 784e1a47: Muesli owns the clipboard from its write (the sequence number right after it) until the restore.
    /// Losing it first (another app wrote) is reported as <see cref="ClipboardOwnershipLostException"/>, separately
    /// from a failed shortcut, and nothing is pasted or restored over the other app's data.
    /// </summary>
    public static void PasteText(string text, long window)
    {
        var (saved, owned) = Sta.Run(() =>
        {
            var previous = ReadClipboard(CfUnicodeText) ?? ReadClipboard(CfDib);
            SetClipboardText(text);
            return (previous, FocusedTextSelection.ClipboardSequence);
        });
        if (FocusedTextSelection.ClipboardSequence != owned) throw new ClipboardOwnershipLostException();
        try
        {
            PressChord([CuaKeys.Control, (ushort)'V'], window);
            WaitForApp(new IntPtr(window), 400);
        }
        finally
        {
            if (FocusedTextSelection.ClipboardSequence == owned)
                Sta.Run(() =>
                {
                    WriteClipboard(saved);
                    return true;
                });
        }
    }

    private const uint CfDib = 8, CfUnicodeText = 13;

    private sealed record ClipboardItem(uint Format, byte[] Data);

    private static void OpenClipboardWithRetry()
    {
        for (var attempt = 0; !OpenClipboard(IntPtr.Zero); attempt++)
        {
            if (attempt >= 10) throw new ExternalException("The clipboard is in use by another app.");
            Thread.Sleep(50);
        }
    }

    private static ClipboardItem? ReadClipboard(uint format)
    {
        OpenClipboardWithRetry();
        try
        {
            var memory = GetClipboardData(format);
            if (memory == IntPtr.Zero) return null;
            var pointer = GlobalLock(memory);
            if (pointer == IntPtr.Zero) return null;
            try
            {
                var data = new byte[(long)GlobalSize(memory)];
                Marshal.Copy(pointer, data, 0, data.Length);
                return new ClipboardItem(format, data);
            }
            finally { GlobalUnlock(memory); }
        }
        finally { CloseClipboard(); }
    }

    /// <summary>
    /// Puts only CF_UNICODETEXT on the clipboard (Windows synthesizes the other text formats on
    /// demand). WinForms also stores an eager ANSI copy, which some apps intermittently paste as
    /// "?" for non-Latin characters. The extra formats keep the text out of clipboard history.
    /// </summary>
    private static void SetClipboardText(string text) =>
        WriteClipboard(new ClipboardItem(CfUnicodeText, System.Text.Encoding.Unicode.GetBytes(text + '\0')));

    private static void WriteClipboard(ClipboardItem? item)
    {
        OpenClipboardWithRetry();
        try
        {
            EmptyClipboard();
            if (item is null) return;
            var memory = GlobalAlloc(0x2 /* GMEM_MOVEABLE */, (UIntPtr)item.Data.Length);
            Marshal.Copy(item.Data, 0, GlobalLock(memory), item.Data.Length);
            GlobalUnlock(memory);
            if (SetClipboardData(item.Format, memory) == IntPtr.Zero) throw new ExternalException("Could not set the clipboard.");
            foreach (var format in new[] { "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
            {
                var flag = GlobalAlloc(0x2, (UIntPtr)4); // DWORD 0 = "no" for the history formats.
                Marshal.WriteInt32(GlobalLock(flag), 0);
                GlobalUnlock(flag);
                SetClipboardData(RegisterClipboardFormatW(format), flag);
            }
        }
        finally { CloseClipboard(); }
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr memory);
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr memory);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr memory);

    // ---- SendInput ----

    private const uint MouseMove = 0x0001, MouseLeftDown = 0x0002, MouseLeftUp = 0x0004, MouseRightDown = 0x0008,
        MouseRightUp = 0x0010, MouseMiddleDown = 0x0020, MouseMiddleUp = 0x0040, MouseWheel = 0x0800, MouseHWheel = 0x01000;
    private const uint KeyUp = 0x0002, KeyUnicode = 0x0004, KeyExtended = 0x0001;

    private static Input Mouse(uint flags, uint data = 0) =>
        new() { Type = 0, Union = new InputUnion { Mouse = new MouseInput { Flags = flags, Data = data } } };

    private static Input Key(ushort vk, bool down) =>
        new()
        {
            Type = 1,
            Union = new InputUnion { Keyboard = new KeyboardInput
            {
                VirtualKey = vk,
                ScanCode = (ushort)MapVirtualKeyW(vk, 0),
                Flags = (down ? 0 : KeyUp) | (IsExtended(vk) ? KeyExtended : 0),
                ExtraInfo = MuesliInjectedInput.Marker,
            } },
        };

    private static Input UnicodeKey(char character, bool down) =>
        new() { Type = 1, Union = new InputUnion { Keyboard = new KeyboardInput { ScanCode = character, Flags = KeyUnicode | (down ? 0 : KeyUp), ExtraInfo = MuesliInjectedInput.Marker } } };

    /// <summary>Navigation keys need the extended flag or they arrive as numpad keys.</summary>
    private static bool IsExtended(ushort vk) => vk is >= 0x21 and <= 0x28 or 0x2D or 0x2E or 0x5D or 0x6F;

    private static void Send(params Input[] inputs)
    {
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length)
            throw new InvalidOperationException("Windows blocked the input (a higher-privilege window may be in front).");
    }

    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputUnion Union; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public MouseInput Mouse; [FieldOffset(0)] public KeyboardInput Keyboard; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X, Y; public uint Data, Flags, Time; public IntPtr ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput { public ushort VirtualKey, ScanCode; public uint Flags, Time; public UIntPtr ExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint code, uint mapType);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);
}

/// <summary>Runs a function on a short-lived STA thread (clipboard and shell COM need one).</summary>
public static class Sta
{
    public static T Run<T>(Func<T> function)
    {
        T result = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { result = function(); }
            catch (Exception exception) { error = exception; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new InvalidOperationException(error.Message, error);
        return result;
    }
}
