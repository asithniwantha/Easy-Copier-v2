using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace EasyCopier.Shared.Persistence;

/// <summary>
/// Default <see cref="ISqliteConnectionFactory"/> targeting <c>%AppData%\EasyCopier\history.db</c>,
/// with an injectable connection-string overload for headless in-memory unit testing.
/// </summary>
public sealed class SqliteConnectionFactory : ISqliteConnectionFactory
{
    private const string DatabaseFileName = "history.db";
    private const string BusyTimeoutPragmaSql = "PRAGMA busy_timeout = 5000;";
    private const string FileConnectionPragmaSql = "PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL;";

    private readonly bool _isInMemory;
    private int _walConfigured;

    /// <inheritdoc />
    public string DatabasePath { get; }

    /// <inheritdoc />
    public string ConnectionString { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="SqliteConnectionFactory"/> class targeting <c>%AppData%\EasyCopier\history.db</c>.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public SqliteConnectionFactory()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string appFolder = Path.Combine(appData, "EasyCopier");
        _ = Directory.CreateDirectory(appFolder);

        DatabasePath = Path.Combine(appFolder, DatabaseFileName);
        ConnectionString = $"Data Source={DatabasePath}";
        _isInMemory = false;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SqliteConnectionFactory"/> class using a custom connection string (for tests).
    /// </summary>
    /// <param name="connectionString">Explicit SQLite connection string (e.g., an in-memory shared cache database).</param>
    /// <param name="databasePath">Optional logical database path label for diagnostics.</param>
    public SqliteConnectionFactory(string connectionString, string? databasePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ConnectionString = connectionString;
        DatabasePath = databasePath ?? ":memory:";
        _isInMemory = string.Equals(DatabasePath, ":memory:", StringComparison.OrdinalIgnoreCase)
            || connectionString.Contains("Mode=Memory", StringComparison.OrdinalIgnoreCase)
            || connectionString.Contains(":memory:", StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public SqliteConnection CreateConnection() => new(ConnectionString);

    /// <inheritdoc />
    public async Task<SqliteConnection> CreateOpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        SqliteConnection connection = CreateConnection();
        bool enableWal = false;

        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using (SqliteCommand timeoutCommand = connection.CreateCommand())
            {
                if (_isInMemory)
                {
                    timeoutCommand.CommandText = BusyTimeoutPragmaSql;
                }
                else
                {
                    timeoutCommand.CommandText = FileConnectionPragmaSql;
                }

                _ = await timeoutCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (!_isInMemory && Interlocked.CompareExchange(ref _walConfigured, 1, 0) == 0)
            {
                enableWal = true;
                await using SqliteCommand walCommand = connection.CreateCommand();
                walCommand.CommandText = "PRAGMA journal_mode = WAL;";
                _ = await walCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            return connection;
        }
        catch
        {
            if (enableWal)
            {
                _ = Interlocked.Exchange(ref _walConfigured, 0);
            }

            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public void CheckpointWal()
    {
        if (_isInMemory || string.IsNullOrWhiteSpace(DatabasePath) || !File.Exists(DatabasePath))
        {
            return;
        }

        try
        {
            using SqliteConnection connection = CreateConnection();
            connection.Open();
            using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA wal_checkpoint(TRUNCATE);";
            _ = cmd.ExecuteNonQuery();
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Best-effort checkpoint during shutdown; WAL remains valid on next startup if locked.
        }
    }
}
