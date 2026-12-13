using System.Globalization;
using EasyCopier.Shared.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// SQLite-backed source XXHash64 checksum manifest cache owned by the TransferQueue slice.
/// </summary>
public sealed class SourceChecksumCacheService : ISourceChecksumCacheService, IDisposable
{
    private const string TableName = "SourceChecksumCache";

    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly ILogger<SourceChecksumCacheService> _logger;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    /// <summary>
    /// Initializes a new instance of the <see cref="SourceChecksumCacheService"/> class.
    /// </summary>
    public SourceChecksumCacheService(
        ISqliteConnectionFactory connectionFactory,
        ILogger<SourceChecksumCacheService> logger)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(logger);

        _connectionFactory = connectionFactory;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<ulong?> TryGetHashAsync(
        string sourceFilePath,
        long fileLength,
        DateTime lastWriteTimeUtc,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath))
        {
            return null;
        }

        try
        {
            await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
            string key = NormalizePath(sourceFilePath);

            using SqliteConnection connection = _connectionFactory.CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT FileLength, LastWriteTimeUtcTicks, XxHash64
                FROM {TableName}
                WHERE NormalizedPath = @Path
                LIMIT 1;
                """;
            _ = command.Parameters.AddWithValue("@Path", key);

            using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            long cachedLength = reader.GetInt64(0);
            long cachedTicks = reader.GetInt64(1);
            if (cachedLength != fileLength || cachedTicks != lastWriteTimeUtc.Ticks)
            {
                return null;
            }

            string hex = reader.GetString(2);
            return ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong parsed)
                ? parsed
                : null;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Could not read cached XXHash64 for {Path}", sourceFilePath);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task SetHashAsync(
        string sourceFilePath,
        long fileLength,
        DateTime lastWriteTimeUtc,
        ulong hash,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath))
        {
            return;
        }

        try
        {
            await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
            string key = NormalizePath(sourceFilePath);

            using SqliteConnection connection = _connectionFactory.CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"""
                INSERT OR REPLACE INTO {TableName} (
                    NormalizedPath, FileLength, LastWriteTimeUtcTicks, XxHash64, UpdatedUtcTicks)
                VALUES (
                    @Path, @Length, @Ticks, @Hash, @UpdatedTicks);
                """;
            _ = command.Parameters.AddWithValue("@Path", key);
            _ = command.Parameters.AddWithValue("@Length", fileLength);
            _ = command.Parameters.AddWithValue("@Ticks", lastWriteTimeUtc.Ticks);
            _ = command.Parameters.AddWithValue("@Hash", hash.ToString("X16", CultureInfo.InvariantCulture));
            _ = command.Parameters.AddWithValue("@UpdatedTicks", DateTime.UtcNow.Ticks);

            _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Could not persist cached XXHash64 for {Path}", sourceFilePath);
        }
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            using SqliteConnection connection = _connectionFactory.CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"""
                CREATE TABLE IF NOT EXISTS {TableName} (
                    NormalizedPath TEXT PRIMARY KEY,
                    FileLength INTEGER NOT NULL,
                    LastWriteTimeUtcTicks INTEGER NOT NULL,
                    XxHash64 TEXT NOT NULL,
                    UpdatedUtcTicks INTEGER NOT NULL
                );
                """;
            _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _ = _initLock.Release();
        }
    }

    private static string NormalizePath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();

    /// <inheritdoc />
    public void Dispose() => _initLock.Dispose();
}

