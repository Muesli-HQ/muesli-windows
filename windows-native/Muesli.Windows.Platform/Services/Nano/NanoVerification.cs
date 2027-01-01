using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Muesli.Windows.Services;

/// <summary>
/// A user-local receipt for the exact GGUF that was hashed. FileShare.Read prevents writers
/// and replacement between validation and mapping. An unsupported volume always takes the
/// full verification path. A receipt never travels with a downloaded model.
/// </summary>
internal static class NanoVerification
{
    private const long Size = NanoModelPack.Bytes;
    private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("Muesli.Windows/Nano/v1/" + NanoGgml.Sha256);

    internal static FileStream Open(string file) =>
        new(file, FileMode.Open, FileAccess.Read, FileShare.Read);

    internal static string DefaultReceipt
    {
        get
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return root.Length == 0 ? "" : Path.Combine(root, "Muesli", "Verified", NanoGgml.Sha256 + ".v1");
        }
    }

    // Return true only when an unchanged, previously verified file was reused.
    internal static bool Verify(FileStream input, string receipt, bool force = false)
    {
        if (input.Length != Size) throw new InvalidDataException("Unexpected Nano GGUF size.");
        byte[]? id = receipt.Length == 0 ? null : Identity(input.SafeFileHandle);
        if (id is not null && !force && Matches(receipt, id)) return true;

        input.Position = 0;
        if (Convert.ToHexString(SHA256.HashData(input)) != NanoGgml.Sha256)
            throw new InvalidDataException("Expected the verified Cohere Nano Q4_K_M GGUF.");

        if (id is not null && id.AsSpan().SequenceEqual(Identity(input.SafeFileHandle)))
            Save(receipt, id);
        return false;
    }

    private static bool CacheUnavailable(Exception e) =>
        e is IOException or UnauthorizedAccessException or CryptographicException or PlatformNotSupportedException;

    private static bool Matches(string receipt, byte[] identity)
    {
        try
        {
            using var file = Open(receipt);
            if (file.Length is <= 0 or > 4096) return false;
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            var stamp = ProtectedData.Unprotect(bytes, Purpose, DataProtectionScope.CurrentUser);
            return stamp.AsSpan().SequenceEqual(identity);
        }
        catch (Exception e) when (CacheUnavailable(e)) { return false; }
    }

    private static void Save(string receipt, byte[] identity)
    {
        string temp = receipt + "." + Guid.NewGuid().ToString("N");
        try
        {
            var data = ProtectedData.Protect(identity, Purpose, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(Path.GetDirectoryName(receipt)!);
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(data);
            File.Move(temp, receipt, overwrite: true);
        }
        catch (Exception e) when (CacheUnavailable(e))
        {
            // Verification succeeded. An unavailable cache only affects the next load.
            try { File.Delete(temp); }
            catch (Exception cleanup) when (CacheUnavailable(cleanup)) { }
        }
    }

    // Inspect the open file, never a second lookup by path. Named streams share file IDs.
    // Require a local volume GUID path and the unnamed data stream.
    private static unsafe byte[]? Identity(SafeFileHandle file)
    {
        char* path = stackalloc char[1024];
        uint n = GetFinalPathNameByHandleW(file, path, 1024, 1 /* VOLUME_NAME_GUID */);
        if (n is 0 or >= 1024) return null;
        var name = new ReadOnlySpan<char>(path, (int)n);
        if (!name.StartsWith(@"\\?\Volume{") || name.Contains(':')) return null;

        const int FileBasicInfo = 0, FileIdInfo = 18;
        const uint ReadFileUsnData = 0x000900EB;
        long* basic = stackalloc long[5];
        ulong* id = stackalloc ulong[3];
        byte* record = stackalloc byte[1024];
        if (!GetFileInformationByHandleEx(file, FileBasicInfo, basic, 40) ||
            !GetFileInformationByHandleEx(file, FileIdInfo, id, 24) ||
            !DeviceIoControl(file, ReadFileUsnData, null, 0, record, 1024, out uint bytes, null) ||
            bytes < 48 || *(uint*)record > bytes || *(uint*)record < 48) return null;

        long usn = *(ushort*)(record + 4) switch
        {
            2 => *(long*)(record + 24),
            3 => *(long*)(record + 40),
            _ => 0
        };
        if (usn <= 0 || id[0] == 0 || (id[1] | id[2]) == 0 || basic[3] <= 0) return null;
        // Volume serial, 128-bit file ID, creation, last write, change time, USN.
        // Omit last access time, which can change on a read.
        return Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"{id[0]}:{id[1]}:{id[2]}:{basic[0]}:{basic[2]}:{basic[3]}:{usn}:{Size}"));
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern unsafe uint GetFinalPathNameByHandleW(SafeFileHandle file, char* path, uint size, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern unsafe bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, void* data, int length);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern unsafe bool DeviceIoControl(SafeFileHandle file, uint code, void* input, int inputBytes,
        void* output, int outputBytes, out uint returned, void* overlapped);
}
