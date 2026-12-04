using System.IO;

namespace Muesli.Windows.Services.Persistence;

/// <summary>
/// Where the persistence layer keeps its files. These are pure path calculations that touch no disk,
/// so naming a location is never the same thing as creating one.
/// </summary>
public static class PersistencePaths
{
    public const string DatabaseFileName = "muesli.db";

    /// <summary>The active profile's data directory, for example %APPDATA%\muesli\data.</summary>
    public static string DefaultDataDirectory =>
        Muesli.Windows.Core.Profiles.MuesliProfilePaths.Current().DataDirectory;

    public static string DefaultDatabasePath => DatabasePathFor(DefaultDataDirectory);

    public static string DatabasePathFor(string dataDirectory) =>
        Path.Combine(Path.GetFullPath(dataDirectory), DatabaseFileName);
}

/// <summary>
/// The persistence layer's entry point: one database and the repositories over it.
/// <para>
/// The production composition root opens this store once LibraryDatabaseStartup reports it ready.
/// SQLite owns all structured library data. See database-schema.md at the repository root.
/// </para>
/// </summary>
public sealed class MuesliPersistenceStore : IDisposable
{
    private readonly bool _ownsDatabase;
    private bool _disposed;

    public MuesliPersistenceStore(MuesliDatabase database, bool ownsDatabase = true)
    {
        Database = database;
        _ownsDatabase = ownsDatabase;
        Dictations = new SqliteDictationRepository(database);
        Meetings = new SqliteMeetingRepository(database);
        Folders = new SqliteFolderRepository(database);
        Templates = new SqliteTemplateRepository(database);
        Dictionary = new SqliteDictionaryRepository(database);
        Search = new SqliteSearchRepository(database);
        Chats = new SqliteChatRepository(database);
    }

    public static MuesliPersistenceStore Open(string databasePath) =>
        new(MuesliDatabase.Open(databasePath));

    /// <summary>
    /// Opens an existing library for reading only, without migrating or otherwise touching the file.
    /// See <see cref="MuesliDatabase.OpenReadOnly"/>.
    /// </summary>
    public static MuesliPersistenceStore OpenReadOnly(string databasePath) =>
        new(MuesliDatabase.OpenReadOnly(databasePath));

    public static MuesliPersistenceStore OpenInMemory() =>
        new(MuesliDatabase.OpenInMemory());

    public MuesliDatabase Database { get; }

    public IDictationRepository Dictations { get; }

    public IMeetingRepository Meetings { get; }

    public IFolderRepository Folders { get; }

    public ITemplateRepository Templates { get; }

    public SqliteDictionaryRepository Dictionary { get; }

    public ISearchRepository Search { get; }

    public IChatRepository Chats { get; }

    public int SchemaVersion => Database.SchemaVersion;

    /// <summary>
    /// Opens a unit of work spanning any number of repositories. Every repository call on this
    /// thread joins it until it is committed or disposed.
    /// </summary>
    public IPersistenceTransaction BeginTransaction() => Database.BeginTransaction();

    /// <summary>
    /// Runs reads across any number of repositories against one committed state of the library.
    /// See <see cref="MuesliDatabase.ReadSnapshot{T}"/>.
    /// </summary>
    public T ReadSnapshot<T>(Func<T> work) => Database.ReadSnapshot(work);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsDatabase)
        {
            Database.Dispose();
        }
    }
}
