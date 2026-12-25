using System.IO;
using Microsoft.Data.Sqlite;

namespace Muesli.Windows.Services.Persistence;

public class PersistenceException : Exception
{
    public PersistenceException(string message)
        : base(message)
    {
    }

    public PersistenceException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>Thrown when a database cannot be brought to the schema this build understands.</summary>
public sealed class PersistenceSchemaException : PersistenceException
{
    public PersistenceSchemaException(string message)
        : base(message)
    {
    }
}

/// <summary>Thrown when a database has a schema that did not come from a released Muesli build.</summary>
public sealed class UnsupportedDatabaseException : PersistenceException
{
    public UnsupportedDatabaseException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// A unit of work. Commit is explicit: disposing without committing rolls back, so an exception
/// escaping a using block can never leave a half-written meeting behind.
/// </summary>
public interface IPersistenceTransaction : IDisposable
{
    void Commit();

    void Rollback();
}

/// <summary>
/// Owns the single SQLite connection the persistence layer uses and serialises access to it.
/// <para>
/// One connection rather than a pool: SQLite's writer is single at any moment anyway, and a single
/// connection makes an ambient transaction a real scope that repository calls join instead of an
/// invisible piece of thread state. Reads and writes take a re-entrant lock, so a transaction opened
/// on a thread must be committed and disposed on that same thread.
/// </para>
/// </summary>
public sealed class MuesliDatabase : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly object _gate = new();
    private readonly bool _isFileDatabase;
    private AmbientTransaction? _ambient;
    private bool _disposed;

    private MuesliDatabase(
        SqliteConnection connection,
        string databasePath,
        bool isFileDatabase,
        bool isReadOnly = false)
    {
        _connection = connection;
        _isFileDatabase = isFileDatabase;
        IsReadOnly = isReadOnly;
        DatabasePath = databasePath;
    }

    /// <summary>The database file, or ":memory:" for a transient database.</summary>
    public string DatabasePath { get; }

    public bool IsFileDatabase => _isFileDatabase;

    /// <summary>True for a database opened with <see cref="OpenReadOnly"/>; every write is refused.</summary>
    public bool IsReadOnly { get; }

    public int SchemaVersion => Read(SchemaMigrator.ReadVersion);

    /// <summary>
    /// Opens (creating if needed) the database at <paramref name="databasePath"/> and brings it to
    /// the current schema.
    /// </summary>
    public static MuesliDatabase Open(string databasePath) => OpenFile(databasePath, create: true);

    public static MuesliDatabase OpenExisting(string databasePath) => OpenFile(databasePath, create: false);

    private static MuesliDatabase OpenFile(string databasePath, bool create)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var fullPath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new PersistenceException($"The database path '{databasePath}' has no parent directory.");
        Directory.CreateDirectory(directory);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            ForeignKeys = true,

            // The connection lives as long as this object, and a pooled connection would keep a
            // handle on the file after disposal, which breaks backup restore and test cleanup.
            Pooling = false
        };

        return Create(builder.ToString(), fullPath, isFileDatabase: true, mustBeInitialized: !create);
    }

    /// <summary>
    /// Opens an existing library for reading only, for a process that is not the app (the command
    /// line tool). Nothing about the file is changed: no directory is created, no journal mode is
    /// set, and no migration runs, so it is safe beside a running app, which stays the only writer.
    /// <para>
    /// Because nothing is migrated, the schema must be exactly the one this build understands. A
    /// newer one is refused like everywhere else; an older one is refused too, since the
    /// repositories' queries assume the current tables, and only the app may upgrade a library.
    /// </para>
    /// </summary>
    public static MuesliDatabase OpenReadOnly(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var fullPath = Path.GetFullPath(databasePath);
        if (!File.Exists(fullPath))
        {
            throw new PersistenceException($"No database exists at '{fullPath}'.");
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        };

        var connection = new SqliteConnection(builder.ToString());
        try
        {
            connection.Open();
            var version = SchemaMigrator.ReadVersion(connection);
            if (version == 0)
            {
                throw new PersistenceException(
                    "The database file exists but is empty or was never initialized.");
            }

            RejectForeignDatabase(connection);
            if (version < PersistenceSchema.CurrentVersion)
            {
                throw new PersistenceSchemaException(
                    $"The database is at schema version {version}, which is older than the version " +
                    $"{PersistenceSchema.CurrentVersion} this build reads. Open muesli once to update it.");
            }

            // A connection setting, not a change to the file: wait for the app's writer rather
            // than fail the instant a read overlaps a checkpoint.
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA busy_timeout=5000;";
                command.ExecuteNonQuery();
            }

            return new MuesliDatabase(connection, fullPath, isFileDatabase: true, isReadOnly: true);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal static MuesliDatabase OpenPrivateChat(string databasePath)
    {
        var database = OpenReadOnly(databasePath);
        try
        {
            PrivateChatSchema.Create(database._connection);
            database.IsPrivateChat = true;
            return database;
        }
        catch
        {
            database.Dispose();
            throw;
        }
    }

    internal bool IsPrivateChat { get; private set; }

    /// <summary>A private in-memory database that lives exactly as long as this object.</summary>
    public static MuesliDatabase OpenInMemory()
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = ":memory:",
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Private,
            ForeignKeys = true,
            Pooling = false
        };

        return Create(builder.ToString(), ":memory:", isFileDatabase: false);
    }

    private static MuesliDatabase Create(
        string connectionString,
        string databasePath,
        bool isFileDatabase,
        bool mustBeInitialized = false)
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            // An existing file with no schema is an empty or truncated file (an interrupted copy,
            // for example), not a library. Stamping a schema onto it would present an empty
            // library as if nothing were wrong, so only the create path may initialize.
            if (mustBeInitialized && SchemaMigrator.ReadVersion(connection) == 0)
            {
                throw new PersistenceException(
                    "The database file exists but is empty or was never initialized.");
            }

            // Before any pragma: switching the journal mode rewrites the file header, and a
            // database this build refuses must be left byte-for-byte as it was found.
            RejectForeignDatabase(connection);
            Configure(connection, isFileDatabase);
            SchemaMigrator.Migrate(connection, PersistenceSchema.Migrations);
            return new MuesliDatabase(connection, databasePath, isFileDatabase);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// A database that already has a schema but not Muesli's application id was written by an
    /// unreleased development build (their version numbers overlap this schema's) or is not a
    /// Muesli library at all. Migrating it would be a guess, so it is refused untouched.
    /// </summary>
    private static void RejectForeignDatabase(SqliteConnection connection)
    {
        var version = SchemaMigrator.ReadVersion(connection);
        if (version == 0) return;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA application_id;";
            if (Convert.ToInt32(command.ExecuteScalar() ?? 0) != PersistenceSchema.ApplicationId)
            {
                throw new UnsupportedDatabaseException(
                    "This database was written by a pre-release muesli build and cannot be opened by this one.");
            }
        }

        // A newer build's database is refused here, before any pragma can alter its header,
        // rather than later by the migrator.
        if (version > PersistenceSchema.CurrentVersion)
        {
            throw new PersistenceSchemaException(
                $"The database is at schema version {version}, which is newer than the version " +
                $"{PersistenceSchema.CurrentVersion} this build understands. Update muesli to open it.");
        }
    }

    private static void Configure(SqliteConnection connection, bool isFileDatabase)
    {
        // WAL keeps a long read (a search over the whole history) from blocking the write that
        // finishes a meeting. It is meaningless for an in-memory database.
        var pragmas = isFileDatabase
            ? "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000; PRAGMA temp_store=MEMORY;"
            : "PRAGMA busy_timeout=5000; PRAGMA temp_store=MEMORY;";
        using var command = connection.CreateCommand();
        command.CommandText = pragmas;
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Opens a transaction that later repository calls on this thread join. Nested scopes do not
    /// open a second transaction; rolling one back forces the outermost commit to fail.
    /// </summary>
    public IPersistenceTransaction BeginTransaction()
    {
        Monitor.Enter(_gate);
        try
        {
            ThrowIfDisposed();
            ThrowIfReadOnly();
            if (_ambient is not null)
            {
                return new JoinedTransaction(_ambient, _gate);
            }

            var transaction = _connection.BeginTransaction();
            _ambient = new AmbientTransaction(this, transaction, _gate);
            return _ambient;
        }
        catch
        {
            Monitor.Exit(_gate);
            throw;
        }
    }

    /// <summary>
    /// How many rows this connection has inserted, updated or deleted since it was opened. It only
    /// ever grows, and reading it touches no table, so "has anything been written since I last
    /// looked?" costs nothing however large the library is. Every write in the app goes through
    /// this one connection.
    /// </summary>
    public long ChangeCount => Read(connection =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT total_changes()";
        return Convert.ToInt64(command.ExecuteScalar());
    });

    internal T Read<T>(Func<SqliteConnection, T> work)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return work(_connection);
        }
    }

    /// <summary>
    /// Runs every repository read <paramref name="work"/> makes against one committed state of
    /// the library. Without it each query sees whatever was committed when it ran, so an answer
    /// built from several queries (a meeting, then its notes) can straddle a write made by
    /// another process. The transaction is deferred and never commits anything, so it is as
    /// valid on a read-only database as on the app's own.
    /// </summary>
    public T ReadSnapshot<T>(Func<T> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_ambient is not null || _inReadSnapshot)
            {
                return work();
            }

            using var transaction = _connection.BeginTransaction(deferred: true);
            _inReadSnapshot = true;
            try
            {
                return work();
            }
            finally
            {
                _inReadSnapshot = false;
            }
        }
    }

    private bool _inReadSnapshot;

    /// <summary>
    /// Runs <paramref name="work"/> inside the ambient transaction if there is one, and otherwise
    /// inside a transaction of its own. Multi-statement writes are therefore atomic by default.
    /// </summary>
    internal T Write<T>(Func<SqliteConnection, T> work)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (!IsPrivateChat) ThrowIfReadOnly();
            if (_ambient is not null)
            {
                return work(_connection);
            }

            using var transaction = _connection.BeginTransaction(deferred: IsPrivateChat);
            var result = work(_connection);
            transaction.Commit();
            return result;
        }
    }

    internal void Write(Action<SqliteConnection> work) =>
        Write<object?>(connection =>
        {
            work(connection);
            return null;
        });

    /// <summary>Folds the WAL back into the database file so the file alone is complete.</summary>
    public void Checkpoint()
    {
        if (!_isFileDatabase)
        {
            return;
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            ThrowIfReadOnly();
            using var command = _connection.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            command.ExecuteNonQuery();
        }
    }

    private void ClearAmbient() => _ambient = null;

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(_disposed, this);

    private void ThrowIfReadOnly()
    {
        if (IsReadOnly)
        {
            throw new PersistenceException("This database was opened read-only and cannot be written.");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _ambient?.DisposeWithoutUnlock();
            _ambient = null;

            // Pooling is off, so disposing the connection releases the file handle immediately and a
            // rollback restore or a test directory teardown can replace the database file at once.
            _connection.Dispose();
        }
    }

    private sealed class AmbientTransaction : IPersistenceTransaction
    {
        private readonly MuesliDatabase _database;
        private readonly SqliteTransaction _transaction;
        private readonly object _gate;
        private bool _completed;
        private bool _lockReleased;

        public AmbientTransaction(MuesliDatabase database, SqliteTransaction transaction, object gate)
        {
            _database = database;
            _transaction = transaction;
            _gate = gate;
        }

        public bool RollbackOnly { get; private set; }

        public void MarkRollbackOnly() => RollbackOnly = true;

        public void Commit()
        {
            if (_completed)
            {
                throw new PersistenceException("The transaction has already been completed.");
            }

            if (RollbackOnly)
            {
                Rollback();
                throw new PersistenceException(
                    "The transaction was marked rollback-only by a nested scope and cannot be committed.");
            }

            _transaction.Commit();
            Complete();
        }

        public void Rollback()
        {
            if (_completed)
            {
                return;
            }

            _transaction.Rollback();
            Complete();
        }

        /// <summary>
        /// Releases the connection lock exactly once. Completing the transaction deliberately does
        /// not unlock, so the lock is held for the whole scope and released by the using block.
        /// </summary>
        public void Dispose()
        {
            if (_lockReleased)
            {
                return;
            }

            if (!_completed)
            {
                // An escaping exception must not leave a partially written unit of work behind.
                try
                {
                    _transaction.Rollback();
                }
                catch (SqliteException)
                {
                    // The connection may already be gone; there is nothing left to undo.
                }

                Complete();
            }

            _lockReleased = true;
            Monitor.Exit(_gate);
        }

        public void DisposeWithoutUnlock()
        {
            _completed = true;
            _transaction.Dispose();
        }

        private void Complete()
        {
            _completed = true;
            _transaction.Dispose();
            _database.ClearAmbient();
        }
    }

    private sealed class JoinedTransaction : IPersistenceTransaction
    {
        private readonly AmbientTransaction _outer;
        private readonly object _gate;
        private bool _disposed;

        public JoinedTransaction(AmbientTransaction outer, object gate)
        {
            _outer = outer;
            _gate = gate;
        }

        public void Commit()
        {
            // The outermost scope decides; a nested commit only says "nothing went wrong here".
        }

        public void Rollback() => _outer.MarkRollbackOnly();

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Monitor.Exit(_gate);
        }
    }
}
