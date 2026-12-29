using System.IO;
using Microsoft.Data.Sqlite;
using Muesli.Windows.Core.Profiles;

namespace Muesli.Windows.Services.Persistence;

/// <summary>
/// Opens the library of a profile at launch, creating it the first time. The caller holds the profile
/// lease. Everything that cannot be decided safely is refused with a reason and without a write: the app
/// never answers a library it could not open or recognize with an empty one, and never deletes anything here.
/// </summary>
public static class ManagedLibrary
{
    public static LibraryStartupResult Prepare(IMuesliProfilePaths paths, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var directory = paths.PreferredLibraryDirectory ?? paths.LibraryDirectory;
        try
        {
            if (paths.PreferredLibraryDirectory is null)
            {
                // A test or preview profile is only ever its own folder, never an installed app's library.
                return LibraryMarker.Read(directory).Status == LibraryMarkerStatus.Missing
                    ? LibraryDatabaseStartup.Prepare(paths.DataDirectory) with { LibraryDirectory = directory }
                    : Refuse(LibraryStartupOutcome.LocationInUse, directory,
                        $"{directory} is the library of an installed Muesli, so it cannot be used as a separate profile. Nothing was changed.");
            }

            var location = LibraryLocation.Find(paths.PreferredLibraryDirectory);
            directory = location.Directory;
            if (location.Outcome != LibraryStartupOutcome.Ready) return Refuse(location.Outcome, directory, location.Problem);

            var marker = location.Marker;
            if (marker is null)
            {
                Directory.CreateDirectory(directory);
                marker = LibraryMarker.New();
                marker.WriteNew(directory);
                log?.Invoke($"Created the library folder. preferred={directory == paths.PreferredLibraryDirectory}");
            }

            return Open(directory, marker) with { LibraryDirectory = directory, LibraryId = marker.LibraryId };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException or PersistenceException)
        {
            log?.Invoke($"The library folder could not be used. error={exception.GetType().Name}");
            return Refuse(LibraryStartupOutcome.LocationUnavailable, directory,
                $"Muesli cannot use its library folder, {directory}. {exception.Message} " +
                "Nothing that was already there was changed. Check that the folder can be opened, then start Muesli again.");
        }
    }

    private static LibraryStartupResult Open(string directory, LibraryMarker marker)
    {
        var data = Path.Combine(directory, LibraryFiles.DataFolder);
        switch (marker.State)
        {
            case LibraryState.Ready:
                return LibraryDatabaseStartup.Prepare(data, LibraryDatabaseUse.Existing);

            case LibraryState.Empty:
            {
                var created = LibraryDatabaseStartup.Prepare(data, LibraryDatabaseUse.New);
                if (created.IsReady) (marker with { State = LibraryState.Ready }).Write(directory);
                return created;
            }

            default:
                return Refuse(LibraryStartupOutcome.DeletionUnfinished, directory,
                    $"Muesli was deleting your library in {directory} and did not finish.");
        }
    }

    /// <summary>
    /// Carries on after <see cref="LibraryStartupOutcome.DeletionUnfinished"/> with what the user answered
    /// when asked again: delete the rest and start an empty library, or keep and open what is left.
    /// </summary>
    public static LibraryStartupResult ContinueUnfinishedDeletion(IMuesliProfilePaths paths, bool deleteTheRest, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        try
        {
            if (deleteTheRest)
            {
                var erased = LibraryEraser.Finish(paths);
                log?.Invoke($"The user confirmed finishing a library deletion. completed={erased.Completed} deleted={erased.DeletedFiles} failed={erased.FailedPaths.Count}");
                if (!erased.Completed) return Refuse(LibraryStartupOutcome.DeletionUnfinished, paths.LibraryDirectory, erased.Message);
            }
            else if (!LibraryEraser.TryCancel(paths))
            {
                return Refuse(LibraryStartupOutcome.DeletionUnfinished, paths.LibraryDirectory,
                    $"Nothing more was deleted. Your history is already gone, so there is no library to open. What is left is in {paths.LibraryDirectory}. " +
                    "Muesli asks again the next time it starts.");
            }

            return Prepare(paths, log);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Refuse(LibraryStartupOutcome.DeletionUnfinished, paths.LibraryDirectory,
                $"Muesli could not finish with your library. {exception.Message} It asks again the next time it starts.");
        }
    }

    /// <summary>
    /// Why the default library cannot be read, for a process that only reads (the command line tool).
    /// Null when it is ready, or when there simply is none yet.
    /// </summary>
    public static string? ReasonNotReadable(IMuesliProfilePaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.PreferredLibraryDirectory is null) return null;
        var location = LibraryLocation.Find(paths.PreferredLibraryDirectory);
        if (location.Outcome != LibraryStartupOutcome.Ready) return location.Problem;
        try
        {
            return location.Marker?.State switch
            {
                LibraryState.Erasing => $"Muesli was deleting the library in {location.Directory} and did not finish.",
                LibraryState.Ready when LibraryFiles.AttributesOf(PersistencePaths.DatabasePathFor(Path.Combine(location.Directory, LibraryFiles.DataFolder))) is null =>
                    $"The database of the library in {location.Directory} is missing.",
                _ => null
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"The library folder cannot be read: {exception.Message}";
        }
    }

    private static LibraryStartupResult Refuse(LibraryStartupOutcome outcome, string directory, string message) => new()
    {
        Outcome = outcome,
        LibraryDirectory = directory,
        DatabasePath = PersistencePaths.DatabasePathFor(Path.Combine(directory, LibraryFiles.DataFolder)),
        Message = message
    };
}
