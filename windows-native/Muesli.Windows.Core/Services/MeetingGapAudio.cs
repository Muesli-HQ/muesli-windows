using System.IO;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Services;

/// <summary>
/// Where the short clips cut from a recording for <see cref="MeetingGapRecoveryService"/> are kept while
/// they are transcribed. As on macOS that is a temporary folder of the app's own, not the recording's
/// folder: a clip is meeting audio, and one left by a crash must not look like part of the library.
/// <para>
/// The folder belongs to one profile. Only one running app can hold a profile, so when it has just started
/// every clip in there is left from a run that ended, and another build's clips are in another folder.
/// </para>
/// </summary>
public static class MeetingGapAudio
{
    public static string DirectoryIn(IMuesliProfilePaths profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return Path.Combine(profile.RootDirectory, "cache", "meeting-gaps");
    }

    internal static string NewClipPath(string directory)
    {
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $"muesli-gap-{Guid.NewGuid():N}.wav");
    }

    /// <summary>
    /// Deletes a clip this process made. Never throws: a clip that is still in use after a moment, by a
    /// virus scanner for example, is taken at the next start.
    /// </summary>
    /// <param name="wait">How to wait before trying again. Tests use it to change what happens in between.</param>
    internal static void Delete(string path, Action<TimeSpan>? wait = null)
    {
        wait ??= Thread.Sleep;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == 5) return;
                wait(TimeSpan.FromMilliseconds(50 * attempt));
            }
        }
    }

    /// <summary>
    /// Deletes the clips an earlier run left when it was ended part-way. The caller must hold the profile
    /// lease and not have started a meeting. Only whole generated names are taken, and nothing at all
    /// through a link. Never throws: what cannot be deleted now is tried again at the next start.
    /// </summary>
    public static int DeleteAbandoned(string directory)
    {
        var deleted = 0;
        try
        {
            using var held = HeldFolder.Open(directory);
            if (held is null) return 0;
            foreach (var file in new DirectoryInfo(held.FullName).EnumerateFiles().ToList())
            {
                if (LibraryFiles.IsLink(file.Attributes) || !LibraryFiles.IsGapClipFileName(file.Name)) continue;
                try
                {
                    file.Delete();
                    deleted++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // In use by another program.
                }
            }

            held.RemoveIfEmpty();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Reached through a link, or not accessible.
        }

        return deleted;
    }
}
