using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Muesli.Windows.Services;

/// <summary>
/// Where Windows really keeps a file. A packaged app sees one AppData folder, but files it creates
/// there are stored in the package's own folder. That is invisible inside the app and matters as soon
/// as a path is given to another program, such as File Explorer, which only sees the real location.
/// </summary>
public static class PhysicalPath
{
    /// <summary>The stored location of an existing file or folder, or the path itself when it is no different or cannot be told.</summary>
    public static string Of(string path)
    {
        if (!OperatingSystem.IsWindows()) return path;
        const uint shareAll = 0x7, openExisting = 3, backupSemantics = 0x02000000;
        using var handle = CreateFileW(path, 0, shareAll, IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) return path;
        var buffer = new StringBuilder(1024);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity) return path;
        var final = buffer.ToString();
        const string longPrefix = @"\\?\", uncPrefix = @"\\?\UNC\";
        return final.StartsWith(uncPrefix, StringComparison.Ordinal) ? @"\\" + final[uncPrefix.Length..]
            : final.StartsWith(longPrefix, StringComparison.Ordinal) ? final[longPrefix.Length..]
            : final;
    }

    /// <summary>
    /// The folder a file is stored in. Ask with a file the app wrote: the folder alone can exist in both
    /// places, and then its own location says nothing about where new files went.
    /// </summary>
    public static string FolderOf(string filePath) => Path.GetDirectoryName(Of(filePath)) ?? filePath;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);
}
