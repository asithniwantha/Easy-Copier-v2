using System.IO.Compression;
using System.Text;
using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.History;
using EasyCopier.Features.History.Models;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Models;
using EasyCopier.Shared.Persistence;
using EasyCopier.Shared.Platform;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace EasyCopier.Tests.Features.History;

public sealed class HistoryServiceAndViewModelTests : IAsyncLifetime, IDisposable
{
    private readonly string _dbName = $"HistoryTest_{Guid.NewGuid():N}";
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"EasyCopierHistoryTest_{Guid.NewGuid():N}");
    private SqliteConnection _anchorConnection = null!;
    private SqliteConnectionFactory _connectionFactory = null!;

    public HistoryServiceAndViewModelTests()
    {
        _ = Directory.CreateDirectory(_tempRoot);
    }

    public async Task InitializeAsync()
    {
        string connStr = $"Data Source={_dbName};Mode=Memory;Cache=Shared";
        _connectionFactory = new SqliteConnectionFactory(connStr, ":memory:");
        _anchorConnection = _connectionFactory.CreateConnection();
        await _anchorConnection.OpenAsync();
    }

    public async Task DisposeAsync()
    {
        await _anchorConnection.DisposeAsync();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private static IDispatcherService CreateSyncDispatcher()
    {
        Mock<IDispatcherService> mock = new();
        mock.Setup(d => d.HasThreadAccess).Returns(true);
        mock.Setup(d => d.TryEnqueue(It.IsAny<Action>())).Returns((Action a) =>
        {
            a();
            return true;
        });
        mock.Setup(d => d.TryEnqueue(It.IsAny<Func<Task>>())).Returns((Func<Task> f) =>
        {
            _ = f();
            return true;
        });
        return mock.Object;
    }

    [Fact]
    public async Task CopyHistoryService_InitializesQueriesAndExportsCsv()
    {
        StrongReferenceMessenger messenger = new();
        using CopyHistoryService historyService = new(_connectionFactory, messenger, NullLogger<CopyHistoryService>.Instance);
        await historyService.InitializeAsync();

        DateTime today = DateTime.Now;
        await historyService.AddRecordAsync(new CopyHistoryRecord(0, today.AddMinutes(-10), "Elden Ring", "E:", "USB_1", 1024, true, 200, @"C:\Games\Elden", @"E:\Elden"));
        await historyService.AddRecordAsync(new CopyHistoryRecord(0, today.AddMinutes(-5), "Cyberpunk", "E:", "USB_1", 2048, false, 300, @"C:\Games\Cyber", @"E:\Cyber", "Access denied"));

        PagedResult<CopyHistoryRecord> page = await historyService.GetPagedRecordsAsync(page: 1, pageSize: 10);
        Assert.Equal(2, page.TotalCount);
        Assert.Equal("Cyberpunk", page.Items[0].GameName);

        (int total, int success, long bytes, int amount) = await historyService.GetFilteredStatsAsync();
        Assert.Equal(2, total);
        Assert.Equal(1, success);
        Assert.Equal(1024, bytes);
        Assert.Equal(200, amount);

        ReportService reportService = new(NullLogger<ReportService>.Instance);
        string csvPath = Path.Combine(_tempRoot, "history.csv");
        bool exported = await reportService.ExportHistoryToCsvAsync(csvPath, page.Items);
        Assert.True(exported);
        string csv = await File.ReadAllTextAsync(csvPath);
        Assert.Contains("Elden Ring", csv, StringComparison.Ordinal);
        Assert.Contains("Cyberpunk", csv, StringComparison.Ordinal);
    }

    [Fact]
    public void HistoryAnalysisService_ClustersBatchesAndBuildsDashboard()
    {
        HistoryAnalysisService service = new();
        DateTime now = DateTime.Now;
        List<CopyHistoryRecord> records =
        [
            new(1, now.AddMinutes(-2), "Game A", "E:", "USB", 1000, true, 100),
            new(2, now, "Game B", "E:", "USB", 2000, true, 200),
            new(3, now.AddMinutes(-30), "Game C", "E:", "USB", 500, false, 150)
        ];

        service.ApplyBatchClustering(records);
        Assert.Equal(300, records[0].BatchAmount);
        Assert.Equal(300, records[1].BatchAmount);
        Assert.Equal(150, records[2].BatchAmount);

        HistoryStats stats = service.CalculateStats(records);
        Assert.Equal(3, stats.TotalItems);
        Assert.Equal(2, stats.SuccessfulItems);

        DashboardStats dashboard = service.BuildDashboard(records, rangeDays: 7);
        Assert.NotEmpty(dashboard.DailyTotals);
        Assert.Equal(3, dashboard.TopItems.Count);
    }

    [Fact]
    public async Task HistoryViewModel_InitializesFiltersAndDeactivatesRecipient()
    {
        StrongReferenceMessenger messenger = new();
        using CopyHistoryService historyService = new(_connectionFactory, messenger, NullLogger<CopyHistoryService>.Instance);
        await historyService.InitializeAsync();
        await historyService.AddRecordAsync(new CopyHistoryRecord(0, DateTime.Now, "Doom", "E:", "USB", 4096, true, 100, SubFilesJson: "[\"a.pak\",\"b.pak\"]"));

        HistoryViewModel vm = new(
            historyService,
            new ReportService(NullLogger<ReportService>.Instance),
            Mock.Of<IFilePickerService>(),
            new HistoryAnalysisService(),
            CreateSyncDispatcher(),
            messenger,
            NullLogger<HistoryViewModel>.Instance);

        await vm.InitializeAsync();
        Assert.True(vm.IsActive);
        Assert.True(messenger.IsRegistered<TransferBatchCompletedMessage>(vm));
        Assert.Single(vm.Records);
        Assert.False(vm.HasNoRecords);

        vm.SelectedRecord = vm.Records[0];
        Assert.True(vm.IsDrawerOpen);
        Assert.Equal(2, vm.SelectedRecordSubFiles.Count);

        vm.CloseDrawerCommand.Execute(null);
        Assert.False(vm.IsDrawerOpen);

        vm.IsActive = false;
        Assert.False(messenger.IsRegistered<TransferBatchCompletedMessage>(vm));
    }

    [Fact]
    public async Task CopyHistoryService_StoresCancelledItemsAsTheirOwnStatusNotAsFailures()
    {
        StrongReferenceMessenger messenger = new();
        using CopyHistoryService historyService = new(_connectionFactory, messenger, NullLogger<CopyHistoryService>.Instance);
        await historyService.InitializeAsync();

        DateTime now = DateTime.Now;
        await historyService.AddRecordAsync(new CopyHistoryRecord(0, now, "StoppedGame", "E:", "USB", 0, false, 0, StatusText: "Cancelled"));
        await historyService.AddRecordAsync(new CopyHistoryRecord(0, now, "BrokenGame", "E:", "USB", 0, false, 0, StatusText: "Failed"));

        PagedResult<CopyHistoryRecord> cancelled = await historyService.GetPagedRecordsAsync(statusFilter: TransferStatus.Cancelled);
        Assert.Equal("StoppedGame", Assert.Single(cancelled.Items).GameName);
        Assert.True(cancelled.Items[0].IsCancelledStatus);
        Assert.False(cancelled.Items[0].IsFailedStatus);

        PagedResult<CopyHistoryRecord> failed = await historyService.GetPagedRecordsAsync(statusFilter: TransferStatus.Failed);
        Assert.Equal("BrokenGame", Assert.Single(failed.Items).GameName);
    }

    [Fact]
    public async Task CopyHistoryService_MigratesLegacySchemaSupportsSkippedStatusAndDensityToggle()
    {
        await using (SqliteCommand legacyCreate = _anchorConnection.CreateCommand())
        {
            legacyCreate.CommandText = @"
                CREATE TABLE CopyHistory (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Timestamp TEXT NOT NULL,
                    GameName TEXT NOT NULL,
                    TargetDriveLetter TEXT NOT NULL,
                    TargetDriveLabel TEXT NOT NULL,
                    BytesTransferred INTEGER NOT NULL,
                    IsSuccess INTEGER NOT NULL
                )";
            _ = await legacyCreate.ExecuteNonQueryAsync();
        }

        StrongReferenceMessenger messenger = new();
        using CopyHistoryService historyService = new(_connectionFactory, messenger, NullLogger<CopyHistoryService>.Instance);
        await historyService.InitializeAsync();

        DateTime now = DateTime.Now;
        await historyService.AddRecordAsync(new CopyHistoryRecord(0, now, "SkippedGame", "E:", "USB", 0, false, 0, DurationMs: 84_000, StatusText: "Skipped"));
        await historyService.AddRecordAsync(new CopyHistoryRecord(0, now.AddMinutes(-1), "DoneGame", "E:", "USB", 1024, true, 100, DurationMs: 3_665_000, StatusText: "Completed"));

        PagedResult<CopyHistoryRecord> skipped = await historyService.GetPagedRecordsAsync(statusFilter: TransferStatus.Skipped);
        Assert.Single(skipped.Items);
        Assert.True(skipped.Items[0].IsSkippedStatus);
        Assert.Equal("01:24", skipped.Items[0].FormattedDuration);

        PagedResult<CopyHistoryRecord> completed = await historyService.GetPagedRecordsAsync(statusFilter: TransferStatus.Completed);
        Assert.Single(completed.Items);
        Assert.Equal("1:01:05", completed.Items[0].FormattedDuration);

        HistoryViewModel vm = new(
            historyService,
            new ReportService(NullLogger<ReportService>.Instance),
            Mock.Of<IFilePickerService>(),
            new HistoryAnalysisService(),
            CreateSyncDispatcher(),
            messenger,
            NullLogger<HistoryViewModel>.Instance);

        await vm.InitializeAsync();
        Assert.NotEqual("\u2014", vm.LastUpdatedText);
        Assert.False(vm.IsCompactDensity);
        Assert.Equal("Comfortable", vm.DensityLabel);

        vm.ToggleDensityCommand.Execute(null);
        Assert.True(vm.IsCompactDensity);
        Assert.Equal("Compact", vm.DensityLabel);

        TaskCompletionSource filteredTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        System.Collections.Specialized.NotifyCollectionChangedEventHandler onRecordsChanged = (_, _) =>
        {
            if (vm.Records.Count == 1)
            {
                _ = filteredTcs.TrySetResult();
            }
        };
        vm.Records.CollectionChanged += onRecordsChanged;
        try
        {
            vm.SelectedStatusFilterString = HistoryViewModel.StatusSkipped;
            await filteredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            vm.Records.CollectionChanged -= onRecordsChanged;
        }

        Assert.Single(vm.Records);
        Assert.Equal("SkippedGame", vm.Records[0].GameName);
    }

    [Fact]
    public async Task CopyHistoryService_UsesUserVersionMigrations_NormalizesUtc_AndBatchesInserts()
    {
        await using (SqliteCommand createCmd = _anchorConnection.CreateCommand())
        {
            createCmd.CommandText = @"
                CREATE TABLE CopyHistory (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Timestamp TEXT NOT NULL,
                    GameName TEXT NOT NULL,
                    TargetDriveLetter TEXT NOT NULL,
                    TargetDriveLabel TEXT NOT NULL,
                    BytesTransferred INTEGER NOT NULL,
                    IsSuccess INTEGER NOT NULL
                );
                INSERT INTO CopyHistory (Timestamp, GameName, TargetDriveLetter, TargetDriveLabel, BytesTransferred, IsSuccess)
                VALUES ('2026-05-01T14:30:00.0000000+05:30', 'LegacyOffsetGame', 'E:', 'USB', 512, 1);";
            _ = await createCmd.ExecuteNonQueryAsync();
        }

        StrongReferenceMessenger messenger = new();
        using CopyHistoryService historyService = new(_connectionFactory, messenger, NullLogger<CopyHistoryService>.Instance);
        await historyService.InitializeAsync();

        await using (SqliteCommand versionCmd = _anchorConnection.CreateCommand())
        {
            versionCmd.CommandText = "PRAGMA user_version;";
            long userVersion = Convert.ToInt64(await versionCmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(userVersion >= 2);
        }

        await using (SqliteCommand rawCmd = _anchorConnection.CreateCommand())
        {
            rawCmd.CommandText = "SELECT Timestamp FROM CopyHistory WHERE GameName = 'LegacyOffsetGame';";
            string? rawTimestamp = (await rawCmd.ExecuteScalarAsync())?.ToString();
            Assert.Equal("2026-05-01T09:00:00.0000000Z", rawTimestamp);
        }

        DateTime localTime = new DateTimeOffset(2026, 6, 15, 18, 0, 0, TimeSpan.FromHours(2)).LocalDateTime;
        DateTime expectedUtc = localTime.ToUniversalTime();
        await historyService.AddRecordsAsync(
        [
            new CopyHistoryRecord(0, localTime, "BatchOne", "E:", "USB", 100, true, 50),
            new CopyHistoryRecord(0, localTime.AddSeconds(5), "BatchTwo", "E:", "USB", 200, true, 50)
        ]);

        PagedResult<CopyHistoryRecord> page = await historyService.GetPagedRecordsAsync(page: 1, pageSize: 10);
        Assert.Equal(3, page.TotalCount);

        CopyHistoryRecord batchOne = Assert.Single(page.Items, r => r.GameName == "BatchOne");
        Assert.Equal(DateTimeKind.Utc, batchOne.Timestamp.Kind);
        Assert.Equal(expectedUtc, batchOne.Timestamp);
        Assert.Equal(expectedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture), batchOne.FormattedTimestamp);
    }

    [Fact]
    public async Task CopyHistoryService_QueriesDistinctWeeksAndMonthsViaSql_AndLoadsSubFilesLazilyFromChildTable()
    {
        StrongReferenceMessenger messenger = new();
        using CopyHistoryService historyService = new(_connectionFactory, messenger, NullLogger<CopyHistoryService>.Instance);
        await historyService.InitializeAsync();

        DateTime week1Day1 = new(2026, 3, 10, 14, 0, 0, DateTimeKind.Local);
        DateTime week1Day2 = new(2026, 3, 12, 18, 0, 0, DateTimeKind.Local);
        DateTime week2Day = new(2026, 4, 20, 9, 30, 0, DateTimeKind.Local);

        await historyService.AddRecordsAsync(
        [
            new CopyHistoryRecord(0, week1Day1, "Game1", "E:", "USB", 100, true, 10, SubFilesJson: "[\"bin/a.pak\",\"bin/b.pak\"]"),
            new CopyHistoryRecord(0, week1Day2, "Game2", "E:", "USB", 200, true, 20, SubFilesJson: "[\"readme.txt\"]"),
            new CopyHistoryRecord(0, week2Day, "Game3", "E:", "USB", 300, true, 30)
        ]);

        List<DateTime> weeks = await historyService.GetAvailableWeeksAsync();
        Assert.Equal(2, weeks.Count);
        Assert.Equal(new DateTime(2026, 4, 19), weeks[0]); // Sunday of 2026-04-20
        Assert.Equal(new DateTime(2026, 3, 8), weeks[1]);  // Sunday of 2026-03-10..12

        List<(int Year, int Month)> months = await historyService.GetAvailableMonthsAsync();
        Assert.Equal([(2026, 4), (2026, 3)], months);

        PagedResult<CopyHistoryRecord> page = await historyService.GetPagedRecordsAsync(page: 1, pageSize: 10);
        CopyHistoryRecord game1 = Assert.Single(page.Items, r => r.GameName == "Game1");

        // List query must NOT eagerly hydrate SubFilesJson.
        Assert.Equal(string.Empty, game1.SubFilesJson);

        // Lazy query loads sub-files from child table.
        IReadOnlyList<string> subFiles = await historyService.GetRecordSubFilesAsync(game1.Id);
        Assert.Equal(["bin/a.pak", "bin/b.pak"], subFiles);
    }

    [Fact]
    public async Task CopyHistoryService_MigratesV2SubFilesJsonToChildTable()
    {
        await using (SqliteCommand setupCmd = _anchorConnection.CreateCommand())
        {
            setupCmd.CommandText = """
                CREATE TABLE CopyHistory (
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
                INSERT INTO CopyHistory (Timestamp, GameName, TargetDriveLetter, TargetDriveLabel, BytesTransferred, IsSuccess, SubFilesJson)
                VALUES ('2026-05-01T09:00:00.0000000Z', 'LegacyJsonGame', 'E:', 'USB', 1024, 1, '["one.bin","two.bin"]');
                PRAGMA user_version = 2;
                """;
            _ = await setupCmd.ExecuteNonQueryAsync();
        }

        StrongReferenceMessenger messenger = new();
        using CopyHistoryService historyService = new(_connectionFactory, messenger, NullLogger<CopyHistoryService>.Instance);
        await historyService.InitializeAsync();

        await using (SqliteCommand verCmd = _anchorConnection.CreateCommand())
        {
            verCmd.CommandText = "PRAGMA user_version;";
            long version = Convert.ToInt64(await verCmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(3, version);
        }

        await using (SqliteCommand clearedCmd = _anchorConnection.CreateCommand())
        {
            clearedCmd.CommandText = "SELECT SubFilesJson FROM CopyHistory WHERE GameName = 'LegacyJsonGame';";
            string? rawJson = (await clearedCmd.ExecuteScalarAsync())?.ToString();
            Assert.Equal(string.Empty, rawJson);
        }

        PagedResult<CopyHistoryRecord> page = await historyService.GetPagedRecordsAsync();
        CopyHistoryRecord rec = Assert.Single(page.Items);
        Assert.Equal(["one.bin", "two.bin"], await historyService.GetRecordSubFilesAsync(rec.Id));

        List<CopyHistoryRecord> exportRows = await historyService.GetAllFilteredRecordsAsync();
        Assert.Contains("one.bin", Assert.Single(exportRows).SubFilesJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportService_GuardsAgainstCsvFormulaInjectionAndOmitsSubFilesByDefault()
    {
        ReportService reportService = new(NullLogger<ReportService>.Instance);
        List<CopyHistoryRecord> records =
        [
            new(1, new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc), "=CMD|'/C calc'!A0", "E:", "+USB", 1024, true, 100,
                SourcePath: "-bad/src", DestinationPath: "@bad/dst", ErrorLog: "=SUM(1,2)", SubFilesJson: "[\"secret.bin\"]", DurationMs: 500, StatusText: "Completed")
        ];

        string defaultCsvPath = Path.Combine(_tempRoot, "default.csv");
        Assert.True(await reportService.ExportHistoryToCsvAsync(defaultCsvPath, records));
        string defaultCsv = await File.ReadAllTextAsync(defaultCsvPath);

        Assert.DoesNotContain("SubFilesJson", defaultCsv, StringComparison.Ordinal);
        Assert.DoesNotContain("secret.bin", defaultCsv, StringComparison.Ordinal);
        Assert.Contains("'=CMD|'/C calc'!A0", defaultCsv, StringComparison.Ordinal);
        Assert.Contains("'+USB", defaultCsv, StringComparison.Ordinal);
        Assert.Contains("'-bad/src", defaultCsv, StringComparison.Ordinal);
        Assert.Contains("'@bad/dst", defaultCsv, StringComparison.Ordinal);
        Assert.Contains("\"'=SUM(1,2)\"", defaultCsv, StringComparison.Ordinal);

        string fullCsvPath = Path.Combine(_tempRoot, "with_subfiles.csv");
        Assert.True(await reportService.ExportHistoryToCsvAsync(fullCsvPath, records, includeSubFiles: true));
        string fullCsv = await File.ReadAllTextAsync(fullCsvPath);

        Assert.Contains("SubFilesJson", fullCsv, StringComparison.Ordinal);
        Assert.Contains("secret.bin", fullCsv, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportService_ExportsValidXlsxWorkbookWithFormulaGuardAndSubFilesToggle()
    {
        ReportService reportService = new(NullLogger<ReportService>.Instance);
        List<CopyHistoryRecord> records =
        [
            new(1, new DateTime(2026, 2, 1, 12, 0, 0, DateTimeKind.Utc), "=EVIL()", "E:", "+USB", 2048, true, 150,
                SourcePath: @"D:\Games\=Game", DestinationPath: @"E:\Game", ErrorLog: string.Empty, SubFilesJson: "[\"a.bin\"]", DurationMs: 250, StatusText: "Completed")
        ];

        string defaultXlsx = Path.Combine(_tempRoot, "default.xlsx");
        Assert.True(await reportService.ExportHistoryToXlsxAsync(defaultXlsx, records));
        Assert.True(File.Exists(defaultXlsx));

        await using (ZipArchive archive = await ZipFile.OpenReadAsync(defaultXlsx))
        {
            Assert.NotNull(archive.GetEntry("[Content_Types].xml"));
            Assert.NotNull(archive.GetEntry("_rels/.rels"));
            Assert.NotNull(archive.GetEntry("xl/workbook.xml"));
            Assert.NotNull(archive.GetEntry("xl/_rels/workbook.xml.rels"));
            Assert.NotNull(archive.GetEntry("xl/styles.xml"));
            ZipArchiveEntry? sheet = archive.GetEntry("xl/worksheets/sheet1.xml");
            Assert.NotNull(sheet);

            await using Stream sheetStream = await sheet!.OpenAsync();
            using StreamReader reader = new(sheetStream, Encoding.UTF8);
            string xml = await reader.ReadToEndAsync();
            Assert.DoesNotContain("SubFilesJson", xml, StringComparison.Ordinal);
            Assert.Contains("'=EVIL()", xml, StringComparison.Ordinal);
            Assert.Contains("'+USB", xml, StringComparison.Ordinal);
            Assert.Contains("<v>2048</v>", xml, StringComparison.Ordinal);
            Assert.Contains("<v>150</v>", xml, StringComparison.Ordinal);
        }

        string fullXlsx = Path.Combine(_tempRoot, "full.xlsx");
        Assert.True(await reportService.ExportHistoryToXlsxAsync(fullXlsx, records, includeSubFiles: true));

        await using ZipArchive fullArchive = await ZipFile.OpenReadAsync(fullXlsx);
        await using Stream fullSheetStream = await fullArchive.GetEntry("xl/worksheets/sheet1.xml")!.OpenAsync();
        using StreamReader fullReader = new(fullSheetStream, Encoding.UTF8);
        string fullXml = await fullReader.ReadToEndAsync();
        Assert.Contains("SubFilesJson", fullXml, StringComparison.Ordinal);
        Assert.Contains("a.bin", fullXml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportService_ExportsValidMultiPagePdfReport()
    {
        ReportService reportService = new(NullLogger<ReportService>.Instance);
        List<CopyHistoryRecord> records = [];
        for (int i = 1; i <= 40; i++)
        {
            records.Add(new CopyHistoryRecord(
                i,
                new DateTime(2026, 3, 1, 9, i % 60, 0, DateTimeKind.Utc),
                $"Game ({i}) \\ Archive",
                "F:",
                "SSD",
                1024L * i,
                i % 5 != 0,
                100,
                DurationMs: 1000 * i,
                StatusText: i % 5 != 0 ? "Completed" : "Failed"));
        }

        string pdfPath = Path.Combine(_tempRoot, "history.pdf");
        Assert.True(await reportService.ExportHistoryToPdfAsync(pdfPath, records, "Monthly Transfer Report"));
        Assert.True(File.Exists(pdfPath));

        byte[] bytes = await File.ReadAllBytesAsync(pdfPath);
        string pdfText = Encoding.Latin1.GetString(bytes);

        Assert.StartsWith("%PDF-1.4", pdfText, StringComparison.Ordinal);
        Assert.Contains("xref", pdfText, StringComparison.Ordinal);
        Assert.Contains("startxref", pdfText, StringComparison.Ordinal);
        Assert.EndsWith("%%EOF\n", pdfText, StringComparison.Ordinal);
        Assert.Contains("/Count 2", pdfText, StringComparison.Ordinal);
        Assert.Contains("Monthly Transfer Report", pdfText, StringComparison.Ordinal);
        Assert.Contains(@"Game \(1\) \\ Archive", pdfText, StringComparison.Ordinal);
        Assert.Contains("Page 1 of 2", pdfText, StringComparison.Ordinal);
        Assert.Contains("Page 2 of 2", pdfText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HistoryViewModel_ExportToXlsxAndPdfCommands_CallFilePickerAndReportService()
    {
        StrongReferenceMessenger messenger = new();
        using CopyHistoryService historyService = new(_connectionFactory, messenger, NullLogger<CopyHistoryService>.Instance);
        await historyService.InitializeAsync();
        await historyService.AddRecordAsync(new CopyHistoryRecord(0, DateTime.UtcNow, "Control", "E:", "USB", 4096, true, 100, StatusText: "Completed"));

        string xlsxOut = Path.Combine(_tempRoot, "vm_out.xlsx");
        string pdfOut = Path.Combine(_tempRoot, "vm_out.pdf");

        Mock<IFilePickerService> pickerMock = new();
        pickerMock.SetupSequence(p => p.PickSaveFileAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, IList<string>>>()))
            .ReturnsAsync(xlsxOut)
            .ReturnsAsync(pdfOut);

        ReportService reportService = new(NullLogger<ReportService>.Instance);
        HistoryViewModel vm = new(
            historyService,
            reportService,
            pickerMock.Object,
            new HistoryAnalysisService(),
            CreateSyncDispatcher(),
            messenger,
            NullLogger<HistoryViewModel>.Instance);

        await vm.InitializeAsync();
        await vm.ExportToXlsxCommand.ExecuteAsync(null);
        await vm.ExportToPdfCommand.ExecuteAsync(null);

        Assert.True(File.Exists(xlsxOut));
        Assert.True(File.Exists(pdfOut));
        Assert.Contains("vm_out.pdf", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CopyHistoryService_MigratesLegacyV0SchemaThroughV3PreservingRecordsAndUtcTimestamps()
    {
        await using (SqliteCommand setupCmd = _anchorConnection.CreateCommand())
        {
            setupCmd.CommandText = """
                CREATE TABLE CopyHistory (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Timestamp TEXT NOT NULL,
                    GameName TEXT NOT NULL,
                    TargetDriveLetter TEXT NOT NULL,
                    TargetDriveLabel TEXT NOT NULL,
                    BytesTransferred INTEGER NOT NULL,
                    IsSuccess INTEGER NOT NULL
                );
                INSERT INTO CopyHistory (Timestamp, GameName, TargetDriveLetter, TargetDriveLabel, BytesTransferred, IsSuccess)
                VALUES ('2025-11-10 14:30:00', 'LegacyV0Game', 'E:', 'USB', 4096, 1);
                PRAGMA user_version = 0;
                """;
            _ = await setupCmd.ExecuteNonQueryAsync();
        }

        StrongReferenceMessenger messenger = new();
        using CopyHistoryService historyService = new(_connectionFactory, messenger, NullLogger<CopyHistoryService>.Instance);
        await historyService.InitializeAsync();

        await using (SqliteCommand verCmd = _anchorConnection.CreateCommand())
        {
            verCmd.CommandText = "PRAGMA user_version;";
            long version = Convert.ToInt64(await verCmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(3, version);
        }

        await using (SqliteCommand tsCmd = _anchorConnection.CreateCommand())
        {
            tsCmd.CommandText = "SELECT Timestamp FROM CopyHistory WHERE GameName = 'LegacyV0Game';";
            string? migratedTs = (await tsCmd.ExecuteScalarAsync())?.ToString();
            Assert.NotNull(migratedTs);
            Assert.EndsWith("Z", migratedTs, StringComparison.Ordinal);
        }

        PagedResult<CopyHistoryRecord> page = await historyService.GetPagedRecordsAsync();
        CopyHistoryRecord row = Assert.Single(page.Items);
        Assert.Equal("LegacyV0Game", row.GameName);
        Assert.Equal("Completed", row.DisplayStatusText);

        await historyService.AddRecordAsync(new CopyHistoryRecord(
            0, DateTime.UtcNow, "FreshV3Game", "F:", "NVMe", 8192, true, 200,
            SubFilesJson: "[\"bin/app.exe\"]", StatusText: "Completed"));

        IReadOnlyList<string> subFiles = await historyService.GetRecordSubFilesAsync(2);
        Assert.Equal(["bin/app.exe"], subFiles);
    }

    [Fact]
    public async Task HistoryViewModel_SupportsColumnSortingDatePresetsFailedChipAndRowActions()
    {
        StrongReferenceMessenger messenger = new();
        using CopyHistoryService historyService = new(_connectionFactory, messenger, NullLogger<CopyHistoryService>.Instance);
        await historyService.InitializeAsync();

        DateTime now = DateTime.Now;
        await historyService.AddRecordsAsync(
        [
            new CopyHistoryRecord(0, now.AddMinutes(-20), "Zelda", "E:", "USB", 1_000, true, 100, @"C:\Src\Zelda", @"E:\Zelda", DurationMs: 5_000, StatusText: "Completed"),
            new CopyHistoryRecord(0, now.AddMinutes(-10), "Alpha", "E:", "USB", 5_000, false, 300, @"C:\Src\Alpha", @"E:\Alpha", "Disk error", DurationMs: 1_000, StatusText: "Failed"),
            new CopyHistoryRecord(0, now.AddDays(-5), "OldGame", "E:", "USB", 3_000, true, 200, @"C:\Src\OldGame", @"E:\OldGame", DurationMs: 2_000, StatusText: "Completed")
        ]);

        Mock<IClipboardService> clipboardMock = new();
        Mock<IProcessService> processMock = new();

        HistoryViewModel vm = new(
            historyService,
            new ReportService(NullLogger<ReportService>.Instance),
            Mock.Of<IFilePickerService>(),
            new HistoryAnalysisService(),
            CreateSyncDispatcher(),
            messenger,
            NullLogger<HistoryViewModel>.Instance,
            clipboardMock.Object,
            processMock.Object);

        await vm.InitializeAsync();
        Assert.True(vm.IsTodayPreset);
        Assert.Equal(2, vm.Records.Count);

        // Sort by GameName ascending (first click on non-default string column sorts ascending)
        await vm.SortByColumnCommand.ExecuteAsync("GameName");
        Assert.Equal(HistorySortColumn.GameName, vm.SortColumn);
        Assert.False(vm.SortDescending);
        Assert.Equal("Alpha", vm.Records[0].GameName);
        Assert.Equal("Zelda", vm.Records[1].GameName);

        // Second click toggles descending
        await vm.SortByColumnCommand.ExecuteAsync("GameName");
        Assert.True(vm.SortDescending);
        Assert.Equal("Zelda", vm.Records[0].GameName);

        // Date preset switches to All Time
        await WaitForRecordsChangeAsync(vm, () => vm.SelectDatePresetCommand.Execute(HistoryViewModel.FilterAllTime));
        Assert.True(vm.IsAllTimePreset);
        Assert.Equal(3, vm.TotalRecordCount);

        // Failed-only filter chip
        await WaitForRecordsChangeAsync(vm, () => vm.IsFailedOnlyFilter = true);
        Assert.Equal(HistoryViewModel.StatusFailed, vm.SelectedStatusFilterString);
        Assert.Equal("Alpha", Assert.Single(vm.Records).GameName);

        // Row actions
        CopyHistoryRecord failedRow = vm.Records[0];
        vm.CopyPreferredPathCommand.Execute(failedRow);
        clipboardMock.Verify(c => c.SetText(@"E:\Alpha"), Times.Once);

        vm.OpenSourceFolderCommand.Execute(failedRow);
        processMock.Verify(p => p.OpenInExplorer(@"C:\Src\Alpha"), Times.Once);

        // Accessible chart tooltips & summary
        PeriodTotal period = new("May 1", 4, 1, 2048, 0.5);
        Assert.Contains("May 1", period.TooltipText, StringComparison.Ordinal);
        Assert.Contains("4 transfer(s)", period.TooltipText, StringComparison.Ordinal);
        Assert.Contains("1 failed", period.AccessibleSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportService_ExportHistoryToPdfAsync_RespectsCurrencySymbolAndEnablePricing()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"EasyCopierPdfTest_{Guid.NewGuid():N}");
        _ = Directory.CreateDirectory(tempDir);
        try
        {
            CopyHistoryRecord[] records =
            [
                new(1, DateTime.UtcNow, "Hades", "E:", "USB", 2_000_000_000L, true, 150, StatusText: "Completed")
            ];

            string customCurrencyPdf = Path.Combine(tempDir, "usd.pdf");
            Mock<EasyCopier.Shared.Configuration.ISettingsService> usdSettings = new();
            usdSettings.Setup(s => s.LoadSettingsSync()).Returns(new EasyCopier.Shared.Configuration.AppSettings
            {
                EnablePricing = true,
                CurrencySymbol = "$"
            });

            ReportService usdReport = new(NullLogger<ReportService>.Instance, usdSettings.Object);
            Assert.True(await usdReport.ExportHistoryToPdfAsync(customCurrencyPdf, records, "USD Report"));

            string usdContent = System.Text.Encoding.Latin1.GetString(await File.ReadAllBytesAsync(customCurrencyPdf));
            Assert.Contains("AMOUNT", usdContent, StringComparison.Ordinal);
            Assert.Contains("$150", usdContent, StringComparison.Ordinal);
            Assert.DoesNotContain("Rs ", usdContent, StringComparison.Ordinal);

            string noPricePdf = Path.Combine(tempDir, "noprice.pdf");
            Mock<EasyCopier.Shared.Configuration.ISettingsService> noPriceSettings = new();
            noPriceSettings.Setup(s => s.LoadSettingsSync()).Returns(new EasyCopier.Shared.Configuration.AppSettings
            {
                EnablePricing = false,
                CurrencySymbol = "$"
            });

            ReportService noPriceReport = new(NullLogger<ReportService>.Instance, noPriceSettings.Object);
            Assert.True(await noPriceReport.ExportHistoryToPdfAsync(noPricePdf, records, "No Price Report"));

            string noPriceContent = System.Text.Encoding.Latin1.GetString(await File.ReadAllBytesAsync(noPricePdf));
            Assert.DoesNotContain("AMOUNT", noPriceContent, StringComparison.Ordinal);
            Assert.DoesNotContain("Total:", noPriceContent, StringComparison.Ordinal);
            Assert.DoesNotContain("$150", noPriceContent, StringComparison.Ordinal);
            Assert.DoesNotContain("Rs ", noPriceContent, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void HistoryViewModel_CopyBatchReceipt_CopiesGroupedReceiptToClipboard()
    {
        StrongReferenceMessenger messenger = new();
        Mock<IClipboardService> clipboardMock = new();
        string? copiedText = null;
        clipboardMock.Setup(c => c.SetText(It.IsAny<string>())).Callback<string>(t => copiedText = t);

        using CopyHistoryService historyService = new(_connectionFactory, messenger, NullLogger<CopyHistoryService>.Instance);
        HistoryViewModel vm = new(
            historyService,
            new ReportService(NullLogger<ReportService>.Instance),
            Mock.Of<IFilePickerService>(),
            new HistoryAnalysisService(),
            CreateSyncDispatcher(),
            messenger,
            NullLogger<HistoryViewModel>.Instance,
            clipboardMock.Object);

        DateTime timestamp = new(2026, 6, 15, 10, 30, 0, DateTimeKind.Local);
        CopyHistoryRecord first = new(1, timestamp, "Game A", "E:", "USB", 2L * 1024 * 1024 * 1024, true, 100);
        CopyHistoryRecord second = new(2, timestamp.AddSeconds(20), "Game B", "E:", "USB", 4L * 1024 * 1024 * 1024, true, 200);
        CopyHistoryRecord otherDrive = new(3, timestamp, "Game C", "F:", "OTHER", 1_000, true, 50);

        vm.Records.Add(first);
        vm.Records.Add(second);
        vm.Records.Add(otherDrive);
        vm.SelectedRecord = first;

        vm.CopyBatchReceiptCommand.Execute(null);

        Assert.NotNull(copiedText);
        Assert.Contains("Game A", copiedText, StringComparison.Ordinal);
        Assert.Contains("Game B", copiedText, StringComparison.Ordinal);
        Assert.DoesNotContain("Game C", copiedText, StringComparison.Ordinal);
        Assert.Contains("Rs. 300", copiedText, StringComparison.Ordinal);
    }

    private static async Task WaitForRecordsChangeAsync(HistoryViewModel vm, Action trigger)
    {
        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        System.Collections.Specialized.NotifyCollectionChangedEventHandler handler = (_, _) => _ = tcs.TrySetResult();
        vm.Records.CollectionChanged += handler;
        try
        {
            trigger();
            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            vm.Records.CollectionChanged -= handler;
        }
    }
}
