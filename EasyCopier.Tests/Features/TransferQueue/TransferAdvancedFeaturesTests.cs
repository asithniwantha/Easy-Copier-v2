using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.History;
using EasyCopier.Features.History.Models;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Features.TransferQueue;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Models;
using EasyCopier.Shared.Persistence;
using EasyCopier.Shared.Platform;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace EasyCopier.Tests.Features.TransferQueue;

public sealed class TransferAdvancedFeaturesTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"EasyCopierAdvTest_{Guid.NewGuid():N}");

    public TransferAdvancedFeaturesTests()
    {
        _ = Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore transient cleanup locks.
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
    public async Task PartialFileRetry_CapturesFailedSubFilesAndRecopiesOnlyFailedFiles()
    {
        string sourceDir = Path.Combine(_tempRoot, "Src", "AlphaGame");
        string destRoot = Path.Combine(_tempRoot, "Dest");
        string destDir = Path.Combine(destRoot, "AlphaGame");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(destRoot);

        string okSource = Path.Combine(sourceDir, "good.bin");
        string badSource = Path.Combine(sourceDir, "broken.bin");
        await File.WriteAllTextAsync(okSource, "GOOD_CONTENT_12345");
        await File.WriteAllTextAsync(badSource, "FIXED_BROKEN_CONTENT");

        ISettingsService settingsMock = Mock.Of<ISettingsService>(s =>
            s.LoadSettingsSync() == new AppSettings { VerificationMode = CopyVerificationMode.FullSha256 });
        VerificationService verification = new(NullLogger<VerificationService>.Instance);

        Mock<IShellCopyEngine> engineMock = new();
        engineMock
            .Setup(e => e.TryCopy(sourceDir, destRoot, "AlphaGame", It.IsAny<IProgress<TransferProgress>?>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                Directory.CreateDirectory(destDir);
                File.WriteAllText(Path.Combine(destDir, "good.bin"), "GOOD_CONTENT_12345");
                File.WriteAllText(Path.Combine(destDir, "broken.bin"), "CORRUPTED_DATA");
            })
            .Returns(true);

        TransferBatchProcessor processor = new(
            NullLogger<TransferBatchProcessor>.Instance,
            settingsMock,
            verification,
            engineMock.Object);

        RemovableDrive drive = TransferQueueTestFactory.CreateDrive();
        GameEntry game = new("AlphaGame", sourceDir, 4096, null, DateTime.UtcNow, false);
        TransferItem item = new(game);

        TransferOutcome firstOutcome = processor.Process(new TransferRequest([item], drive, destRoot), progress: null, CancellationToken.None);

        Assert.False(firstOutcome.Success);
        TransferCompletedItemDescriptor firstResult = Assert.Single(firstOutcome.ItemResults!);
        Assert.NotNull(firstResult.FailedRelativePaths);
        Assert.Equal(["broken.bin"], firstResult.FailedRelativePaths);

        using TransferQueueItem queueItem = new([item], drive, destRoot, 100);
        queueItem.FinishRun(TransferQueueItemStatus.Failed, firstOutcome.Message);
        queueItem.RecordRunFailures(firstOutcome.ItemResults);

        Assert.True(queueItem.CanRetryFailedFilesOnly);
        Assert.True(queueItem.TryResetForRetry(failedFilesOnly: true));

        IReadOnlyList<TransferItem> retryItems = queueItem.ItemsForRun;
        TransferItem retryItem = Assert.Single(retryItems);
        Assert.Equal(["broken.bin"], retryItem.OnlyRelativePaths);

        // Leave an explicit earlier timestamp on existing good.bin at destination to verify selective retry does not overwrite good.bin.
        string goodDestPath = Path.Combine(destDir, "good.bin");
        DateTime goodLastWriteBeforeRetry = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(goodDestPath, goodLastWriteBeforeRetry);

        TransferOutcome retryOutcome = processor.Process(new TransferRequest(retryItems, drive, destRoot), progress: null, CancellationToken.None);

        Assert.True(retryOutcome.Success);
        Assert.Equal("FIXED_BROKEN_CONTENT", await File.ReadAllTextAsync(Path.Combine(destDir, "broken.bin")));
        Assert.Equal(goodLastWriteBeforeRetry, File.GetLastWriteTimeUtc(Path.Combine(destDir, "good.bin")));
        engineMock.Verify(
            e => e.TryCopy(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IProgress<TransferProgress>?>(), It.IsAny<long>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task CopySelectedFiles_RejectsPathTraversalAndReportsRemainingFailure()
    {
        string sourceDir = Path.Combine(_tempRoot, "SrcSec", "SafeGame");
        string destRoot = Path.Combine(_tempRoot, "DestSec");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(destRoot);
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "outside.txt"), "SECRET");
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "valid.bin"), "OK");

        ISettingsService settingsMock = Mock.Of<ISettingsService>(s =>
            s.LoadSettingsSync() == new AppSettings { VerificationMode = CopyVerificationMode.QuickSizeAndCount });
        TransferBatchProcessor processor = new(
            NullLogger<TransferBatchProcessor>.Instance,
            settingsMock,
            new VerificationService(NullLogger<VerificationService>.Instance),
            Mock.Of<IShellCopyEngine>());

        GameEntry game = new("SafeGame", sourceDir, 1024, null, DateTime.UtcNow, false);
        TransferItem traversalItem = new(game, OnlyRelativePaths: ["..\\..\\outside.txt", "valid.bin"]);
        TransferOutcome outcome = processor.Process(
            new TransferRequest([traversalItem], TransferQueueTestFactory.CreateDrive(), destRoot),
            progress: null,
            CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.False(File.Exists(Path.Combine(destRoot, "outside.txt")));
        Assert.Equal("OK", await File.ReadAllTextAsync(Path.Combine(destRoot, "SafeGame", "valid.bin")));
        TransferCompletedItemDescriptor descriptor = Assert.Single(outcome.ItemResults!);
        Assert.Equal(["..\\..\\outside.txt"], descriptor.FailedRelativePaths);
    }

    [Fact]
    public async Task DryRunMode_SimulatesWithoutWritingFilesOrRecordingHistoryOrReservingSpace()
    {
        string sourceDir = Path.Combine(_tempRoot, "SrcDry", "DryGame");
        string nonExistentDest = Path.Combine(_tempRoot, "DryDriveDest");
        Directory.CreateDirectory(sourceDir);
        await File.WriteAllBytesAsync(Path.Combine(sourceDir, "pak1.bin"), new byte[1500]);

        Mock<IShellCopyEngine> engineMock = new(MockBehavior.Strict);
        ISettingsService settingsMock = Mock.Of<ISettingsService>(s => s.LoadSettingsSync() == new AppSettings { PriceTier1 = 200 });

        TransferBatchProcessor processor = new(
            NullLogger<TransferBatchProcessor>.Instance,
            settingsMock,
            new VerificationService(NullLogger<VerificationService>.Instance),
            engineMock.Object);

        RemovableDrive drive = TransferQueueTestFactory.CreateDrive("E:");
        GameEntry game = new("DryGame", sourceDir, 1500, null, DateTime.UtcNow, false);

        TransferOutcome outcome = processor.Process(
            new TransferRequest([new TransferItem(game)], drive, nonExistentDest, IsDryRun: true),
            progress: null,
            CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.True(outcome.IsDryRun);
        Assert.StartsWith("Dry run:", outcome.Message, StringComparison.Ordinal);
        Assert.Equal(1500L, outcome.BytesTransferred);
        Assert.False(Directory.Exists(nonExistentDest));
        engineMock.VerifyNoOtherCalls();

        // Queue service must not reserve capacity or persist dry runs to SQLite, and CopyHistoryService must skip persisting them.
        string dbName = $"DryHistory_{Guid.NewGuid():N}";
        SqliteConnectionFactory dbFactory = new($"Data Source={dbName};Mode=Memory;Cache=Shared", ":memory:");
        await using SqliteConnection anchor = dbFactory.CreateConnection();
        await anchor.OpenAsync();

        StrongReferenceMessenger messenger = new();
        using CopyHistoryService historyService = new(dbFactory, messenger, NullLogger<CopyHistoryService>.Instance);
        await historyService.InitializeAsync();

        Mock<ITransferQueuePersistenceService> persistenceMock = new();
        Mock<IFileTransferService> blockingTransferMock = new();
        TaskCompletionSource dryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseDry = new(TaskCreationOptions.RunContinuationsAsynchronously);
        blockingTransferMock
            .Setup(t => t.TransferGamesAsync(It.IsAny<TransferRequest>(), It.IsAny<IProgress<TransferProgress>?>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                _ = dryStarted.TrySetResult();
                await releaseDry.Task;
                return outcome;
            });

        using TransferQueueService queueService = new(
            blockingTransferMock.Object,
            NullLogger<TransferQueueService>.Instance,
            CreateSyncDispatcher(),
            settingsMock,
            Mock.Of<IBatchNotificationService>(),
            messenger,
            persistenceMock.Object);

        TransferQueueItem queued = queueService.Enqueue(
            [new TransferItem(game)],
            drive,
            nonExistentDest,
            new TransferEnqueueOptions(IsDryRun: true));

        await dryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0L, queueService.GetReservedBytes("E:"));
        persistenceMock.Verify(p => p.SavePendingItemAsync(It.IsAny<TransferQueueItem>(), It.IsAny<CancellationToken>()), Times.Never);

        TaskCompletionSource dryCompletedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        queued.PropertyChanged += (_, _) =>
        {
            if (queued.Status == TransferQueueItemStatus.Completed)
            {
                _ = dryCompletedTcs.TrySetResult();
            }
        };

        releaseDry.SetResult();
        await dryCompletedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TransferQueueItemStatus.Completed, queued.Status);

        PagedResult<CopyHistoryRecord> historyPage = await historyService.GetPagedRecordsAsync();
        Assert.Empty(historyPage.Items);
    }

    [Fact]
    public async Task BatchPreflightEvaluator_AndViewModel_EvaluateFitWarningsAndFat32()
    {
        RemovableDrive exFatDrive = new("E:", "USB", "exFAT", TotalBytes: 10_000_000_000L, FreeBytes: 5_000_000_000L, UsedPercentage: 50.0);
        GameEntry g1 = new("G1", @"C:\G1", 2_000_000_000L, null, DateTime.UtcNow, false);
        GameEntry g2 = new("G2", @"C:\G2", 2_800_000_000L, null, DateTime.UtcNow, false);

        BatchPreflightSummary? fits = BatchPreflightEvaluator.Evaluate([g1], exFatDrive, queuedReservedBytes: 0);
        Assert.NotNull(fits);
        Assert.True(fits!.WillFit);
        Assert.Equal(ValidationSeverity.Success, fits.Severity);

        BatchPreflightSummary? tight = BatchPreflightEvaluator.Evaluate([g1, g2], exFatDrive, queuedReservedBytes: 0);
        Assert.NotNull(tight);
        Assert.True(tight!.WillFit);
        Assert.Equal(ValidationSeverity.Warning, tight.Severity);

        BatchPreflightSummary? tooBigWithReserved = BatchPreflightEvaluator.Evaluate([g1, g2], exFatDrive, queuedReservedBytes: 500_000_000L);
        Assert.NotNull(tooBigWithReserved);
        Assert.False(tooBigWithReserved!.WillFit);
        Assert.Equal(ValidationSeverity.Error, tooBigWithReserved.Severity);
        Assert.Contains("short by", tooBigWithReserved.SummaryText, StringComparison.Ordinal);

        RemovableDrive fat32Drive = new("F:", "FAT", "FAT32", TotalBytes: 32_000_000_000L, FreeBytes: 20_000_000_000L, UsedPercentage: 37.5);
        GameEntry huge = new("Huge", @"C:\Huge", 5_000_000_000L, null, DateTime.UtcNow, true);
        BatchPreflightSummary? fat32Err = BatchPreflightEvaluator.Evaluate([huge], fat32Drive, queuedReservedBytes: 0);
        Assert.NotNull(fat32Err);
        Assert.False(fat32Err!.WillFit);
        Assert.Equal(ValidationSeverity.Error, fat32Err.Severity);
        Assert.Contains("FAT32", fat32Err.SummaryText, StringComparison.Ordinal);

        Mock<IDriveDiscoveryService> discoveryMock = new();
        discoveryMock.Setup(d => d.GetRemovableDrivesAsync()).ReturnsAsync([exFatDrive]);
        Mock<IDriveValidationService> validationMock = new();
        validationMock
            .Setup(v => v.ValidateTransferAsync(It.IsAny<IEnumerable<GameEntry>>(), It.IsAny<RemovableDrive>(), It.IsAny<string>()))
            .ReturnsAsync([new ValidationResult(true, ValidationSeverity.Info, "Preflight validated OK")]);

        Mock<ITransferQueueService> queueMock = new();
        queueMock.SetupGet(q => q.QueueItems).Returns([]);
        using DriveCoordinatorService coordinator = new(discoveryMock.Object, validationMock.Object);
        StrongReferenceMessenger messenger = new();

        using TransferQueueViewModel vm = new(
            coordinator,
            queueMock.Object,
            Mock.Of<IFolderStatsService>(),
            Mock.Of<IFolderPickerService>(),
            new FileSystemService(),
            Mock.Of<IConflictPromptService>(),
            Mock.Of<IProcessService>(),
            Mock.Of<IDialogService>(),
            CreateSyncDispatcher(),
            messenger,
            NullLogger<TransferQueueViewModel>.Instance);

        await vm.InitializeAsync();
        await vm.RunFullPreflightAsync([g1]);

        Assert.Single(vm.ValidationMessages);
        Assert.Equal("Preflight validated OK", vm.ValidationMessages[0].Message);
        queueMock.Verify(q => q.Enqueue(It.IsAny<IReadOnlyList<TransferItem>>(), It.IsAny<RemovableDrive>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task DriveProfileService_PersistsSafelyAndViewModelAppliesProfileDefaultsWithoutPrompting()
    {
        string dbName = $"DriveProfiles_{Guid.NewGuid():N}";
        SqliteConnectionFactory factory = new($"Data Source={dbName};Mode=Memory;Cache=Shared", ":memory:");
        await using SqliteConnection anchor = factory.CreateConnection();
        await anchor.OpenAsync();

        using DriveProfileService profileService = new(factory, NullLogger<DriveProfileService>.Instance);

        RemovableDrive driveAsE = new("E:", "MY_ARCHIVE", "exFAT", 64_000_000_000L, 40_000_000_000L, 37.5, "SanDisk");
        RemovableDrive sameDriveAsG = new("G:", "MY_ARCHIVE", "exFAT", 64_000_000_000L, 38_000_000_000L, 40.0, "SanDisk");

        string keyE = profileService.ComputeProfileKey(driveAsE);
        string keyG = profileService.ComputeProfileKey(sameDriveAsG);
        Assert.Equal(keyE, keyG);

        // Traversal attempt resolves back to drive root cleanly.
        DriveProfile malicious = new(keyE, "Bad", @"..\Windows", CopyAction.Merge, null);
        Assert.Equal(@"G:\", profileService.ResolveDestinationPath(sameDriveAsG, malicious));

        // Real temp folder acts as destination root for enqueue conflict check.
        string sourceGameDir = Path.Combine(_tempRoot, "ProfileSrc", "ProfileGame");
        string destDriveRoot = Path.Combine(_tempRoot, "ProfileDest");
        string destSubfolder = Path.Combine(destDriveRoot, "CustomGames");
        Directory.CreateDirectory(sourceGameDir);
        Directory.CreateDirectory(Path.Combine(destSubfolder, "ProfileGame"));

        DriveProfile savedProfile = new(
            keyE,
            "MY_ARCHIVE",
            "CustomGames",
            CopyAction.Merge,
            CopyVerificationMode.FullSha256);
        await profileService.SaveProfileAsync(savedProfile);

        DriveProfile? loaded = await profileService.GetProfileAsync(sameDriveAsG);
        Assert.NotNull(loaded);
        Assert.Equal("CustomGames", loaded!.DefaultDestinationSubfolder);
        Assert.Equal(CopyAction.Merge, loaded.DefaultConflictAction);
        Assert.Equal(CopyVerificationMode.FullSha256, loaded.VerificationModeOverride);
        Assert.Equal(@"G:\CustomGames", profileService.ResolveDestinationPath(sameDriveAsG, loaded));

        Mock<IDriveDiscoveryService> discoveryMock = new();
        discoveryMock.Setup(d => d.GetRemovableDrivesAsync()).ReturnsAsync([driveAsE]);
        Mock<IDriveValidationService> validationMock = new();
        validationMock
            .Setup(v => v.ValidateTransferAsync(It.IsAny<IEnumerable<GameEntry>>(), It.IsAny<RemovableDrive>(), It.IsAny<string>()))
            .ReturnsAsync([new ValidationResult(true, ValidationSeverity.Info, "OK")]);
        using DriveCoordinatorService coordinator = new(discoveryMock.Object, validationMock.Object);

        List<TransferItem> capturedItems = [];
        TransferEnqueueOptions capturedOptions = default;
        TaskCompletionSource enqueuedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Mock<ITransferQueueService> queueMock = new();
        queueMock.SetupGet(q => q.QueueItems).Returns([]);
        queueMock
            .Setup(q => q.Enqueue(It.IsAny<IReadOnlyList<TransferItem>>(), It.IsAny<RemovableDrive>(), It.IsAny<string>(), It.IsAny<TransferEnqueueOptions>()))
            .Callback<IReadOnlyList<TransferItem>, RemovableDrive, string, TransferEnqueueOptions>((items, _, _, options) =>
            {
                capturedItems.AddRange(items);
                capturedOptions = options;
                _ = enqueuedTcs.TrySetResult();
            })
            .Returns((IReadOnlyList<TransferItem> items, RemovableDrive d, string p, TransferEnqueueOptions o) =>
                new TransferQueueItem(items, d, p, 100, o.IsDryRun, o.VerificationModeOverride));

        Mock<IConflictPromptService> conflictMock = new(MockBehavior.Strict);
        StrongReferenceMessenger messenger = new();

        using TransferQueueViewModel vm = new(
            coordinator,
            queueMock.Object,
            Mock.Of<IFolderStatsService>(),
            Mock.Of<IFolderPickerService>(),
            new FileSystemService(),
            conflictMock.Object,
            Mock.Of<IProcessService>(),
            Mock.Of<IDialogService>(),
            CreateSyncDispatcher(),
            messenger,
            NullLogger<TransferQueueViewModel>.Instance,
            queuePersistenceService: null,
            driveProfileService: profileService);

        TaskCompletionSource profileLoadedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PropertyChanged += (_, _) =>
        {
            if (vm.ActiveDriveProfile is not null)
            {
                _ = profileLoadedTcs.TrySetResult();
            }
        };

        await vm.InitializeAsync();
        if (vm.ActiveDriveProfile is null)
        {
            await profileLoadedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.NotNull(vm.ActiveDriveProfile);
        Assert.Equal(@"E:\CustomGames", vm.CustomDestinationPath);

        // Override CustomDestinationPath to the existing temp folder for filesystem conflict check while keeping active profile policy.
        vm.CustomDestinationPath = destSubfolder;
        await vm.EnqueueEntriesAsync([new GameEntry("ProfileGame", sourceGameDir, 1024, null, DateTime.UtcNow, false)]);
        await enqueuedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        TransferItem enqueued = Assert.Single(capturedItems);
        Assert.Equal(CopyAction.Merge, enqueued.Action);
        Assert.Equal(CopyVerificationMode.FullSha256, capturedOptions.VerificationModeOverride);
        conflictMock.VerifyNoOtherCalls();

        await vm.ClearDriveProfileCommand.ExecuteAsync(null);
        Assert.Null(vm.ActiveDriveProfile);
        Assert.Null(await profileService.GetProfileAsync(driveAsE));
    }
}

