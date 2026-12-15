using Microsoft.Data.Sqlite;

namespace Chimpiler.Kb.Storage;

/// <summary>
/// Owns the single SQLite connection used by the vector and graph stores.
/// The database file is shared by many processes (indexing sweeps, searches,
/// background jobs), so every connection runs in WAL mode with a generous
/// busy timeout: readers never block the writer, and writers wait for each
/// other instead of failing with "database is locked".
/// </summary>
public sealed class KbDatabase : IDisposable
{
    /// <summary>How long SQLite itself waits on a locked database before reporting busy.</summary>
    public const int BusyTimeoutMilliseconds = 30_000;

    private readonly SqliteConnection _connection;
    private SqliteTransaction? _ambientTransaction;
    private bool _initialized;

    public KbDatabase(string databasePath, bool readOnly = false)
    {
        DatabasePath = databasePath;
        ReadOnly = readOnly;
        if (readOnly && !File.Exists(databasePath))
        {
            throw new InvalidOperationException(
                $"Knowledge base at {databasePath} does not exist yet. " +
                "Run a write command first, for example: chimpiler kb init");
        }
        var directory = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!readOnly && !string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            ForeignKeys = true,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            DefaultTimeout = BusyTimeoutMilliseconds / 1000
        }.ToString());
        _connection.Open();
        ConfigureConnection();
    }

    public string DatabasePath { get; }

    public bool ReadOnly { get; }

    public SqliteConnection Connection => _connection;

    private void ConfigureConnection()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = ReadOnly
            ? $"PRAGMA busy_timeout = {BusyTimeoutMilliseconds};"
            : $"""
               PRAGMA busy_timeout = {BusyTimeoutMilliseconds};
               PRAGMA journal_mode = WAL;
               PRAGMA synchronous = NORMAL;
               """;
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Applies pending schema migrations (idempotent). When the schema is
    /// already current this performs reads only, so opening the database
    /// never takes a write lock. Read-only connections verify instead of apply.
    /// </summary>
    public void EnsureSchema()
    {
        if (_initialized)
        {
            return;
        }

        if (ReadOnly)
        {
            SqliteSchema.VerifyCurrent(_connection, DatabasePath);
        }
        else
        {
            ExecuteWithBusyRetry(() => SqliteSchema.Apply(_connection));
        }

        _initialized = true;
    }

    public SqliteCommand CreateCommand(string sql)
    {
        var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = _ambientTransaction;
        return command;
    }

    /// <summary>
    /// Runs <paramref name="work"/> inside one write transaction. All store
    /// commands created through <see cref="CreateCommand"/> enlist in it.
    /// SQLITE_BUSY is retried with backoff for up to a minute; the work must
    /// therefore be safe to run again after a rollback (pure database writes).
    /// </summary>
    public async Task ExecuteInTransactionAsync(Func<Task> work, CancellationToken cancellationToken = default)
    {
        if (ReadOnly)
        {
            throw new InvalidOperationException($"Knowledge base at {DatabasePath} was opened read-only.");
        }

        if (_ambientTransaction is not null)
        {
            await work().ConfigureAwait(false);
            return;
        }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        var delay = TimeSpan.FromMilliseconds(50);
        while (true)
        {
            try
            {
                _ambientTransaction = _connection.BeginTransaction(deferred: false);
                try
                {
                    await work().ConfigureAwait(false);
                    _ambientTransaction.Commit();
                }
                catch
                {
                    _ambientTransaction.Rollback();
                    throw;
                }
                finally
                {
                    _ambientTransaction.Dispose();
                    _ambientTransaction = null;
                }

                return;
            }
            catch (SqliteException ex) when (IsBusy(ex) && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 1000));
            }
            catch (SqliteException ex) when (IsBusy(ex))
            {
                throw LockedException(ex);
            }
        }
    }

    /// <summary>Retries a synchronous write operation while SQLite reports busy.</summary>
    public void ExecuteWithBusyRetry(Action action)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        var delay = TimeSpan.FromMilliseconds(50);
        while (true)
        {
            try
            {
                action();
                return;
            }
            catch (SqliteException ex) when (IsBusy(ex) && DateTimeOffset.UtcNow < deadline)
            {
                Thread.Sleep(delay);
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 1000));
            }
            catch (SqliteException ex) when (IsBusy(ex))
            {
                throw LockedException(ex);
            }
        }
    }

    private InvalidOperationException LockedException(SqliteException inner) =>
        new($"Knowledge base at {DatabasePath} stayed locked by another process for over a minute. " +
            "Nothing was written; retry once the other kb command finishes.", inner);

    private static bool IsBusy(SqliteException exception) =>
        exception.SqliteErrorCode == 5 || exception.SqliteExtendedErrorCode == 517;

    public void Dispose() => _connection.Dispose();
}
