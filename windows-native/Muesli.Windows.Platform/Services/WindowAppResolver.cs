using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Muesli.Windows.Services;

/// <summary>
/// Finds the app that owns a window: the process's executable, named from its version resource.
/// Uses the limited query right, which works for elevated and other users' processes too, and never
/// reads the window title, which can name a private document.
/// </summary>
public static class WindowAppResolver
{
    public static DictationApp? Resolve(IntPtr window)
    {
        if (window == IntPtr.Zero) return null;
        try
        {
            var root = GetAncestor(window, GaRoot);
            if (root == IntPtr.Zero) root = window;
            var path = ExecutablePath(ProcessId(root));
            // Store apps (Calculator, Photos, WhatsApp) are hosted by ApplicationFrameHost; the app
            // itself owns a child window. A host whose app cannot be found (a protected app, or one
            // that has just closed) names no app: the host is not what received the text, and every
            // such app would otherwise share its name and icon.
            if (IsFrameHost(path)) path = HostedAppPath(root);
            if (path is null) return null;
            var version = TryVersionInfo(path);
            return DictationApps.FromExecutable(path, version?.FileDescription, version?.ProductName);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static bool IsFrameHost(string? path) =>
        string.Equals(DictationApps.NormalizeId(path), "applicationframehost", StringComparison.Ordinal);

    private static string? HostedAppPath(IntPtr frame)
    {
        var hostPid = ProcessId(frame);
        string? found = null;
        EnumChildWindows(frame, (child, _) =>
        {
            var pid = ProcessId(child);
            if (pid == 0 || pid == hostPid) return true;
            found = ExecutablePath(pid);
            return found is null;
        }, IntPtr.Zero);
        return found;
    }

    private static uint ProcessId(IntPtr window)
    {
        _ = GetWindowThreadProcessId(window, out var pid);
        return pid;
    }

    private static string? ExecutablePath(uint processId)
    {
        if (processId == 0) return null;
        var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process == IntPtr.Zero) return null;
        try
        {
            var buffer = new StringBuilder(1024);
            var size = buffer.Capacity;
            return QueryFullProcessImageName(process, 0, buffer, ref size) ? buffer.ToString(0, size) : null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    private static FileVersionInfo? TryVersionInfo(string path)
    {
        try { return FileVersionInfo.GetVersionInfo(path); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { return null; }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint GaRoot = 2;

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr parameter);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
