using System.IO;
using Muesli.Windows.Core.Profiles;

namespace Muesli.Windows.Services.Persistence;

/// <param name="Completed">Everything Muesli created in the library is gone.</param>
/// <param name="OthersRemain">The folder still holds files, folders or links that Muesli did not create.</param>
public sealed record LibraryEraseResult(
    bool Completed,
    int DeletedFiles,
    IReadOnlyList<string> FailedPaths,
    bool OthersRemain,
    string Message);

/// <summary>
/// Permanently deletes a library the user asked to delete.
/// <para>
/// Only a folder whose marker proves it is a Muesli library is touched. Files are deleted one at a time,
/// only from the library's own folders and only when the whole name is one Muesli generates there. Nothing
/// is deleted recursively, no link is followed, and no path stored in the database is used, so an imported
/// original, a file someone else put in the folder, and anything outside it cannot be reached. The database
/// goes last: until then an interrupted deletion leaves a library that can still be opened.
/// </para>
/// </summary>
public static class LibraryEraser
{
    /// <summary>
    /// Why this library must not be deleted by the app, or null. Checked before the user is asked and
    /// again before anything is deleted.
    /// </summary>
    /// <param name="openedLibraryId">The library the app has open, which must be the one in the folder.</param>
    public static string? ReasonNotAllowed(IMuesliProfilePaths paths, string? openedLibraryId = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var root = paths.LibraryDirectory;
        if (paths.PreferredLibraryDirectory is null)
            return $"This is a separate test profile. To delete it, close Muesli and delete {root} in File Explorer.";
        if (LibraryMarker.Read(root).Marker is not { State: LibraryState.Ready or LibraryState.Erasing } marker)
            return $"{root} is not marked as a Muesli library, so Muesli will not delete anything in it.";
        if (openedLibraryId is not null && marker.LibraryId != openedLibraryId)
            return $"The library in {root} is not the one Muesli opened, so Muesli will not delete it. Restart Muesli first.";
        if (LibraryFiles.KnownFolders.Select(folder => Path.Combine(root, folder)).Append(WaveformFolder(paths)).Append(MeetingGapAudio.DirectoryIn(paths))
            .Select(LibraryFiles.FindLink).FirstOrDefault(link => link is not null) is { } linked)
        {
            return $"{linked} is a link to another location, and the files behind it may not be Muesli's, so Muesli will not delete your library. " +
                   "Remove the link and try again, or delete the library in File Explorer.";
        }

        var database = PersistencePaths.DatabasePathFor(Path.Combine(root, LibraryFiles.DataFolder));
        return LibraryFiles.AttributesOf(database) is null || LibraryFiles.IsMuesliDatabase(database)
            ? null
            : $"{database} is not a Muesli database, so Muesli will not delete anything in {root}.";
    }

    /// <summary>
    /// Records that the user confirmed the deletion. If the app stops before <see cref="Finish"/> is done,
    /// the next launch does not carry on by itself: it asks the user again.
    /// </summary>
    public static void Begin(IMuesliProfilePaths paths, string? openedLibraryId = null)
    {
        if (ReasonNotAllowed(paths, openedLibraryId) is { } reason) throw new InvalidOperationException(reason);
        (LibraryMarker.Read(paths.LibraryDirectory).Marker! with { State = LibraryState.Erasing }).Write(paths.LibraryDirectory);
    }

    /// <summary>
    /// Turns an unfinished deletion back into a library, with whatever is left in it. False when its
    /// database is already gone, so there is nothing to open.
    /// </summary>
    internal static bool TryCancel(IMuesliProfilePaths paths)
    {
        var marker = ReadConfirmed(paths);
        if (LibraryFiles.AttributesOf(PersistencePaths.DatabasePathFor(paths.DataDirectory)) is null) return false;
        (marker with { State = LibraryState.Ready }).Write(paths.LibraryDirectory);
        return true;
    }

    /// <summary>
    /// Deletes the library. Requires <see cref="Begin"/>, the profile lease, and a closed database.
    /// </summary>
    public static LibraryEraseResult Finish(IMuesliProfilePaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var root = paths.LibraryDirectory;
        var run = new Run();
        try
        {
            // Held from before the marker is read until it is written, so that all of it is about one folder.
            using var library = HeldFolder.Open(root);
            var marker = ReadConfirmed(paths);
            if (ReasonNotAllowed(paths) is { } reason) return new(false, 0, [], false, $"{reason} Muesli asks again the next time it starts.");

            DeleteAll(paths, run);
            if (run.Failed.Count > 0)
            {
                return new(false, run.Deleted, run.Failed, false,
                    $"Muesli could not delete {run.Failed.Count} library file(s) because another program is using them or access was denied. " +
                    $"Close programs that may have files open in {root}. Muesli asks whether to delete the rest the next time it starts.");
            }

            (marker with { State = LibraryState.Empty }).Write(root);
        }
        catch (LinkedFolderException exception)
        {
            return new(false, run.Deleted, [exception.Link], false,
                $"{exception.Message} The files behind it may not be Muesli's, so Muesli did not delete them and stopped there. " +
                "Remove the link. Muesli asks again the next time it starts.");
        }

        var othersRemain = Directory.EnumerateFileSystemEntries(root).Any(path => Path.GetFileName(path) != LibraryMarker.FileName);
        return new(true, run.Deleted, [], othersRemain,
            othersRemain
                ? $"Your Muesli library was deleted. Files that Muesli did not create were left in {root}."
                : "Your Muesli library was deleted.");
    }

    private static string WaveformFolder(IMuesliProfilePaths paths) => Path.Combine(paths.RootDirectory, "cache", "waveforms");

    private static void DeleteAll(IMuesliProfilePaths paths, Run run)
    {
        var data = Path.Combine(paths.LibraryDirectory, LibraryFiles.DataFolder);
        var captures = Path.Combine(paths.LibraryDirectory, LibraryFiles.CapturesFolder);
        run.DeleteMeetingFolders(Path.Combine(captures, LibraryFiles.RecordingsFolder), LibraryFiles.IsRecordingFileName);
        run.DeleteMeetingFolders(Path.Combine(captures, LibraryFiles.InProgressFolder), LibraryFiles.IsSessionFileName);
        run.DeleteFolder(captures, LibraryFiles.IsCaptureFileName);
        run.DeleteFolder(Path.Combine(data, LibraryFiles.RetranscriptionFolder), LibraryFiles.IsRetranscriptionFileName);

        // Made from the library and kept with the app's own files: recording waveforms, meeting clips left
        // by a crash and the last Insights share card. Whatever else is there is not the library's.
        run.DeleteFolder(WaveformFolder(paths), LibraryFiles.IsWaveformFileName);
        run.DeleteFolder(MeetingGapAudio.DirectoryIn(paths), LibraryFiles.IsGapClipFileName);
        run.DeleteFiles(paths.RootDirectory, LibraryFiles.IsSharePreviewFileName);

        // The files SQLite keeps beside the database belong to it only while it is there.
        var database = PersistencePaths.DatabasePathFor(data);
        if (LibraryFiles.AttributesOf(database) is not null)
        {
            var failures = run.Failed.Count;
            run.DeleteFiles(data, name => LibraryFiles.DatabaseCompanionNames.Contains(name, StringComparer.OrdinalIgnoreCase));
            if (run.Failed.Count == failures) run.DeleteFiles(data, name => name.Equals(PersistencePaths.DatabaseFileName, StringComparison.OrdinalIgnoreCase));
        }

        run.DeleteFolder(data, _ => false);
    }

    private static LibraryMarker ReadConfirmed(IMuesliProfilePaths paths) =>
        paths.PreferredLibraryDirectory is not null && LibraryMarker.Read(paths.LibraryDirectory).Marker is { State: LibraryState.Erasing } marker
            ? marker
            : throw new InvalidOperationException("The library deletion was not confirmed.");

    private sealed class Run
    {
        public int Deleted { get; private set; }
        public List<string> Failed { get; } = [];

        /// <summary>Deletes the meeting folders below one folder: one level, generated names, no links.</summary>
        public void DeleteMeetingFolders(string directory, Func<string, bool> isOwned) => In(directory, removeIfEmpty: true, folder =>
        {
            foreach (var child in folder.EnumerateDirectories().ToList())
            {
                if (!LibraryFiles.IsLink(child.Attributes) && LibraryFiles.IsMeetingFolderName(child.Name)) DeleteFolder(child.FullName, isOwned);
            }
        });

        /// <summary>Deletes Muesli's files in a folder, and then the folder if nothing else is in it.</summary>
        public void DeleteFolder(string directory, Func<string, bool> isOwned) => DeleteFiles(directory, isOwned, removeIfEmpty: true);

        public void DeleteFiles(string directory, Func<string, bool> isOwned, bool removeIfEmpty = false) => In(directory, removeIfEmpty, folder =>
        {
            foreach (var file in folder.EnumerateFiles().ToList())
            {
                if (!LibraryFiles.IsLink(file.Attributes) && isOwned(file.Name)) Delete(file);
            }
        });

        /// <summary>Every deletion happens in here: in a folder that is held and was not reached through a link.</summary>
        private void In(string directory, bool removeIfEmpty, Action<DirectoryInfo> delete)
        {
            try
            {
                using var held = HeldFolder.Open(directory);
                if (held is null) return;
                delete(new DirectoryInfo(held.FullName));
                if (removeIfEmpty) held.RemoveIfEmpty();
            }
            catch (Exception exception) when (exception is (IOException and not LinkedFolderException) or UnauthorizedAccessException)
            {
                Failed.Add(directory);
            }
        }

        private void Delete(FileInfo file)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (file.IsReadOnly) file.IsReadOnly = false;
                    file.Delete();
                    Deleted++;
                    return;
                }
                catch (FileNotFoundException)
                {
                    return;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    if (attempt < 4)
                    {
                        Thread.Sleep(50 * attempt);
                        continue;
                    }

                    Failed.Add(file.FullName);
                    return;
                }
            }
        }
    }
}
