using System.Globalization;
using System.Text.Json;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// SQLite-backed store for pending transfer batches so interrupted transfers can be offered for resume on startup.
/// </summary>
public sealed class TransferQueuePersistenceService : ITransferQueuePersistenceService, IDisposable
{
    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly ILogger<TransferQueuePersistenceService> _logger;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    /// <summary>
    /// Initializes a new instance of the <see cref="TransferQueuePersistenceService"/> class.
    /// </summary>
    public TransferQueuePersistenceService(
        ISqliteConnectionFactory connectionFactory,
        ILogger<TransferQueuePersistenceService> logger)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _initialized))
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

            await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS PendingTransferQueue (
                    QueueItemId TEXT PRIMARY KEY,
                    DriveLetter TEXT NOT NULL,
                    DriveLabel TEXT NOT NULL,
                    DriveFileSystem TEXT NOT NULL,
                    DriveTotalBytes INTEGER NOT NULL,
                    DriveFreeBytes INTEGER NOT NULL,
                    DestinationPath TEXT NOT NULL,
                    ItemsJson TEXT NOT NULL,
                    EnqueuedAtUtc TEXT NOT NULL,
                    VerificationModeOverride INTEGER NULL
                );
                """;
            _ = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await EnsureVerificationModeColumnAsync(connection, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _initialized, true);
        }
        finally
        {
            _ = _initLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task SavePendingItemAsync(TransferQueueItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        string itemsJson = JsonSerializer.Serialize(item.Items);
        string enqueuedUtc = item.EnqueuedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

        await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO PendingTransferQueue (
                QueueItemId, DriveLetter, DriveLabel, DriveFileSystem, DriveTotalBytes, DriveFreeBytes, DestinationPath, ItemsJson, EnqueuedAtUtc, VerificationModeOverride)
            VALUES (
                $id, $driveLetter, $driveLabel, $driveFs, $driveTotal, $driveFree, $destPath, $itemsJson, $enqueuedAt, $verificationOverride)
            ON CONFLICT(QueueItemId) DO UPDATE SET
                DriveLetter = excluded.DriveLetter,
                DriveLabel = excluded.DriveLabel,
                DriveFileSystem = excluded.DriveFileSystem,
                DriveTotalBytes = excluded.DriveTotalBytes,
                DriveFreeBytes = excluded.DriveFreeBytes,
                DestinationPath = excluded.DestinationPath,
                ItemsJson = excluded.ItemsJson,
                EnqueuedAtUtc = excluded.EnqueuedAtUtc,
                VerificationModeOverride = excluded.VerificationModeOverride;
            """;
        _ = cmd.Parameters.AddWithValue("$id", item.Id);
        _ = cmd.Parameters.AddWithValue("$driveLetter", item.TargetDrive.DriveLetter);
        _ = cmd.Parameters.AddWithValue("$driveLabel", item.TargetDrive.DriveLabel);
        _ = cmd.Parameters.AddWithValue("$driveFs", item.TargetDrive.FileSystem);
        _ = cmd.Parameters.AddWithValue("$driveTotal", item.TargetDrive.TotalBytes);
        _ = cmd.Parameters.AddWithValue("$driveFree", item.TargetDrive.FreeBytes);
        _ = cmd.Parameters.AddWithValue("$destPath", item.DestinationPath);
        _ = cmd.Parameters.AddWithValue("$itemsJson", itemsJson);
        _ = cmd.Parameters.AddWithValue("$enqueuedAt", enqueuedUtc);
        _ = cmd.Parameters.AddWithValue(
            "$verificationOverride",
            item.VerificationModeOverride.HasValue ? (object)(int)item.VerificationModeOverride.Value : DBNull.Value);

        _ = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task RemovePendingItemAsync(string queueItemId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueItemId))
        {
            return;
        }

        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM PendingTransferQueue WHERE QueueItemId = $id;";
        _ = cmd.Parameters.AddWithValue("$id", queueItemId);
        _ = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PersistedTransferQueueBatch>> LoadPendingItemsAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        List<PersistedTransferQueueBatch> batches = [];
        await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT QueueItemId, DriveLetter, DriveLabel, DriveFileSystem, DriveTotalBytes, DriveFreeBytes, DestinationPath, ItemsJson, EnqueuedAtUtc, VerificationModeOverride
            FROM PendingTransferQueue
            ORDER BY EnqueuedAtUtc ASC;
            """;

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string queueItemId = reader.GetString(0);
            string driveLetter = reader.GetString(1);
            string driveLabel = reader.GetString(2);
            string driveFs = reader.GetString(3);
            long totalBytes = reader.GetInt64(4);
            long freeBytes = reader.GetInt64(5);
            string destPath = reader.GetString(6);
            string itemsJson = reader.GetString(7);
            string enqueuedStr = reader.GetString(8);
            CopyVerificationMode? verificationModeOverride = null;
            if (!await reader.IsDBNullAsync(9, cancellationToken).ConfigureAwait(false))
            {
                int rawMode = reader.GetInt32(9);
                if (Enum.IsDefined(typeof(CopyVerificationMode), rawMode))
                {
                    verificationModeOverride = (CopyVerificationMode)rawMode;
                }
            }

            try
            {
                List<TransferItem>? items = JsonSerializer.Deserialize<List<TransferItem>>(itemsJson);
                if (items is null || items.Count == 0)
                {
                    continue;
                }

                double usedPercent = totalBytes > 0
                    ? Math.Clamp((double)(totalBytes - freeBytes) / totalBytes * 100.0, 0.0, 100.0)
                    : 0.0;
                RemovableDrive drive = new(driveLetter, driveLabel, driveFs, totalBytes, freeBytes, usedPercent);
                DateTime enqueuedUtc = DateTime.TryParse(enqueuedStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsed)
                    ? parsed.ToUniversalTime()
                    : DateTime.UtcNow;

                batches.Add(new PersistedTransferQueueBatch(queueItemId, items, drive, destPath, enqueuedUtc, verificationModeOverride));
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Skipping corrupt persisted transfer queue row {Id}.", queueItemId);
            }
        }

        return batches;
    }

    /// <inheritdoc />
    public async Task ClearAllAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM PendingTransferQueue;";
        _ = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureVerificationModeColumnAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        bool hasColumn = false;
        await using (SqliteCommand pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(PendingTransferQueue);";
            await using SqliteDataReader reader = await pragma.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (string.Equals(reader.GetString(1), "VerificationModeOverride", StringComparison.OrdinalIgnoreCase))
                {
                    hasColumn = true;
                    break;
                }
            }
        }

        if (!hasColumn)
        {
            await using SqliteCommand alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE PendingTransferQueue ADD COLUMN VerificationModeOverride INTEGER NULL;";
            _ = await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _initLock.Dispose();
}
