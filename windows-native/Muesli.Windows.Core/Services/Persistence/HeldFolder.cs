using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Muesli.Windows.Services.Persistence;

/// <summary>A folder that would be deleted from turned out to be reached through a link.</summary>
internal sealed class LinkedFolderException(string link) : IOException($"{link} is a link to another location.")
{
    public string Link { get; } = link;
}

/// <summary>
/// A folder kept open while files in it are deleted. As long as it is held, neither it nor any folder above
/// it can be renamed, removed or replaced by a link, so a path checked once keeps meaning the same place.
/// </summary>
internal sealed class HeldFolder : IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly bool _removable;

    private HeldFolder(string path, SafeFileHandle handle, bool removable)
    {
        FullName = path;
        _handle = handle;
        _removable = removable;
    }

    public string FullName { get; }

    /// <summary>
    /// Holds a folder, or returns null when there is none. Throws <see cref="LinkedFolderException"/> when it
    /// or a folder above it is a link: checked after it is held, so the answer cannot change any more.
    /// </summary>
    public static HeldFolder? Open(string path)
    {
        if (LibraryFiles.FindLink(path) is { } known) throw new LinkedFolderException(known);
        if (LibraryFiles.AttributesOf(path) is not { } attributes || !attributes.HasFlag(FileAttributes.Directory)) return null;

        // Without the right to remove it, or while another program uses it, it can still be emptied.
        var removable = true;
        var handle = Open(path, ListDirectory | ReadAttributes | DeleteAccess);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            removable = false;
            handle = Open(path, ListDirectory | ReadAttributes);
        }

        if (handle.IsInvalid)
        {
            var error = new Win32Exception(Marshal.GetLastPInvokeError());
            handle.Dispose();
            throw new IOException($"{path} could not be opened. {error.Message}", error);
        }

        var held = new HeldFolder(path, handle, removable);
        try
        {
            return LibraryFiles.FindLink(path) is { } link ? throw new LinkedFolderException(link) : held;
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Removes the folder if it is empty; Windows refuses otherwise. It goes when it is let go. This acts on
    /// the folder that is held, not on whatever its path leads to.
    /// </summary>
    public void RemoveIfEmpty()
    {
        const int fileDispositionInfo = 4;
        var remove = 1;
        if (_removable) SetFileInformationByHandle(_handle, fileDispositionInfo, ref remove, sizeof(int));
    }

    public void Dispose() => _handle.Dispose();

    private const uint ListDirectory = 0x1, ReadAttributes = 0x80, DeleteAccess = 0x10000;

    private static SafeFileHandle Open(string path, uint access)
    {
        // Not sharing deletion is what keeps the folder in place. A link is opened as itself.
        const uint shareReadWrite = 0x3, openExisting = 3, backupSemantics = 0x02000000, openLink = 0x00200000;
        return CreateFileW(path, access, shareReadWrite, IntPtr.Zero, openExisting, backupSemantics | openLink, IntPtr.Zero);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, ref int information, uint size);
}
