using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.History.Models;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Models;
using EasyCopier.Shared.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.History;

/// <summary>
/// Provides functionality for persisting and querying file copy operation history stored in a local SQLite database file,
/// automatically recording completed transfers arriving via <see cref="TransferBatchCompletedMessage"/>.
/// </summary>
public sealed class CopyHistoryService : ICopyHistoryService, IRecipient<TransferBatchCompletedMessage>, IDisposable
{
    private const int CurrentSchemaVersion = 3;
    private const string ListSelectColumns =
        "Id, Timestamp, GameName, TargetDriveLetter, TargetDriveLabel, BytesTransferred, IsSuccess, Amount, SourcePath, DestinationPath, ErrorLog, '' AS SubFilesJson, DurationMs, StatusText";

    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly IMessenger _messenger;
    private readonly ILogger<CopyHistoryService> _logger;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int _isDisposed;

    /// <inheritdoc />
    public event EventHandler? HistoryChanged;

    /// <summary>
    /// Initializes a new instance of the <see cref="CopyHistoryService"/> class.
    /// </summary>
    public CopyHistoryService(
        ISqliteConnectionFactory connectionFactory,
        IMessenger messenger,
        ILogger<CopyHistoryService> logger)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _messenger = messenger ?? throw new ArgumentNullException(nameof(messenger));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _messenger.Register(this);
    }

    /// <inheritdoc />
    public async Task InitializeAsync()
    {
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync().ConfigureAwait(false);

            bool tableAlreadyExisted;
            await using (SqliteCommand existsCmd = connection.CreateCommand())
            {
                existsCmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'CopyHistory' LIMIT 1;";
                tableAlreadyExisted = await existsCmd.ExecuteScalarAsync().ConfigureAwait(false) is not null;
            }

            await using (SqliteCommand createCmd = connection.CreateCommand())
            {
                createCmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS CopyHistory (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Timestamp TEXT NOT NULL,
                        GameName TEXT NOT NULL,
                        TargetDriveLetter TEXT NOT NULL,
                        TargetDriveLabel TEXT NOT NULL,
                        BytesTransferred INTEGER NOT NULL,
                        IsSuccess INTEGER NOT NULL,
                        Amount INTEGER NOT NULL DEFAULT 0,
                        SourcePath TEXT NOT NULL DEFAULT '',
                        DestinationPath TEXT NOT NULL DEFAULT '',
                        ErrorLog TEXT NOT NULL DEFAULT '',
                        SubFilesJson TEXT NOT NULL DEFAULT '',
                        DurationMs INTEGER NOT NULL DEFAULT 0,
                        StatusText TEXT NOT NULL DEFAULT ''
                    );
                    CREATE INDEX IF NOT EXISTS idx_copyhistory_timestamp ON CopyHistory (Timestamp DESC);
                    CREATE TABLE IF NOT EXISTS CopyHistorySubFiles (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        HistoryId INTEGER NOT NULL,
                        RelativePath TEXT NOT NULL,
                        FOREIGN KEY (HistoryId) REFERENCES CopyHistory(Id) ON DELETE CASCADE
                    );
                    CREATE INDEX IF NOT EXISTS idx_copyhistorysubfiles_historyid ON CopyHistorySubFiles (HistoryId);
                    """;
                _ = await createCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            int userVersion = await GetUserVersionAsync(connection).ConfigureAwait(false);

            if (!tableAlreadyExisted && userVersion < CurrentSchemaVersion)
            {
                await SetUserVersionAsync(connection, transaction: null, CurrentSchemaVersion).ConfigureAwait(false);
                _logger.LogInformation("CopyHistory DB initialized at {Path} (schema v{Version})", _connectionFactory.DatabasePath, CurrentSchemaVersion);
                return;
            }

            if (userVersion < CurrentSchemaVersion)
            {
                await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync().ConfigureAwait(false);

                if (userVersion < 1)
                {
                    await UpgradeLegacyV0ToV1Async(connection, transaction).ConfigureAwait(false);
                    await SetUserVersionAsync(connection, transaction, 1).ConfigureAwait(false);
                    userVersion = 1;
                }

                if (userVersion < 2)
                {
                    await MigrateTimestampsToUtcAsync(connection, transaction).ConfigureAwait(false);
                    await SetUserVersionAsync(connection, transaction, 2).ConfigureAwait(false);
                    userVersion = 2;
                }

                if (userVersion < 3)
                {
                    await MigrateSubFilesToChildTableAsync(connection, transaction).ConfigureAwait(false);
                    await SetUserVersionAsync(connection, transaction, 3).ConfigureAwait(false);
                }

                await transaction.CommitAsync().ConfigureAwait(false);
            }

            _logger.LogInformation("CopyHistory DB initialized at {Path} (schema v{Version})", _connectionFactory.DatabasePath, CurrentSchemaVersion);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or FormatException)
        {
            _logger.LogError(ex, "Failed to initialize CopyHistory DB at {Path}", _connectionFactory.DatabasePath);
        }
        finally
        {
            _ = _writeLock.Release();
        }
    }

    private static async Task<int> GetUserVersionAsync(SqliteConnection connection)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        object? value = await cmd.ExecuteScalarAsync().ConfigureAwait(false);
        return value is null or DBNull ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    private static async Task SetUserVersionAsync(SqliteConnection connection, SqliteTransaction? transaction, int version)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        switch (version)
        {
            case 1:
                cmd.CommandText = "PRAGMA user_version = 1;";
                break;
            case 2:
                cmd.CommandText = "PRAGMA user_version = 2;";
                break;
            case 3:
                cmd.CommandText = "PRAGMA user_version = 3;";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(version));
        }

        _ = await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private async Task UpgradeLegacyV0ToV1Async(SqliteConnection connection, SqliteTransaction transaction)
    {
        string[] alterStatements =
        [
            "ALTER TABLE CopyHistory ADD COLUMN Amount INTEGER NOT NULL DEFAULT 0;",
            "ALTER TABLE CopyHistory ADD COLUMN SourcePath TEXT NOT NULL DEFAULT '';",
            "ALTER TABLE CopyHistory ADD COLUMN DestinationPath TEXT NOT NULL DEFAULT '';",
            "ALTER TABLE CopyHistory ADD COLUMN ErrorLog TEXT NOT NULL DEFAULT '';",
            "ALTER TABLE CopyHistory ADD COLUMN SubFilesJson TEXT NOT NULL DEFAULT '';",
            "ALTER TABLE CopyHistory ADD COLUMN DurationMs INTEGER NOT NULL DEFAULT 0;",
            "ALTER TABLE CopyHistory ADD COLUMN StatusText TEXT NOT NULL DEFAULT '';"
        ];

        foreach (string sql in alterStatements)
        {
            await TryAddLegacyColumnAsync(connection, transaction, sql).ConfigureAwait(false);
        }

        await using SqliteCommand indexCmd = connection.CreateCommand();
        indexCmd.Transaction = transaction;
        indexCmd.CommandText = "CREATE INDEX IF NOT EXISTS idx_copyhistory_timestamp ON CopyHistory (Timestamp DESC);";
        _ = await indexCmd.ExecuteNonQueryAsync().ConfigureAwait(false);

        _logger.LogInformation("Upgraded legacy CopyHistory schema from v0 to v1.");
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Receives only compile-time constant DDL statements from UpgradeLegacyV0ToV1Async.")]
    private static async Task TryAddLegacyColumnAsync(SqliteConnection connection, SqliteTransaction transaction, string alterSql)
    {
        try
        {
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = alterSql;
            _ = await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1 && ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase))
        {
            // Column already exists on partially migrated v0 databases.
        }
    }

    private async Task MigrateTimestampsToUtcAsync(SqliteConnection connection, SqliteTransaction transaction)
    {
        List<(int Id, string UtcTimestamp)> updates = [];

        await using (SqliteCommand selectCmd = connection.CreateCommand())
        {
            selectCmd.Transaction = transaction;
            selectCmd.CommandText = "SELECT Id, Timestamp FROM CopyHistory;";

            await using SqliteDataReader reader = await selectCmd.ExecuteReaderAsync().ConfigureAwait(false);
            while (await reader.ReadAsync().ConfigureAwait(false))
            {
                int id = reader.GetInt32(0);
                string rawTimestamp = reader.GetString(1);

                if (!DateTime.TryParse(rawTimestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsed))
                {
                    continue;
                }

                string normalizedUtc = ToUtcTimestampString(parsed);
                if (!string.Equals(rawTimestamp, normalizedUtc, StringComparison.Ordinal))
                {
                    updates.Add((id, normalizedUtc));
                }
            }
        }

        if (updates.Count == 0)
        {
            return;
        }

        await using SqliteCommand updateCmd = connection.CreateCommand();
        updateCmd.Transaction = transaction;
        updateCmd.CommandText = "UPDATE CopyHistory SET Timestamp = $timestamp WHERE Id = $id;";
        SqliteParameter timestampParam = updateCmd.Parameters.Add("$timestamp", SqliteType.Text);
        SqliteParameter idParam = updateCmd.Parameters.Add("$id", SqliteType.Integer);

        foreach ((int id, string utcTimestamp) in updates)
        {
            timestampParam.Value = utcTimestamp;
            idParam.Value = id;
            _ = await updateCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        _logger.LogInformation("Migrated {Count} CopyHistory row timestamp(s) to UTC.", updates.Count);
    }

    private async Task MigrateSubFilesToChildTableAsync(SqliteConnection connection, SqliteTransaction transaction)
    {
        List<(long HistoryId, List<string> Paths)> toMigrate = [];

        await using (SqliteCommand selectCmd = connection.CreateCommand())
        {
            selectCmd.Transaction = transaction;
            selectCmd.CommandText = "SELECT Id, SubFilesJson FROM CopyHistory WHERE SubFilesJson != '' AND SubFilesJson != '[]';";

            await using SqliteDataReader reader = await selectCmd.ExecuteReaderAsync().ConfigureAwait(false);
            while (await reader.ReadAsync().ConfigureAwait(false))
            {
                long id = reader.GetInt64(0);
                string json = reader.GetString(1);
                List<string> paths = ParseSubFilesJson(json);
                if (paths.Count > 0)
                {
                    toMigrate.Add((id, paths));
                }
            }
        }

        if (toMigrate.Count > 0)
        {
            await InsertSubFilesAsync(connection, transaction, toMigrate).ConfigureAwait(false);
        }

        await using SqliteCommand clearCmd = connection.CreateCommand();
        clearCmd.Transaction = transaction;
        clearCmd.CommandText = "UPDATE CopyHistory SET SubFilesJson = '' WHERE SubFilesJson != '';";
        _ = await clearCmd.ExecuteNonQueryAsync().ConfigureAwait(false);

        _logger.LogInformation("Migrated sub-file lists for {Count} CopyHistory record(s) to CopyHistorySubFiles.", toMigrate.Count);
    }

    /// <inheritdoc />
    public void Receive(TransferBatchCompletedMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (Volatile.Read(ref _isDisposed) != 0 || message.IsDryRun)
        {
            return;
        }

        _ = PersistBatchAsync(message);
    }

    /// <summary>
    /// Persists all item outcomes carried by a <see cref="TransferBatchCompletedMessage"/> in a single database transaction.
    /// </summary>
    public async Task PersistBatchAsync(TransferBatchCompletedMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (message.IsDryRun)
        {
            return;
        }

        if (message.ItemResults is { Count: > 0 })
        {
            List<CopyHistoryRecord> batch = new(message.ItemResults.Count);
            foreach (TransferCompletedItemDescriptor item in message.ItemResults)
            {
                long durationMs = (long)Math.Max(0, (item.Duration == TimeSpan.Zero ? message.Duration : item.Duration).TotalMilliseconds);
                string statusText = !string.IsNullOrWhiteSpace(item.StatusText)
                    ? item.StatusText
                    : item.IsSuccess ? "Completed" : "Failed";

                batch.Add(new CopyHistoryRecord(
                    Id: 0,
                    Timestamp: item.Timestamp == default ? DateTime.UtcNow : ToUtcDateTime(item.Timestamp),
                    GameName: item.ItemName,
                    TargetDriveLetter: message.TargetDriveLetter,
                    TargetDriveLabel: message.TargetDriveLabel,
                    BytesTransferred: item.BytesTransferred,
                    IsSuccess: item.IsSuccess,
                    Amount: item.Amount,
                    SourcePath: item.SourcePath,
                    DestinationPath: item.DestinationPath,
                    ErrorLog: item.ErrorLog,
                    SubFilesJson: item.SubFilesJson,
                    DurationMs: durationMs,
                    StatusText: statusText)
                {
                    BatchAmount = item.BatchAmount
                });
            }

            await AddRecordsAsync(batch).ConfigureAwait(false);
        }
        else
        {
            int totalItems = message.SuccessCount + message.FailureCount;
            bool isSuccess = message.FailureCount == 0;
            CopyHistoryRecord summary = new(
                Id: 0,
                Timestamp: DateTime.UtcNow,
                GameName: totalItems > 0 ? $"Transfer Batch ({totalItems} item(s))" : "Transfer Batch",
                TargetDriveLetter: message.TargetDriveLetter,
                TargetDriveLabel: message.TargetDriveLabel,
                BytesTransferred: message.TotalBytesTransferred,
                IsSuccess: isSuccess,
                Amount: 0,
                DurationMs: (long)Math.Max(0, message.Duration.TotalMilliseconds),
                StatusText: isSuccess ? "Completed" : "Failed");

            await AddRecordAsync(summary).ConfigureAwait(false);
        }

        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc />
    public Task AddRecordAsync(CopyHistoryRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return AddRecordsAsync((CopyHistoryRecord[])[record]);
    }

    /// <inheritdoc />
    public async Task AddRecordsAsync(IEnumerable<CopyHistoryRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        List<CopyHistoryRecord> batch = records as List<CopyHistoryRecord> ?? [.. records];
        if (batch.Count == 0)
        {
            return;
        }

        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync().ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync().ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO CopyHistory (Timestamp, GameName, TargetDriveLetter, TargetDriveLabel, BytesTransferred, IsSuccess, Amount, SourcePath, DestinationPath, ErrorLog, SubFilesJson, DurationMs, StatusText)
                VALUES ($timestamp, $gameName, $targetDriveLetter, $targetDriveLabel, $bytesTransferred, $isSuccess, $amount, $sourcePath, $destinationPath, $errorLog, '', $durationMs, $statusText);
                SELECT last_insert_rowid();
                """;

            SqliteParameter timestampParam = command.Parameters.Add("$timestamp", SqliteType.Text);
            SqliteParameter gameNameParam = command.Parameters.Add("$gameName", SqliteType.Text);
            SqliteParameter targetDriveLetterParam = command.Parameters.Add("$targetDriveLetter", SqliteType.Text);
            SqliteParameter targetDriveLabelParam = command.Parameters.Add("$targetDriveLabel", SqliteType.Text);
            SqliteParameter bytesTransferredParam = command.Parameters.Add("$bytesTransferred", SqliteType.Integer);
            SqliteParameter isSuccessParam = command.Parameters.Add("$isSuccess", SqliteType.Integer);
            SqliteParameter amountParam = command.Parameters.Add("$amount", SqliteType.Integer);
            SqliteParameter sourcePathParam = command.Parameters.Add("$sourcePath", SqliteType.Text);
            SqliteParameter destinationPathParam = command.Parameters.Add("$destinationPath", SqliteType.Text);
            SqliteParameter errorLogParam = command.Parameters.Add("$errorLog", SqliteType.Text);
            SqliteParameter durationMsParam = command.Parameters.Add("$durationMs", SqliteType.Integer);
            SqliteParameter statusTextParam = command.Parameters.Add("$statusText", SqliteType.Text);

            List<(long HistoryId, List<string> Paths)> subFilesBatch = [];

            foreach (CopyHistoryRecord record in batch)
            {
                ArgumentNullException.ThrowIfNull(record);

                string normalizedStatus = !string.IsNullOrWhiteSpace(record.StatusText)
                    ? record.StatusText
                    : record.IsSuccess ? "Completed" : "Failed";

                timestampParam.Value = ToUtcTimestampString(record.Timestamp);
                gameNameParam.Value = record.GameName;
                targetDriveLetterParam.Value = record.TargetDriveLetter;
                targetDriveLabelParam.Value = record.TargetDriveLabel;
                bytesTransferredParam.Value = record.BytesTransferred;
                isSuccessParam.Value = record.IsSuccess ? 1 : 0;
                amountParam.Value = record.Amount;
                sourcePathParam.Value = record.SourcePath;
                destinationPathParam.Value = record.DestinationPath;
                errorLogParam.Value = record.ErrorLog;
                durationMsParam.Value = Math.Max(0, record.DurationMs);
                statusTextParam.Value = normalizedStatus;

                object? insertedIdObj = await command.ExecuteScalarAsync().ConfigureAwait(false);
                long insertedId = insertedIdObj is null or DBNull ? 0 : Convert.ToInt64(insertedIdObj, CultureInfo.InvariantCulture);

                if (insertedId > 0)
                {
                    List<string> subFiles = ParseSubFilesJson(record.SubFilesJson);
                    if (subFiles.Count > 0)
                    {
                        subFilesBatch.Add((insertedId, subFiles));
                    }
                }
            }

            if (subFilesBatch.Count > 0)
            {
                await InsertSubFilesAsync(connection, transaction, subFilesBatch).ConfigureAwait(false);
            }

            await transaction.CommitAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or FormatException)
        {
            _logger.LogError(ex, "Failed to insert {Count} copy history record(s)", batch.Count);
        }
        finally
        {
            _ = _writeLock.Release();
        }
    }

    private static async Task InsertSubFilesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        List<(long HistoryId, List<string> Paths)> batches)
    {
        await using SqliteCommand insertCmd = connection.CreateCommand();
        insertCmd.Transaction = transaction;
        insertCmd.CommandText = """
            INSERT INTO CopyHistorySubFiles (HistoryId, RelativePath)
            VALUES ($historyId, $relativePath);
            """;

        SqliteParameter historyIdParam = insertCmd.Parameters.Add("$historyId", SqliteType.Integer);
        SqliteParameter pathParam = insertCmd.Parameters.Add("$relativePath", SqliteType.Text);

        foreach ((long historyId, List<string> paths) in batches)
        {
            historyIdParam.Value = historyId;
            foreach (string relativePath in paths)
            {
                if (string.IsNullOrWhiteSpace(relativePath))
                {
                    continue;
                }

                pathParam.Value = relativePath;
                _ = await insertCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
        }
    }

    private static List<string> ParseSubFilesJson(string? subFilesJson)
    {
        if (string.IsNullOrWhiteSpace(subFilesJson) || string.Equals(subFilesJson, "[]", StringComparison.Ordinal))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(subFilesJson) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return [];
        }
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Internal helper receiving compile-time constant where-clause fragments with parameterized values.")]
    private async Task<List<CopyHistoryRecord>> QueryRecordsInternalAsync(string? whereClause = null, Action<SqliteCommand>? parameterBinder = null)
    {
        List<CopyHistoryRecord> records = [];
        try
        {
            await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync().ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = whereClause != null
                ? $"SELECT {ListSelectColumns} FROM CopyHistory WHERE {whereClause} ORDER BY Timestamp DESC"
                : $"SELECT {ListSelectColumns} FROM CopyHistory ORDER BY Timestamp DESC";

            parameterBinder?.Invoke(command);

            await using SqliteDataReader reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
            while (await reader.ReadAsync().ConfigureAwait(false))
            {
                CopyHistoryRecord? rec = ParseRecord(reader);
                if (rec != null)
                {
                    records.Add(rec);
                }
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or FormatException)
        {
            _logger.LogError(ex, "Failed to execute query on copy history records");
        }

        return records;
    }

    /// <inheritdoc />
    public async Task<List<CopyHistoryRecord>> GetRecordsByWeekAsync(DateTime startOfWeek, DateTime endOfWeek)
    {
        DateTime start = startOfWeek.Date;
        DateTime end = endOfWeek.Date.AddDays(1);

        return await QueryRecordsInternalAsync(
            "Timestamp >= $start AND Timestamp < $end",
            cmd =>
            {
                _ = cmd.Parameters.AddWithValue("$start", ToUtcTimestampString(start));
                _ = cmd.Parameters.AddWithValue("$end", ToUtcTimestampString(end));
            }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<List<DateTime>> GetAvailableWeeksAsync()
    {
        HashSet<DateTime> startOfWeeks = [];

        try
        {
            await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync().ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT DISTINCT date(Timestamp, 'localtime') AS LocalDay
                FROM CopyHistory
                WHERE date(Timestamp, 'localtime') IS NOT NULL
                ORDER BY LocalDay DESC;
                """;

            await using SqliteDataReader reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
            while (await reader.ReadAsync().ConfigureAwait(false))
            {
                string? localDayStr = await reader.IsDBNullAsync(0).ConfigureAwait(false) ? null : reader.GetString(0);
                if (DateTime.TryParseExact(localDayStr, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date))
                {
                    int diff = (7 + (date.DayOfWeek - DayOfWeek.Sunday)) % 7;
                    _ = startOfWeeks.Add(date.AddDays(-diff).Date);
                }
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or FormatException)
        {
            _logger.LogError(ex, "Failed to query available weeks from CopyHistory");
        }

        List<DateTime> sortedWeeks = [.. startOfWeeks];
        sortedWeeks.Sort((a, b) => b.CompareTo(a));
        return sortedWeeks;
    }

    /// <inheritdoc />
    public async Task<List<CopyHistoryRecord>> GetRecordsByMonthAsync(int year, int month)
    {
        DateTime start = new(year, month, 1, 0, 0, 0, DateTimeKind.Local);
        DateTime end = start.AddMonths(1);

        return await QueryRecordsInternalAsync(
            "Timestamp >= $start AND Timestamp < $end",
            cmd =>
            {
                _ = cmd.Parameters.AddWithValue("$start", ToUtcTimestampString(start));
                _ = cmd.Parameters.AddWithValue("$end", ToUtcTimestampString(end));
            }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<List<(int Year, int Month)>> GetAvailableMonthsAsync()
    {
        List<(int Year, int Month)> months = [];

        try
        {
            await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync().ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT DISTINCT strftime('%Y-%m', Timestamp, 'localtime') AS YearMonth
                FROM CopyHistory
                WHERE strftime('%Y-%m', Timestamp, 'localtime') IS NOT NULL
                ORDER BY YearMonth DESC;
                """;

            await using SqliteDataReader reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
            while (await reader.ReadAsync().ConfigureAwait(false))
            {
                string? yearMonthStr = await reader.IsDBNullAsync(0).ConfigureAwait(false) ? null : reader.GetString(0);
                if (DateTime.TryParseExact(yearMonthStr, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed))
                {
                    months.Add((parsed.Year, parsed.Month));
                }
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or FormatException)
        {
            _logger.LogError(ex, "Failed to query available months from CopyHistory");
        }

        return months;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetRecordSubFilesAsync(int recordId, CancellationToken cancellationToken = default)
    {
        if (recordId <= 0)
        {
            return [];
        }

        List<string> subFiles = [];

        try
        {
            await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

            await using (SqliteCommand command = connection.CreateCommand())
            {
                command.CommandText = "SELECT RelativePath FROM CopyHistorySubFiles WHERE HistoryId = $id ORDER BY Id;";
                _ = command.Parameters.AddWithValue("$id", recordId);

                await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (!await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false))
                    {
                        subFiles.Add(reader.GetString(0));
                    }
                }
            }

            if (subFiles.Count == 0)
            {
                await using SqliteCommand fallbackCmd = connection.CreateCommand();
                fallbackCmd.CommandText = "SELECT SubFilesJson FROM CopyHistory WHERE Id = $id LIMIT 1;";
                _ = fallbackCmd.Parameters.AddWithValue("$id", recordId);

                string? rawJson = (await fallbackCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))?.ToString();
                if (!string.IsNullOrWhiteSpace(rawJson))
                {
                    return ParseSubFilesJson(rawJson);
                }
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or FormatException)
        {
            _logger.LogError(ex, "Failed to load sub-files for CopyHistory record {RecordId}", recordId);
        }

        return subFiles;
    }

    /// <inheritdoc />
    public async Task<(int TotalItems, int SuccessfulItems, long TotalBytes, int TotalAmount)> GetStatsAsync(DateTime startDate, DateTime endDate)
    {
        try
        {
            await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync().ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT 
                    COUNT(*), 
                    COALESCE(SUM(CASE WHEN IsSuccess = 1 THEN 1 ELSE 0 END), 0),
                    COALESCE(SUM(BytesTransferred), 0),
                    COALESCE(SUM(Amount), 0)
                FROM CopyHistory 
                WHERE Timestamp >= $start AND Timestamp < $end
                """;

            _ = command.Parameters.AddWithValue("$start", ToUtcTimestampString(startDate));
            _ = command.Parameters.AddWithValue("$end", ToUtcTimestampString(endDate));

            await using SqliteDataReader reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
            if (await reader.ReadAsync().ConfigureAwait(false))
            {
                return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt32(3));
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or FormatException)
        {
            _logger.LogError(ex, "Failed to compute stats for date range {Start} - {End}", startDate, endDate);
        }

        return (0, 0, 0L, 0);
    }

    private static (string WhereClause, List<SqliteParameter> Parameters) BuildWhereClause(
        DateTime? startDate,
        DateTime? endDate,
        TransferStatus? statusFilter,
        string? searchPattern)
    {
        List<string> conditions = [];
        List<SqliteParameter> parameters = [];

        if (startDate.HasValue)
        {
            conditions.Add("Timestamp >= $startDate");
            parameters.Add(new SqliteParameter("$startDate", ToUtcTimestampString(startDate.Value)));
        }

        if (endDate.HasValue)
        {
            conditions.Add("Timestamp < $endDate");
            parameters.Add(new SqliteParameter("$endDate", ToUtcTimestampString(endDate.Value)));
        }

        if (statusFilter.HasValue)
        {
            switch (statusFilter.Value)
            {
                case TransferStatus.Completed:
                    conditions.Add("(LOWER(StatusText) = 'completed' OR (StatusText = '' AND IsSuccess = 1))");
                    break;
                case TransferStatus.Failed:
                    conditions.Add("(LOWER(StatusText) = 'failed' OR (StatusText = '' AND IsSuccess = 0))");
                    break;
                case TransferStatus.Skipped:
                    conditions.Add("LOWER(StatusText) = 'skipped'");
                    break;
                case TransferStatus.Cancelled:
                    conditions.Add("LOWER(StatusText) = 'cancelled'");
                    break;
            }
        }

        if (!string.IsNullOrWhiteSpace(searchPattern))
        {
            conditions.Add("(GameName LIKE $search OR TargetDriveLetter LIKE $search OR TargetDriveLabel LIKE $search)");
            parameters.Add(new SqliteParameter("$search", $"%{searchPattern.Trim()}%"));
        }

        string whereClause = conditions.Count > 0 ? "WHERE " + string.Join(" AND ", conditions) : string.Empty;
        return (whereClause, parameters);
    }

    private CopyHistoryRecord? ParseRecord(SqliteDataReader reader)
    {
        string timestampStr = reader.GetString(1);
        if (DateTime.TryParse(timestampStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime timestamp))
        {
            return new CopyHistoryRecord(
                reader.GetInt32(0),
                ToUtcDateTime(timestamp),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt64(5),
                reader.GetInt32(6) == 1,
                reader.IsDBNull(7) ? 0 : reader.GetInt32(7),
                reader.IsDBNull(8) ? string.Empty : reader.GetString(8),
                reader.IsDBNull(9) ? string.Empty : reader.GetString(9),
                reader.IsDBNull(10) ? string.Empty : reader.GetString(10),
                reader.IsDBNull(11) ? string.Empty : reader.GetString(11),
                reader.IsDBNull(12) ? 0L : reader.GetInt64(12),
                reader.IsDBNull(13) ? string.Empty : reader.GetString(13));
        }

        _logger.LogWarning("Failed to parse Timestamp '{TimestampStr}' in CopyHistory", timestampStr);
        return null;
    }

    private static DateTime ToUtcDateTime(DateTime timestamp) => timestamp.Kind switch
    {
        DateTimeKind.Utc => timestamp,
        DateTimeKind.Local => timestamp.ToUniversalTime(),
        _ => DateTime.SpecifyKind(timestamp, DateTimeKind.Local).ToUniversalTime()
    };

    private static string ToUtcTimestampString(DateTime timestamp) =>
        ToUtcDateTime(timestamp).ToString("O", CultureInfo.InvariantCulture);

    private static string BuildOrderByClause(HistorySortColumn sortBy, bool sortDescending)
    {
        string direction = sortDescending ? "DESC" : "ASC";
        return sortBy switch
        {
            HistorySortColumn.GameName => $"ORDER BY GameName COLLATE NOCASE {direction}, Timestamp DESC",
            HistorySortColumn.Status => $"ORDER BY COALESCE(NULLIF(StatusText, ''), CASE WHEN IsSuccess = 1 THEN 'Completed' ELSE 'Failed' END) COLLATE NOCASE {direction}, Timestamp DESC",
            HistorySortColumn.BytesTransferred => $"ORDER BY BytesTransferred {direction}, Timestamp DESC",
            HistorySortColumn.Amount => $"ORDER BY Amount {direction}, Timestamp DESC",
            HistorySortColumn.DurationMs => $"ORDER BY DurationMs {direction}, Timestamp DESC",
            _ => $"ORDER BY Timestamp {direction}"
        };
    }

    /// <inheritdoc />
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Parameterized query using internally constructed WHERE/ORDER BY clauses with compile-time constants.")]
    public async Task<PagedResult<CopyHistoryRecord>> GetPagedRecordsAsync(
        DateTime? startDate = null,
        DateTime? endDate = null,
        TransferStatus? statusFilter = null,
        string? searchPattern = null,
        int page = 1,
        int pageSize = 50,
        HistorySortColumn sortBy = HistorySortColumn.Timestamp,
        bool sortDescending = true,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Max(1, pageSize);
        int offset = (page - 1) * pageSize;

        (string whereClause, List<SqliteParameter> parameters) = BuildWhereClause(startDate, endDate, statusFilter, searchPattern);
        string orderByClause = BuildOrderByClause(sortBy, sortDescending);

        try
        {
            await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

            int totalCount = 0;
            await using (SqliteCommand countCmd = connection.CreateCommand())
            {
                countCmd.CommandText = $"SELECT COUNT(*) FROM CopyHistory {whereClause}";
                foreach (SqliteParameter p in parameters)
                {
                    _ = countCmd.Parameters.AddWithValue(p.ParameterName, p.Value);
                }

                object? scalar = await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (scalar is long countLong)
                {
                    totalCount = (int)countLong;
                }
                else if (scalar is int countInt)
                {
                    totalCount = countInt;
                }
            }

            List<CopyHistoryRecord> records = [];
            await using (SqliteCommand queryCmd = connection.CreateCommand())
            {
                queryCmd.CommandText = $"""
                    SELECT {ListSelectColumns}
                    FROM CopyHistory
                    {whereClause}
                    {orderByClause}
                    LIMIT $pageSize OFFSET $offset
                    """;

                foreach (SqliteParameter p in parameters)
                {
                    _ = queryCmd.Parameters.AddWithValue(p.ParameterName, p.Value);
                }

                _ = queryCmd.Parameters.AddWithValue("$pageSize", pageSize);
                _ = queryCmd.Parameters.AddWithValue("$offset", offset);

                await using SqliteDataReader reader = await queryCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    CopyHistoryRecord? rec = ParseRecord(reader);
                    if (rec != null)
                    {
                        records.Add(rec);
                    }
                }
            }

            return new PagedResult<CopyHistoryRecord>(records, totalCount, page, pageSize);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or FormatException)
        {
            _logger.LogError(ex, "Failed to fetch paginated copy history records (page {Page}, size {Size})", page, pageSize);
            return new PagedResult<CopyHistoryRecord>([], 0, page, pageSize);
        }
    }

    /// <inheritdoc />
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Parameterized query using internally constructed WHERE clauses with parameter objects.")]
    public async Task<(int TotalItems, int SuccessfulItems, long TotalBytes, int TotalAmount)> GetFilteredStatsAsync(
        DateTime? startDate = null,
        DateTime? endDate = null,
        TransferStatus? statusFilter = null,
        string? searchPattern = null,
        CancellationToken cancellationToken = default)
    {
        (string whereClause, List<SqliteParameter> parameters) = BuildWhereClause(startDate, endDate, statusFilter, searchPattern);

        try
        {
            await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT 
                    COUNT(*), 
                    COALESCE(SUM(CASE WHEN IsSuccess = 1 THEN 1 ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN IsSuccess = 1 THEN BytesTransferred ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN IsSuccess = 1 THEN Amount ELSE 0 END), 0)
                FROM CopyHistory
                {whereClause}
                """;

            foreach (SqliteParameter p in parameters)
            {
                _ = command.Parameters.AddWithValue(p.ParameterName, p.Value);
            }

            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt32(3));
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or FormatException)
        {
            _logger.LogError(ex, "Failed to compute filtered history stats");
        }

        return (0, 0, 0L, 0);
    }

    /// <inheritdoc />
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Parameterized query using internally constructed WHERE/ORDER BY clauses with compile-time constants.")]
    public async Task<List<CopyHistoryRecord>> GetAllFilteredRecordsAsync(
        DateTime? startDate = null,
        DateTime? endDate = null,
        TransferStatus? statusFilter = null,
        string? searchPattern = null,
        HistorySortColumn sortBy = HistorySortColumn.Timestamp,
        bool sortDescending = true,
        CancellationToken cancellationToken = default)
    {
        (string whereClause, List<SqliteParameter> parameters) = BuildWhereClause(startDate, endDate, statusFilter, searchPattern);
        string orderByClause = BuildOrderByClause(sortBy, sortDescending);
        List<CopyHistoryRecord> records = [];

        try
        {
            await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT {ListSelectColumns}
                FROM CopyHistory
                {whereClause}
                {orderByClause}
                """;

            foreach (SqliteParameter p in parameters)
            {
                _ = command.Parameters.AddWithValue(p.ParameterName, p.Value);
            }

            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                CopyHistoryRecord? rec = ParseRecord(reader);
                if (rec != null)
                {
                    records.Add(rec);
                }
            }

            if (records.Count > 0)
            {
                await HydrateSubFilesForExportAsync(connection, records, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or FormatException)
        {
            _logger.LogError(ex, "Failed to fetch all filtered history records");
        }

        return records;
    }

    private static async Task HydrateSubFilesForExportAsync(
        SqliteConnection connection,
        List<CopyHistoryRecord> records,
        CancellationToken cancellationToken)
    {
        Dictionary<int, int> indexById = new(records.Count);
        for (int i = 0; i < records.Count; i++)
        {
            indexById[records[i].Id] = i;
        }

        Dictionary<int, List<string>> subFilesById = [];
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT HistoryId, RelativePath FROM CopyHistorySubFiles ORDER BY HistoryId, Id;";

        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            int historyId = reader.GetInt32(0);
            if (!indexById.ContainsKey(historyId))
            {
                continue;
            }

            if (!subFilesById.TryGetValue(historyId, out List<string>? list))
            {
                list = [];
                subFilesById[historyId] = list;
            }

            if (!await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false))
            {
                list.Add(reader.GetString(1));
            }
        }

        foreach ((int historyId, List<string> paths) in subFilesById)
        {
            int idx = indexById[historyId];
            records[idx] = records[idx] with { SubFilesJson = JsonSerializer.Serialize(paths) };
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        _messenger.UnregisterAll(this);
        _writeLock.Dispose();
    }
}
