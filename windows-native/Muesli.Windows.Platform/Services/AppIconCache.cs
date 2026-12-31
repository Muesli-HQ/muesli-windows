using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace Muesli.Windows.Services;

/// <summary>
/// Keeps one PNG icon per receiving app, named by its app id, so a dictation row can show the app it
/// was pasted into without finding the program again. An icon is saved the first time a dictation
/// goes to that app and refreshed after a month, which picks up an app's new icon after an update.
/// The icon stays after the app is uninstalled, like the dictations that name it, and goes when the
/// last of them is deleted.
/// <para>
/// Publishing an icon and pruning take one lock, and an icon is published only if
/// <paramref name="isAppInUse"/> still holds under it. Whatever the order of a save and a deletion,
/// no icon is left for an app no dictation names.
/// </para>
/// </summary>
public sealed class AppIconCache(string directory, Func<string, bool>? isAppInUse = null)
{
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromDays(30);
    private readonly Lock _gate = new();

    /// <summary>The icon of a Store app comes from its package logo, chosen for this size.</summary>
    private const int IconSize = 48;

    public string Directory { get; } = directory;

    /// <summary>Where the icon for an app id lives, or null for an id that is not a plain file name.</summary>
    public string? PathFor(string? appId)
    {
        if (DictationApps.NormalizeId(appId) is not { } id || id != appId) return null;
        if (id is "." or ".." || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        return Path.Combine(Directory, id + ".png");
    }

    /// <summary>
    /// Saves the app's icon unless a recent one is already kept. Returns true when a new file was
    /// written. Never throws: a missing icon only leaves the row without one.
    /// </summary>
    public bool Save(DictationApp app)
    {
        if (PathFor(app.Id) is not { } destination || string.IsNullOrWhiteSpace(app.ExecutablePath)) return false;
        try
        {
            if (File.Exists(destination) && DateTime.UtcNow - File.GetLastWriteTimeUtc(destination) < RefreshAfter)
                return false;
            System.IO.Directory.CreateDirectory(Directory);
            var temporary = destination + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                if (!WriteIcon(app.ExecutablePath, temporary)) return false;
                // A copied package logo keeps the logo's own date, which would make it look stale
                // and be copied again on every dictation; the refresh is timed from when it was kept.
                File.SetLastWriteTimeUtc(temporary, DateTime.UtcNow);
                lock (_gate)
                {
                    // The dictation that asked for this icon may have been deleted while it was read.
                    if (isAppInUse is not null && !isAppInUse(app.Id)) return false;
                    File.Move(temporary, destination, overwrite: true);
                }
                return true;
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>
    /// Deletes the icon of every app no remaining dictation names. Returns how many were deleted.
    /// The ids are read under the publishing lock, after the deletion that called this, so an icon
    /// published before it is judged against the dictations that remain.
    /// </summary>
    public int Prune(Func<IEnumerable<string?>> appIdsInUse)
    {
        lock (_gate)
        {
            return PruneLocked(appIdsInUse);
        }
    }

    /// <summary>
    /// Deletes temporary icon files left by a save that never finished (the app was closed or
    /// crashed mid-write): their names carry an app id and they may hold the icon. A save holds its
    /// temporary file for milliseconds, so only files older than <paramref name="olderThan"/> are
    /// taken; at startup, when nothing can be writing, that is zero.
    /// </summary>
    public int DeleteAbandonedTemporaryFiles(TimeSpan olderThan)
    {
        if (!System.IO.Directory.Exists(Directory) || Persistence.LibraryFiles.MayBeBehindLink(Directory)) return 0;
        var deleted = 0;
        foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*.tmp"))
        {
            try
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < olderThan) continue;
                File.Delete(file);
                deleted++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Still being written, or locked: taken on a later pass.
            }
        }
        return deleted;
    }

    private int PruneLocked(Func<IEnumerable<string?>> appIdsInUse)
    {
        if (!System.IO.Directory.Exists(Directory) || Persistence.LibraryFiles.MayBeBehindLink(Directory)) return 0;
        DeleteAbandonedTemporaryFiles(TimeSpan.FromMinutes(1));
        var keep = appIdsInUse().OfType<string>().ToHashSet(StringComparer.Ordinal);
        var deleted = 0;
        foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*.png"))
        {
            if (!string.Equals(Path.GetExtension(file), ".png", StringComparison.OrdinalIgnoreCase) ||
                keep.Contains(Path.GetFileNameWithoutExtension(file))) continue;
            try
            {
                File.Delete(file);
                deleted++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Removed on the next deletion instead.
            }
        }
        return deleted;
    }

    private static bool WriteIcon(string executablePath, string destination)
    {
        if (PackageLogo(executablePath) is { } logo)
        {
            File.Copy(logo, destination, overwrite: true);
            return true;
        }
        return WriteExecutableIcon(executablePath, destination);
    }

    /// <summary>
    /// A packaged (Store) app's list logo. Its executable usually carries a generic icon or none, so
    /// the logo named in the package manifest is what Windows itself shows for the app.
    /// </summary>
    private static string? PackageLogo(string executablePath)
    {
        var directory = Path.GetDirectoryName(executablePath);
        // Up to the package root, however deep the executable sits (a desktop app's VFS layout
        // puts it under <package>\VFS\ProgramFilesX64\Vendor\Product).
        for (; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            var manifestPath = Path.Combine(directory, "AppxManifest.xml");
            if (!File.Exists(manifestPath)) continue;
            var logo = ManifestLogo(XDocument.Load(manifestPath), Path.GetRelativePath(directory, executablePath));
            if (logo is null) return null;
            var logoDirectory = Path.GetDirectoryName(Path.Combine(directory, logo));
            if (logoDirectory is null || !System.IO.Directory.Exists(logoDirectory)) return null;
            return PickPackageLogo(System.IO.Directory.EnumerateFiles(logoDirectory), Path.GetFileName(logo), IconSize);
        }
        return null;
    }

    /// <summary>The Square44x44Logo of the manifest's application for this executable, else its first.</summary>
    public static string? ManifestLogo(XDocument manifest, string relativeExecutable)
    {
        var applications = manifest.Descendants().Where(element => element.Name.LocalName == "Application").ToList();
        var application = applications.FirstOrDefault(element => string.Equals(
                              (string?)element.Attribute("Executable"), relativeExecutable, StringComparison.OrdinalIgnoreCase))
                          ?? applications.FirstOrDefault();
        var logo = application?.Descendants()
            .Where(element => element.Name.LocalName == "VisualElements")
            .Select(element => (string?)element.Attribute("Square44x44Logo"))
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        return logo?.Replace('/', Path.DirectorySeparatorChar);
    }

    /// <summary>
    /// Chooses among a logo's resource variants ("Logo.targetsize-48_altform-unplated.png"): an
    /// unplated target size at or just above <paramref name="size"/> first, then any target size,
    /// then a scale, then the plain file. High-contrast variants are never picked.
    /// </summary>
    public static string? PickPackageLogo(IEnumerable<string> files, string logoFileName, int size)
    {
        var stem = Path.GetFileNameWithoutExtension(logoFileName);
        var extension = Path.GetExtension(logoFileName);
        string? best = null;
        var bestScore = int.MinValue;
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (!name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) continue;
            string qualifiers;
            if (name.Equals(logoFileName, StringComparison.OrdinalIgnoreCase)) qualifiers = "";
            else if (name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase) && name.Length > stem.Length + 1 + extension.Length)
                qualifiers = name[(stem.Length + 1)..^extension.Length];
            else continue;
            if (Score(qualifiers.Split('_', StringSplitOptions.RemoveEmptyEntries), size) is { } score && score > bestScore)
            {
                best = file;
                bestScore = score;
            }
        }
        return best;
    }

    private static int? Score(IEnumerable<string> qualifiers, int size)
    {
        var score = 0;
        foreach (var qualifier in qualifiers.Select(value => value.ToLowerInvariant()))
        {
            if (qualifier.StartsWith("contrast-", StringComparison.Ordinal)) return null;
            if (qualifier.StartsWith("targetsize-", StringComparison.Ordinal) && int.TryParse(qualifier["targetsize-".Length..], out var target))
                score += 3000 + (target >= size ? Math.Max(0, 1000 - (target - size)) : target);
            else if (qualifier.StartsWith("scale-", StringComparison.Ordinal) && int.TryParse(qualifier["scale-".Length..], out var scale))
                score += 1000 + Math.Min(scale, 400);
            else if (qualifier == "altform-unplated") score += 500;
            else if (qualifier.StartsWith("altform-", StringComparison.Ordinal)) score -= 200;
        }
        return score;
    }

    private static bool WriteExecutableIcon(string executablePath, string destination)
    {
        using var bitmap = ExtractBitmap(executablePath);
        if (bitmap is null) return false;
        bitmap.Save(destination, ImageFormat.Png);
        return true;
    }

    /// <summary>Read a local program or icon resource without launching it or caching a copy.</summary>
    public static byte[]? ReadIconPng(string path)
    {
        using var bitmap = ExtractBitmap(path);
        if (bitmap is null) return null;
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    private static Bitmap? ExtractBitmap(string executablePath)
    {
        var icons = new IntPtr[1];
        var ids = new uint[1];
        var count = PrivateExtractIcons(executablePath, 0, IconSize, IconSize, icons, ids, 1, 0);
        if (count == 0 || count == uint.MaxValue || icons[0] == IntPtr.Zero) return null;
        try
        {
            using var icon = Icon.FromHandle(icons[0]);
            return icon.ToBitmap();
        }
        finally
        {
            DestroyIcon(icons[0]);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIcons(
        string file, int index, int width, int height, IntPtr[] icons, uint[] ids, uint count, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);
}
