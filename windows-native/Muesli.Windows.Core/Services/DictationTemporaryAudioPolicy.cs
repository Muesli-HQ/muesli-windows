using System.IO;

namespace Muesli.Windows.Services;

public static class DictationTemporaryAudioPolicy
{
    public const string SegmentPrefix = "dictation-tmp-";
    public const string MergedPrefix = "dictation-merged-";
    /// <summary>The one recording kept for the benchmark tool. Every dictation reuses this name.</summary>
    public const string LatestFileName = "last-dictation.wav";

    public static CaptureCleanupResult CleanupInterruptedFiles(string captureDirectory)
    {
        var directory = Path.GetFullPath(captureDirectory);
        if (!Directory.Exists(directory) || Persistence.LibraryFiles.MayBeBehindLink(directory))
        {
            return new CaptureCleanupResult(0, []);
        }

        var deleted = 0;
        var failed = new List<string>();
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
                     .Where(path => IsOwnedTemporaryPath(path, directory)))
        {
            try
            {
                File.Delete(path);
                deleted++;
            }
            catch
            {
                failed.Add(path);
            }
        }
        return new CaptureCleanupResult(deleted, failed);
    }

    /// <summary>Whether the name belongs to one dictation alone, so the file can be deleted at any later time.</summary>
    public static bool IsSingleCaptureFile(string path) =>
        Persistence.LibraryFiles.IsSingleDictationFileName(Path.GetFileName(path));

    public static bool IsOwnedTemporaryPath(string path, string captureDirectory)
    {
        var directory = Path.GetFullPath(captureDirectory);
        var fullPath = Path.GetFullPath(path);
        if (!string.Equals(Path.GetDirectoryName(fullPath), directory, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        // Includes a latest-dictation copy that was still being written.
        if (IsSingleCaptureFile(fullPath)) return true;
        if (!Path.GetExtension(fullPath).Equals(".wav", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var name = Path.GetFileName(fullPath);
        return name.StartsWith(SegmentPrefix, StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith(MergedPrefix, StringComparison.OrdinalIgnoreCase);
    }
}
