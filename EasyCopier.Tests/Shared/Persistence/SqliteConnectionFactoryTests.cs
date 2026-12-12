using EasyCopier.Shared.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EasyCopier.Tests.Shared.Persistence;

public sealed class SqliteConnectionFactoryTests
{
    [Fact]
    public async Task CustomConnectionString_CreatesAndOpensInMemoryDatabase()
    {
        string dbName = $"TestDb_{Guid.NewGuid():N}";
        string connString = $"Data Source={dbName};Mode=Memory;Cache=Shared";

        using SqliteConnection anchor = new(connString);
        await anchor.OpenAsync();

        var factory = new SqliteConnectionFactory(connString);
        Assert.Equal(":memory:", factory.DatabasePath);

        using SqliteConnection conn1 = await factory.CreateOpenConnectionAsync();
        using (SqliteCommand createCmd = conn1.CreateCommand())
        {
            createCmd.CommandText = "CREATE TABLE Ping (Id INTEGER PRIMARY KEY, Val TEXT NOT NULL); INSERT INTO Ping (Val) VALUES ('ok');";
            _ = await createCmd.ExecuteNonQueryAsync();
        }

        using SqliteConnection conn2 = await factory.CreateOpenConnectionAsync();
        using SqliteCommand readCmd = conn2.CreateCommand();
        readCmd.CommandText = "SELECT Val FROM Ping LIMIT 1;";
        object? val = await readCmd.ExecuteScalarAsync();

        Assert.Equal("ok", val);
    }

    [Fact]
    public void ParameterlessConstructor_ResolvesAppDataHistoryDbPath()
    {
        var factory = new SqliteConnectionFactory();

        Assert.EndsWith(Path.Combine("EasyCopier", "history.db"), factory.DatabasePath, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Data Source=", factory.ConnectionString, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FileBackedConnection_EnablesWalJournalModeAndBusyTimeout()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"EasyCopierSqliteTest_{Guid.NewGuid():N}");
        _ = Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "history.db");

        try
        {
            var factory = new SqliteConnectionFactory($"Data Source={dbPath}", dbPath);
            using SqliteConnection connection = await factory.CreateOpenConnectionAsync();

            using (SqliteCommand journalCmd = connection.CreateCommand())
            {
                journalCmd.CommandText = "PRAGMA journal_mode;";
                string? journalMode = (await journalCmd.ExecuteScalarAsync())?.ToString();
                Assert.Equal("wal", journalMode, ignoreCase: true);
            }

            using (SqliteCommand timeoutCmd = connection.CreateCommand())
            {
                timeoutCmd.CommandText = "PRAGMA busy_timeout;";
                long busyTimeout = Convert.ToInt64(await timeoutCmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
                Assert.True(busyTimeout >= 5000);
            }

            using (SqliteCommand syncCmd1 = connection.CreateCommand())
            {
                syncCmd1.CommandText = "PRAGMA synchronous;";
                long syncMode1 = Convert.ToInt64(await syncCmd1.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal(1L, syncMode1);
            }

            // Second connection must also get PRAGMA synchronous = NORMAL (1), not FULL (2).
            using SqliteConnection secondConnection = await factory.CreateOpenConnectionAsync();
            using (SqliteCommand syncCmd2 = secondConnection.CreateCommand())
            {
                syncCmd2.CommandText = "PRAGMA synchronous;";
                long syncMode2 = Convert.ToInt64(await syncCmd2.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal(1L, syncMode2);
            }

            SqliteConnection.ClearPool(connection);
            SqliteConnection.ClearPool(secondConnection);
            factory.CheckpointWal();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}

