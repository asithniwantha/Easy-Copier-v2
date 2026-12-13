using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Features.TransferQueue;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Persistence;
using EasyCopier.Shared.Platform;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace EasyCopier.Tests.Features.TransferQueue;

public sealed class TransferQueuePersistenceTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"EasyCopierQueueDb_{Guid.NewGuid():N}");

    public TransferQueuePersistenceTests()
    {
        _ = Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private string DbPath => Path.Combine(_tempRoot, "queue.db");

    private SqliteConnectionFactory CreateFactory() => new($"Data Source={DbPath}", DbPath);

    private static IDispatcherService CreateSyncDispatcher()
    {
        Mock<IDispatcherService> mock = new();
        mock.Setup(d => d.HasThreadAccess).Returns(true);
        mock.Setup(d => d.TryEnqueue(It.IsAny<Action>())).Returns((Action a) =>
        {
            a();
            return true;
        });
        return mock.Object;
    }

    [Fact]
    public async Task PersistenceService_SavesLoadsAndRemovesPendingBatchesInSqlite()
    {
        using TransferQueuePersistenceService writer = new(CreateFactory(), NullLogger<TransferQueuePersistenceService>.Instance);
        await writer.InitializeAsync();

        TransferItem item1 = new(new GameEntry("Hades", @"C:\Games\Hades", 4096, null, new DateTime(2025, 1, 1), false, LibraryCategory.Game), CopyAction.Default);
        TransferItem item2 = new(new GameEntry("Doom", @"C:\Games\Doom", 8192, null, new DateTime(2025, 2, 1), true, LibraryCategory.Game), CopyAction.Merge);
        RemovableDrive drive = TransferQueueTestFactory.CreateDrive("E:");

        using TransferQueueItem queueItem = new([item1, item2], drive, @"E:\Games", totalPrice: 200);
        await writer.SavePendingItemAsync(queueItem);

        // Read back from a fresh service instance against the same SQLite database.
        using TransferQueuePersistenceService reader = new(CreateFactory(), NullLogger<TransferQueuePersistenceService>.Instance);
        IReadOnlyList<PersistedTransferQueueBatch> loaded = await reader.LoadPendingItemsAsync();

        PersistedTransferQueueBatch batch = Assert.Single(loaded);
        Assert.Equal(queueItem.Id, batch.QueueItemId);
        Assert.Equal("E:", batch.TargetDrive.DriveLetter);
        Assert.Equal(@"E:\Games", batch.DestinationPath);
        Assert.Equal(2, batch.Items.Count);
        Assert.Equal("Hades", batch.Items[0].Game.Name);
        Assert.Equal(CopyAction.Merge, batch.Items[1].Action);

        await reader.RemovePendingItemAsync(queueItem.Id);
        Assert.Empty(await reader.LoadPendingItemsAsync());
    }

    [Fact]
    public async Task TransferQueueService_PersistsPendingItemWhileActiveAndRemovesOnCompletion()
    {
        using TransferQueuePersistenceService persistence = new(CreateFactory(), NullLogger<TransferQueuePersistenceService>.Instance);
        await persistence.InitializeAsync();

        ControllableTransferService transfer = new();
        Mock<ISettingsService> settings = new();
        settings.Setup(s => s.LoadSettingsSync()).Returns(new AppSettings());

        using TransferQueueService service = new(
            transfer,
            NullLogger<TransferQueueService>.Instance,
            CreateSyncDispatcher(),
            settings.Object,
            Mock.Of<IBatchNotificationService>(),
            new WeakReferenceMessenger(),
            persistence);

        TransferQueueItem item = service.Enqueue(TransferQueueTestFactory.CreateItems(bytes: 2048), TransferQueueTestFactory.CreateDrive("E:"), @"E:\Games");
        ControllableTransferService.PendingTransfer pending = await transfer.WaitForTransferAsync();

        // Flush the persistence channel so the initial pending row write completes deterministically.
        await service.FlushPersistenceAsync();
        Assert.Single(await persistence.LoadPendingItemsAsync());

        TaskCompletionSource completedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        item.PropertyChanged += (_, _) =>
        {
            if (item.Status == TransferQueueItemStatus.Completed)
            {
                _ = completedTcs.TrySetResult();
            }
        };

        pending.Succeed();
        await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.FlushPersistenceAsync();

        Assert.Equal(TransferQueueItemStatus.Completed, item.Status);
        Assert.Empty(await persistence.LoadPendingItemsAsync());
    }

    [Fact]
    public async Task TransferQueueViewModel_InitializeAsync_ResumesOrDiscardsPersistedQueueOnPrompt()
    {
        using TransferQueuePersistenceService persistence = new(CreateFactory(), NullLogger<TransferQueuePersistenceService>.Instance);
        await persistence.InitializeAsync();

        RemovableDrive drive = TransferQueueTestFactory.CreateDrive("E:");
        using TransferQueueItem saved = new(TransferQueueTestFactory.CreateItems(bytes: 1024), drive, @"E:\Games", totalPrice: 100);
        await persistence.SavePendingItemAsync(saved);

        // Case 1: User chooses Resume -> re-enqueues saved batch and clears old persisted row.
        Mock<IDriveCoordinatorService> driveCoord = new();
        driveCoord.Setup(d => d.GetRemovableDrivesAsync()).ReturnsAsync([drive]);

        Mock<ITransferQueueService> queueMock = new();
        queueMock.Setup(q => q.QueueItems).Returns(new ObservableCollection<TransferQueueItem>());

        Mock<IDialogService> dialogAccept = new();
        dialogAccept.Setup(d => d.ShowConfirmationDialogAsync(
                It.Is<string>(t => t.Contains("Resume", StringComparison.OrdinalIgnoreCase)),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>()))
            .ReturnsAsync(true);

        using (TransferQueueViewModel vmAccept = new(
            driveCoord.Object,
            queueMock.Object,
            Mock.Of<IFolderStatsService>(),
            Mock.Of<IFolderPickerService>(),
            Mock.Of<IFileSystemService>(),
            Mock.Of<IConflictPromptService>(),
            Mock.Of<IProcessService>(),
            dialogAccept.Object,
            CreateSyncDispatcher(),
            new WeakReferenceMessenger(),
            NullLogger<TransferQueueViewModel>.Instance,
            persistence))
        {
            await vmAccept.InitializeAsync();
        }

        queueMock.Verify(
            q => q.Enqueue(
                It.Is<IReadOnlyList<TransferItem>>(items => items.Count == 1),
                It.Is<RemovableDrive>(d => d.DriveLetter == "E:"),
                @"E:\Games"),
            Times.Once);
        Assert.Empty(await persistence.LoadPendingItemsAsync());

        // Case 2: User chooses Discard -> clears persisted rows without enqueuing.
        await persistence.SavePendingItemAsync(saved);
        Mock<ITransferQueueService> queueMockDiscard = new();
        queueMockDiscard.Setup(q => q.QueueItems).Returns(new ObservableCollection<TransferQueueItem>());

        Mock<IDialogService> dialogDiscard = new();
        dialogDiscard.Setup(d => d.ShowConfirmationDialogAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>()))
            .ReturnsAsync(false);

        using TransferQueueViewModel vmDiscard = new(
            driveCoord.Object,
            queueMockDiscard.Object,
            Mock.Of<IFolderStatsService>(),
            Mock.Of<IFolderPickerService>(),
            Mock.Of<IFileSystemService>(),
            Mock.Of<IConflictPromptService>(),
            Mock.Of<IProcessService>(),
            dialogDiscard.Object,
            CreateSyncDispatcher(),
            new WeakReferenceMessenger(),
            NullLogger<TransferQueueViewModel>.Instance,
            persistence);

        await vmDiscard.InitializeAsync();

        queueMockDiscard.Verify(
            q => q.Enqueue(It.IsAny<IReadOnlyList<TransferItem>>(), It.IsAny<RemovableDrive>(), It.IsAny<string>()),
            Times.Never);
        Assert.Empty(await persistence.LoadPendingItemsAsync());
    }

    [Fact]
    public async Task PersistenceService_MigratesLegacySchemaAndRoundTripsVerificationModeOverride()
    {
        // Create legacy table without VerificationModeOverride column.
        SqliteConnectionFactory factory = CreateFactory();
        await using (SqliteConnection conn = await factory.CreateOpenConnectionAsync())
        await using (SqliteCommand cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE PendingTransferQueue (
                    QueueItemId TEXT PRIMARY KEY,
                    DriveLetter TEXT NOT NULL,
                    DriveLabel TEXT NOT NULL,
                    DriveFileSystem TEXT NOT NULL,
                    DriveTotalBytes INTEGER NOT NULL,
                    DriveFreeBytes INTEGER NOT NULL,
                    DestinationPath TEXT NOT NULL,
                    ItemsJson TEXT NOT NULL,
                    EnqueuedAtUtc TEXT NOT NULL
                );
                """;
            _ = await cmd.ExecuteNonQueryAsync();
        }

        using TransferQueuePersistenceService service = new(factory, NullLogger<TransferQueuePersistenceService>.Instance);
        await service.InitializeAsync();

        RemovableDrive drive = TransferQueueTestFactory.CreateDrive("E:");
        using TransferQueueItem withOverride = new(
            TransferQueueTestFactory.CreateItems("Overridden"),
            drive,
            @"E:\Games",
            totalPrice: 100,
            verificationModeOverride: CopyVerificationMode.FullSha256);
        using TransferQueueItem withoutOverride = new(
            TransferQueueTestFactory.CreateItems("DefaultMode"),
            drive,
            @"E:\Games",
            totalPrice: 100,
            verificationModeOverride: null);

        await service.SavePendingItemAsync(withOverride);
        await service.SavePendingItemAsync(withoutOverride);

        IReadOnlyList<PersistedTransferQueueBatch> loaded = await service.LoadPendingItemsAsync();
        Assert.Equal(2, loaded.Count);
        PersistedTransferQueueBatch loadedOverride = Assert.Single(loaded, b => b.QueueItemId == withOverride.Id);
        PersistedTransferQueueBatch loadedDefault = Assert.Single(loaded, b => b.QueueItemId == withoutOverride.Id);
        Assert.Equal(CopyVerificationMode.FullSha256, loadedOverride.VerificationModeOverride);
        Assert.Null(loadedDefault.VerificationModeOverride);
    }

    [Fact]
    public async Task TransferQueueService_RapidEnqueueThenCancel_NeverLeavesGhostRow()
    {
        using TransferQueuePersistenceService persistence = new(CreateFactory(), NullLogger<TransferQueuePersistenceService>.Instance);
        await persistence.InitializeAsync();

        ControllableTransferService transfer = new();
        Mock<ISettingsService> settings = new();
        settings.Setup(s => s.LoadSettingsSync()).Returns(new AppSettings());

        using TransferQueueService service = new(
            transfer,
            NullLogger<TransferQueueService>.Instance,
            CreateSyncDispatcher(),
            settings.Object,
            Mock.Of<IBatchNotificationService>(),
            new WeakReferenceMessenger(),
            persistence);

        RemovableDrive drive = TransferQueueTestFactory.CreateDrive("E:");
        _ = service.Enqueue(TransferQueueTestFactory.CreateItems("Blocker"), drive, @"E:\Games");
        ControllableTransferService.PendingTransfer blocker = await transfer.WaitForTransferAsync();

        for (int i = 0; i < 5; i++)
        {
            TransferQueueItem queued = service.Enqueue(TransferQueueTestFactory.CreateItems($"Item{i}"), drive, @"E:\Games");
            service.CancelItem(queued);
        }

        TaskCompletionSource idleTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        service.ItemCompleted += (_, _) =>
        {
            if (transfer.CallCount > 0 && !service.QueueItems.Any(i => i.IsActive))
            {
                _ = idleTcs.TrySetResult();
            }
        };

        blocker.Succeed();
        if (transfer.CallCount == 0 || service.QueueItems.Any(i => i.IsActive))
        {
            await idleTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        await service.FlushPersistenceAsync();
        Assert.Empty(await persistence.LoadPendingItemsAsync());
    }

    [Fact]
    public async Task TransferQueueViewModel_Resume_PreservesDisconnectedBatchesAndPassesVerificationOverride()
    {
        using TransferQueuePersistenceService persistence = new(CreateFactory(), NullLogger<TransferQueuePersistenceService>.Instance);
        await persistence.InitializeAsync();

        RemovableDrive connectedDrive = TransferQueueTestFactory.CreateDrive("E:");
        RemovableDrive disconnectedDrive = TransferQueueTestFactory.CreateDrive("F:");

        using TransferQueueItem connectedItem = new(
            TransferQueueTestFactory.CreateItems("ConnectedGame"),
            connectedDrive,
            @"E:\Games",
            totalPrice: 100,
            verificationModeOverride: CopyVerificationMode.FastXxHash64);
        using TransferQueueItem disconnectedItem = new(
            TransferQueueTestFactory.CreateItems("DisconnectedGame"),
            disconnectedDrive,
            @"F:\Games",
            totalPrice: 100,
            verificationModeOverride: CopyVerificationMode.FullSha256);

        await persistence.SavePendingItemAsync(connectedItem);
        await persistence.SavePendingItemAsync(disconnectedItem);

        Mock<IDriveCoordinatorService> driveCoord = new();
        driveCoord.Setup(d => d.GetRemovableDrivesAsync()).ReturnsAsync([connectedDrive]);

        Mock<ITransferQueueService> queueMock = new();
        queueMock.Setup(q => q.QueueItems).Returns(new ObservableCollection<TransferQueueItem>());

        Mock<IDialogService> dialogAccept = new();
        dialogAccept.Setup(d => d.ShowConfirmationDialogAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>()))
            .ReturnsAsync(true);

        using TransferQueueViewModel vm = new(
            driveCoord.Object,
            queueMock.Object,
            Mock.Of<IFolderStatsService>(),
            Mock.Of<IFolderPickerService>(),
            Mock.Of<IFileSystemService>(),
            Mock.Of<IConflictPromptService>(),
            Mock.Of<IProcessService>(),
            dialogAccept.Object,
            CreateSyncDispatcher(),
            new WeakReferenceMessenger(),
            NullLogger<TransferQueueViewModel>.Instance,
            persistence);

        await vm.InitializeAsync();

        queueMock.Verify(
            q => q.Enqueue(
                It.Is<IReadOnlyList<TransferItem>>(items => items[0].Game.Name == "ConnectedGame"),
                It.Is<RemovableDrive>(d => d.DriveLetter == "E:"),
                @"E:\Games",
                It.Is<TransferEnqueueOptions>(o => o.VerificationModeOverride == CopyVerificationMode.FastXxHash64)),
            Times.Once);

        PersistedTransferQueueBatch remaining = Assert.Single(await persistence.LoadPendingItemsAsync());
        Assert.Equal(disconnectedItem.Id, remaining.QueueItemId);
        Assert.Equal(CopyVerificationMode.FullSha256, remaining.VerificationModeOverride);
    }
}
