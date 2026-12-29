using System.IO;
using Microsoft.Data.Sqlite;

namespace Muesli.Windows.Services.Persistence;

public enum LibraryStartupOutcome
{
    /// <summary>The database exists (or was just created for a new profile) and can be opened.</summary>
    Ready,

    /// <summary>There is no database, but parts of one (its write-ahead log) are still there.</summary>
    DatabaseMissing,

    /// <summary>The database file exists and SQLite cannot open it.</summary>
    DatabaseUnreadable,

    /// <summary>The database has a newer schema than this build understands.</summary>
    DatabaseFromNewerBuild,

    /// <summary>The database was written by an unreleased development build.</summary>
    DatabaseFromPreReleaseBuild,

    /// <summary>The library folder could not be used.</summary>
    LocationUnavailable,

    /// <summary>Every name the library folder could have is taken by something that is not Muesli's.</summary>
    LocationInUse,

    /// <summary>There are two libraries, or a folder that may be one and cannot be recognized for certain.</summary>
    LocationAmbiguous,

    /// <summary>A deletion the user confirmed was interrupted. The user is asked again before anything more is deleted.</summary>
    DeletionUnfinished
}

/// <summary>What is expected of a database when the app starts.</summary>
public enum LibraryDatabaseUse
{
    /// <summary>The library has one, so a missing one is a problem to report.</summary>
    Existing,

    /// <summary>The profile has one, or has never been used and gets one.</summary>
    ExistingOrNew,

    /// <summary>
    /// The library has never held anything, so its database is created, or completed when creating it was
    /// interrupted.
    /// </summary>
    New
}

public sealed record LibraryStartupResult
{
    public LibraryStartupOutcome Outcome { get; init; }

    /// <summary>What happened and what the user can do about it. Empty when ready.</summary>
    public string Message { get; init; } = "";

    public string DatabasePath { get; init; } = "";

    /// <summary>The library's folder: the one that was opened, or the one the message is about.</summary>
    public string LibraryDirectory { get; init; } = "";

    /// <summary>Which library was opened, or empty for a profile that is not an installed app's.</summary>
    public string LibraryId { get; init; } = "";

    /// <summary>True when this call created the database for a new profile.</summary>
    public bool CreatedDatabase { get; init; }

    public bool IsReady => Outcome == LibraryStartupOutcome.Ready;
}

/// <summary>Thrown by a host that cannot open the library; carries the reason to show the user.</summary>
public sealed class LibraryUnavailableException(LibraryStartupResult result) : PersistenceException(result.Message)
{
    public LibraryStartupResult Result { get; } = result;
}

/// <summary>
/// Decides, once at launch, whether the library database can be used.
/// <para>
/// SQLite is the only store for history. This check either reports the database ready, creates
/// an empty one for a profile that has none, or explains why it will not open the one it found.
/// It never replaces a database, or the remains of one, with an empty library, and it never
/// modifies a file it refuses. JSON files left by pre-release development builds are not history
/// to this build and are ignored.
/// </para>
/// </summary>
public static class LibraryDatabaseStartup
{
    public static LibraryStartupResult Prepare(string dataDirectory, LibraryDatabaseUse use = LibraryDatabaseUse.ExistingOrNew)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        var directory = Path.GetFullPath(dataDirectory);
        var databasePath = PersistencePaths.DatabasePathFor(directory);
        // A library known to have a database reports it missing, so there the whole folder has to go.
        var toStartOver = use == LibraryDatabaseUse.Existing
            ? $"To start with an empty library, move {Path.GetDirectoryName(directory)} somewhere else."
            : "To start with an empty library, move muesli.db out of that folder.";

        if (!File.Exists(databasePath))
        {
            // A write-ahead log without its database is what is left when muesli.db was moved or
            // lost after a crash. The log can hold the most recent history, and creating a new
            // database beside it would make SQLite discard it.
            var orphans = new[] { "-wal", "-shm" }
                .Select(suffix => PersistencePaths.DatabaseFileName + suffix)
                .Where(name => File.Exists(Path.Combine(directory, name)))
                .ToList();
            if (orphans.Count > 0)
            {
                return new LibraryStartupResult
                {
                    Outcome = LibraryStartupOutcome.DatabaseMissing,
                    DatabasePath = databasePath,
                    Message =
                        $"The Muesli library database is missing from {directory}, but part of it " +
                        $"({string.Join(", ", orphans)}) is still there and may hold recent history. " +
                        "Nothing was changed. If muesli.db was moved, put it back beside those files. " +
                        "To start with an empty library instead, move those files out of the folder."
                };
            }

            if (use == LibraryDatabaseUse.Existing)
            {
                return new LibraryStartupResult
                {
                    Outcome = LibraryStartupOutcome.DatabaseMissing,
                    DatabasePath = databasePath,
                    Message =
                        $"The Muesli library database is missing from {directory}. Nothing was changed. " +
                        $"If muesli.db was moved, put it back. {toStartOver}"
                };
            }

            using (MuesliDatabase.Open(databasePath))
            {
            }

            return new LibraryStartupResult
            {
                Outcome = LibraryStartupOutcome.Ready,
                DatabasePath = databasePath,
                CreatedDatabase = true
            };
        }

        try
        {
            using (use == LibraryDatabaseUse.New ? MuesliDatabase.Open(databasePath) : MuesliDatabase.OpenExisting(databasePath))
            {
            }

            return new LibraryStartupResult
            {
                Outcome = LibraryStartupOutcome.Ready,
                DatabasePath = databasePath,
                CreatedDatabase = use == LibraryDatabaseUse.New
            };
        }
        catch (UnsupportedDatabaseException)
        {
            return new LibraryStartupResult
            {
                Outcome = LibraryStartupOutcome.DatabaseFromPreReleaseBuild,
                DatabasePath = databasePath,
                Message =
                    $"The library database in {directory} was written by a pre-release Muesli build and " +
                    "this build cannot open it. It was not changed. Move muesli.db (and muesli.db-wal, " +
                    "muesli.db-shm if present) out of that folder, then start Muesli again."
            };
        }
        catch (PersistenceSchemaException)
        {
            return new LibraryStartupResult
            {
                Outcome = LibraryStartupOutcome.DatabaseFromNewerBuild,
                DatabasePath = databasePath,
                Message =
                    $"The library database in {directory} was written by a newer version of Muesli. " +
                    "It was not changed. Update Muesli to open it."
            };
        }
        catch (Exception exception) when (exception is SqliteException or PersistenceException or IOException or UnauthorizedAccessException)
        {
            return new LibraryStartupResult
            {
                Outcome = LibraryStartupOutcome.DatabaseUnreadable,
                DatabasePath = databasePath,
                Message =
                    $"The Muesli library database in {directory} could not be opened and may be damaged. " +
                    $"It was not changed. {toStartOver}"
            };
        }
    }
}
