using System.Globalization;
using EasyCopier.Features.SmartAdder.Models;
using EasyCopier.Shared.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.SmartAdder;

/// <summary>
/// Service for persisting Smart Adder calculator history to the local SQLite database (<c>SmartAdderHistory</c> table).
/// </summary>
public sealed class SmartAdderHistoryService : ISmartAdderHistoryService
{
    private const int CurrentSchemaVersion = 1;
    private const string SchemaComponentName = "SmartAdderHistory";

    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly ILogger<SmartAdderHistoryService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SmartAdderHistoryService"/> class.
    /// </summary>
    /// <param name="connectionFactory">Factory for creating SQLite connections.</param>
    /// <param name="logger">Logger instance for operational diagnostic output.</param>
    public SmartAdderHistoryService(
        ISqliteConnectionFactory connectionFactory,
        ILogger<SmartAdderHistoryService> logger)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(logger);

        _connectionFactory = connectionFactory;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task InitializeAsync()
    {
        try
        {
            await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync().ConfigureAwait(false);

            await using (SqliteCommand command = connection.CreateCommand())
            {
                command.CommandText = """
                    CREATE TABLE IF NOT EXISTS SmartAdderHistory (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Timestamp TEXT NOT NULL,
                        EntriesJson TEXT NOT NULL,
                        Total REAL NOT NULL
                    );
                    CREATE TABLE IF NOT EXISTS SchemaVersions (
                        Component TEXT PRIMARY KEY,
                        Version INTEGER NOT NULL
                    );
                    """;

                _ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            int version = await GetSchemaVersionAsync(connection).ConfigureAwait(false);
            if (version < CurrentSchemaVersion)
            {
                await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync().ConfigureAwait(false);
                await MigrateTimestampsToUtcAsync(connection, transaction).ConfigureAwait(false);
                await SetSchemaVersionAsync(connection, transaction, CurrentSchemaVersion).ConfigureAwait(false);
                await transaction.CommitAsync().ConfigureAwait(false);
            }

            _logger.LogInformation("SmartAdderHistory table initialized at {Path}", _connectionFactory.DatabasePath);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or FormatException)
        {
            _logger.LogError(ex, "Failed to initialize SmartAdderHistory table at {Path}", _connectionFactory.DatabasePath);
        }
    }

    private static async Task<int> GetSchemaVersionAsync(SqliteConnection connection)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Version FROM SchemaVersions WHERE Component = $component LIMIT 1;";
        _ = cmd.Parameters.AddWithValue("$component", SchemaComponentName);
        object? result = await cmd.ExecuteScalarAsync().ConfigureAwait(false);
        return result is null or DBNull ? 0 : Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private static async Task SetSchemaVersionAsync(SqliteConnection connection, SqliteTransaction transaction, int version)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO SchemaVersions (Component, Version)
            VALUES ($component, $version)
            ON CONFLICT(Component) DO UPDATE SET Version = excluded.Version;
            """;
        _ = cmd.Parameters.AddWithValue("$component", SchemaComponentName);
        _ = cmd.Parameters.AddWithValue("$version", version);
        _ = await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private async Task MigrateTimestampsToUtcAsync(SqliteConnection connection, SqliteTransaction transaction)
    {
        List<(int Id, string UtcTimestamp)> updates = [];

        await using (SqliteCommand selectCmd = connection.CreateCommand())
        {
            selectCmd.Transaction = transaction;
            selectCmd.CommandText = "SELECT Id, Timestamp FROM SmartAdderHistory;";

            await using SqliteDataReader reader = await selectCmd.ExecuteReaderAsync().ConfigureAwait(false);
            while (await reader.ReadAsync().ConfigureAwait(false))
            {
                int id = reader.GetInt32(0);
                string rawTimestamp = reader.GetString(1);

                if (!DateTime.TryParse(rawTimestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsed))
                {
                    continue;
                }

                string utcTimestamp = ToUtcTimestampString(parsed);
                if (!string.Equals(rawTimestamp, utcTimestamp, StringComparison.Ordinal))
                {
                    updates.Add((id, utcTimestamp));
                }
            }
        }

        if (updates.Count == 0)
        {
            return;
        }

        await using SqliteCommand updateCmd = connection.CreateCommand();
        updateCmd.Transaction = transaction;
        updateCmd.CommandText = "UPDATE SmartAdderHistory SET Timestamp = $timestamp WHERE Id = $id;";
        SqliteParameter timestampParam = updateCmd.Parameters.Add("$timestamp", SqliteType.Text);
        SqliteParameter idParam = updateCmd.Parameters.Add("$id", SqliteType.Integer);

        foreach ((int id, string utcTimestamp) in updates)
        {
            timestampParam.Value = utcTimestamp;
            idParam.Value = id;
            _ = await updateCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        _logger.LogInformation("Migrated {Count} SmartAdderHistory row timestamp(s) to UTC.", updates.Count);
    }

    /// <inheritdoc />
    public async Task AddRecordAsync(SmartAdderHistoryRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        try
        {
            await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync().ConfigureAwait(false);

            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO SmartAdderHistory (Timestamp, EntriesJson, Total)
                VALUES ($timestamp, $entriesJson, $total)
                """;

            _ = command.Parameters.AddWithValue("$timestamp", ToUtcTimestampString(record.Timestamp));
            _ = command.Parameters.AddWithValue("$entriesJson", record.EntriesJson);
            _ = command.Parameters.AddWithValue("$total", record.TotalSum);

            _ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or FormatException)
        {
            _logger.LogError(ex, "Failed to add SmartAdder history record with total {Total}", record.Total);
        }
    }

    /// <inheritdoc />
    public async Task<List<SmartAdderHistoryRecord>> GetRecentRecordsAsync(int count)
    {
        List<SmartAdderHistoryRecord> records = [];
        if (count <= 0)
        {
            return records;
        }

        try
        {
            await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync().ConfigureAwait(false);

            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT Id, Timestamp, EntriesJson, Total
                FROM SmartAdderHistory
                ORDER BY Id DESC
                LIMIT $count
                """;
            _ = command.Parameters.AddWithValue("$count", count);

            await using SqliteDataReader reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
            while (await reader.ReadAsync().ConfigureAwait(false))
            {
                string timestampStr = reader.GetString(1);
                if (!DateTime.TryParse(timestampStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime timestamp))
                {
                    _logger.LogWarning("Failed to parse Timestamp '{TimestampStr}' in SmartAdderHistory", timestampStr);
                    continue;
                }

                records.Add(new SmartAdderHistoryRecord
                {
                    Id = reader.GetInt32(0),
                    Timestamp = ToUtcDateTime(timestamp),
                    EntriesJson = await reader.IsDBNullAsync(2).ConfigureAwait(false) ? "[]" : reader.GetString(2),
                    Total = await reader.IsDBNullAsync(3).ConfigureAwait(false) ? 0 : reader.GetDouble(3)
                });
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or FormatException)
        {
            _logger.LogError(ex, "Failed to get recent SmartAdder history records");
        }

        return records;
    }

    private static DateTime ToUtcDateTime(DateTime timestamp) => timestamp.Kind switch
    {
        DateTimeKind.Utc => timestamp,
        DateTimeKind.Local => timestamp.ToUniversalTime(),
        _ => DateTime.SpecifyKind(timestamp, DateTimeKind.Local).ToUniversalTime()
    };

    private static string ToUtcTimestampString(DateTime timestamp) =>
        ToUtcDateTime(timestamp).ToString("O", CultureInfo.InvariantCulture);
}
