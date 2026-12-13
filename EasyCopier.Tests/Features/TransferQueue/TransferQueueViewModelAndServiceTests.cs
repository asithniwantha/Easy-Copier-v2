using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Features.TransferQueue;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Models;
using EasyCopier.Shared.Platform;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace EasyCopier.Tests.Features.TransferQueue;

public sealed class TransferQueueViewModelAndServiceTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"EasyCopierQueueTest_{Guid.NewGuid():N}");

    public TransferQueueViewModelAndServiceTests()
    {
        _ = Directory.CreateDirectory(_tempRoot);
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
        return mock.Object;
    }

    [Fact]
    public async Task TransferQueueService_ProcessesEnqueuedItemAndPublishesBatchCompletedMessage()
    {
        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsSync()).Returns(new AppSettings { PriceTier1 = 100 });

        Mock<IFileTransferService> fileTransferMock = new();
        Mock<IBatchNotificationService> notifyMock = new();
        StrongReferenceMessenger messenger = new();

        TaskCompletionSource<TransferBatchCompletedMessage> messageReceivedTcs = new();
        messenger.Register<TransferQueueViewModelAndServiceTests, TransferBatchCompletedMessage>(
            this,
            (recipient, msg) =>
            {
                messageReceivedTcs.TrySetResult(msg);
            });

        TaskCompletionSource itemCompletedTcs = new();

        TransferCompletedItemDescriptor itemDesc = new(
            "Game A",
            @"D:\Games\Game A",
            @"E:\Game A",
            2048,
            IsSuccess: true,
            Amount: 100,
            BatchAmount: 100,
            ErrorLog: string.Empty,
            SubFilesJson: "[]",
            Duration: TimeSpan.FromSeconds(3),
            StatusText: "Completed");

        fileTransferMock
            .Setup(f => f.TransferGamesAsync(It.IsAny<TransferRequest>(), It.IsAny<IProgress<TransferProgress>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TransferOutcome(true, "Copied 1 item", 1, 2048, DateTime.UtcNow, TimeSpan.FromSeconds(3), [itemDesc]));

        using TransferQueueService service = new(
            fileTransferMock.Object,
            NullLogger<TransferQueueService>.Instance,
            CreateSyncDispatcher(),
            settingsMock.Object,
            notifyMock.Object,
            messenger);
        service.ItemCompleted += (sender, completedItem) =>
        {
            itemCompletedTcs.TrySetResult();
        };

        using TransferActivityMonitor monitor = new(service);

        RemovableDrive drive = new("E:", "USB_DRIVE", "exFAT", 10_000_000_000L, 5_000_000_000L, 10.0);
        GameEntry game = new("Game A", @"D:\Games\Game A", 2048, null, DateTime.UtcNow, false);
        TransferQueueItem queued = service.Enqueue([new TransferItem(game)], drive, @"E:\");

        TransferBatchCompletedMessage msg = await messageReceivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await itemCompletedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("E:", msg.TargetDriveLetter);
        Assert.Equal("USB_DRIVE", msg.TargetDriveLabel);
        Assert.Equal(1, msg.SuccessCount);
        Assert.Equal(0, msg.FailureCount);
        Assert.Equal(2048L, msg.TotalBytesTransferred);
        Assert.Single(msg.ItemResults!);
        Assert.Equal("Completed", msg.ItemResults![0].StatusText);

        Assert.Equal(TransferQueueItemStatus.Completed, queued.Status);
        Assert.False(monitor.HasActiveTransfers);

        service.ClearFinished();
        Assert.Empty(service.QueueItems);
    }

    [Fact]
    public async Task TransferQueueViewModel_ResolvesConflictsAndEnqueuesViaMessenger()
    {
        string gameFolder = Path.Combine(_tempRoot, "Source", "ExistingGame");
        string destDriveRoot = Path.Combine(_tempRoot, "DestDrive");
        string destExisting = Path.Combine(destDriveRoot, "ExistingGame");
        Directory.CreateDirectory(gameFolder);
        Directory.CreateDirectory(destExisting);

        Mock<IDriveDiscoveryService> discoveryMock = new();
        RemovableDrive drive = new("E:", "USB", "exFAT", 10_000_000_000L, 5_000_000_000L, 10.0);
        discoveryMock.Setup(d => d.GetRemovableDrivesAsync()).ReturnsAsync([drive]);

        using DriveCoordinatorService coordinator = new(discoveryMock.Object, new DriveValidationService(NullLogger<DriveValidationService>.Instance));

        Mock<ITransferQueueService> queueMock = new();
        System.Collections.ObjectModel.ObservableCollection<TransferQueueItem> queueCollection = [];
        queueMock.SetupGet(q => q.QueueItems).Returns(queueCollection);

        List<TransferItem>? enqueuedItems = null;
        TaskCompletionSource enqueuedTcs = new();
        queueMock
            .Setup(q => q.Enqueue(It.IsAny<IReadOnlyList<TransferItem>>(), It.IsAny<RemovableDrive>(), It.IsAny<string>()))
            .Callback<IReadOnlyList<TransferItem>, RemovableDrive, string>((items, d, p) =>
            {
                enqueuedItems = [.. items];
                _ = enqueuedTcs.TrySetResult();
            })
            .Returns((IReadOnlyList<TransferItem> items, RemovableDrive d, string p) => new TransferQueueItem(items, d, p, 100));

        Mock<IFolderStatsService> folderStatsMock = new();
        folderStatsMock.Setup(t => t.GetFolderStatsAsync(It.IsAny<string>())).ReturnsAsync((1024L, 2));

        Mock<IConflictPromptService> conflictMock = new();
        conflictMock
            .Setup(c => c.PromptConflictAsync("ExistingGame", 1024L, 2, 1024L, 2))
            .ReturnsAsync((CopyAction.Replace, true));

        StrongReferenceMessenger messenger = new();

        using TransferQueueViewModel vm = new(
            coordinator,
            queueMock.Object,
            folderStatsMock.Object,
            new Mock<IFolderPickerService>().Object,
            new FileSystemService(),
            conflictMock.Object,
            new Mock<IProcessService>().Object,
            new Mock<IDialogService>().Object,
            CreateSyncDispatcher(),
            messenger,
            NullLogger<TransferQueueViewModel>.Instance);

        await vm.InitializeAsync();
        vm.CustomDestinationPath = destDriveRoot;

        // Bypass root drive letter match just to point at temp test folder for conflict prompt check
        await vm.EnqueueEntriesAsync([new GameEntry("ExistingGame", gameFolder, 1024L, null, DateTime.UtcNow, false)]);

        await enqueuedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(enqueuedItems);
        Assert.Single(enqueuedItems!);
        Assert.Equal(CopyAction.Replace, enqueuedItems![0].Action);
        Assert.Null(vm.CustomDestinationPath);
    }

    [Fact]
    public void TransferQueueService_CachesSettingsAcrossEnqueuesAndRefreshesOnSettingsChanged()
    {
        Mock<IFileTransferService> transferMock = new();
        transferMock
            .Setup(t => t.TransferGamesAsync(It.IsAny<TransferRequest>(), It.IsAny<IProgress<TransferProgress>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TransferOutcome(true, "Copied", 1, 1024, DateTime.Now));

        int loadCount = 0;
        AppSettings currentSettings = new() { PriceTier1 = 100 };
        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsSync()).Returns(() =>
        {
            Interlocked.Increment(ref loadCount);
            return currentSettings;
        });

        StrongReferenceMessenger messenger = new();
        using TransferQueueService service = new(
            transferMock.Object,
            NullLogger<TransferQueueService>.Instance,
            CreateSyncDispatcher(),
            settingsMock.Object,
            Mock.Of<IBatchNotificationService>(),
            messenger);

        RemovableDrive drive = TransferQueueTestFactory.CreateDrive();
        IReadOnlyList<TransferItem> items = TransferQueueTestFactory.CreateItems();

        TransferQueueItem first = service.Enqueue(items, drive, @"E:\");
        TransferQueueItem second = service.Enqueue(items, drive, @"E:\");

        Assert.Equal(100, first.TotalPrice);
        Assert.Equal(100, second.TotalPrice);
        Assert.Equal(1, loadCount);

        currentSettings = new AppSettings { PriceTier1 = 250 };
        messenger.Send(new SettingsChangedMessage(SourcePathsUpdated: false, PriceTiersUpdated: true));

        TransferQueueItem third = service.Enqueue(items, drive, @"E:\");
        Assert.Equal(250, third.TotalPrice);
        Assert.Equal(2, loadCount);
    }

    [Fact]
    public async Task ReceiveEnqueueMessages_SerializesConcurrentRequestsAndRecoversFromFailures()
    {
        string game1Dir = Path.Combine(_tempRoot, "Src", "GameOne");
        string game2Dir = Path.Combine(_tempRoot, "Src", "GameTwo");
        string destDriveRoot = Path.Combine(_tempRoot, "DestDriveSerial");
        Directory.CreateDirectory(game1Dir);
        Directory.CreateDirectory(game2Dir);
        Directory.CreateDirectory(Path.Combine(destDriveRoot, "GameOne"));

        RemovableDrive drive = new("E:", "USB", "exFAT", 10_000_000_000L, 5_000_000_000L, 10.0);
        Mock<IDriveDiscoveryService> discoveryMock = new();
        discoveryMock.Setup(d => d.GetRemovableDrivesAsync()).ReturnsAsync([drive]);

        int validationCalls = 0;
        TaskCompletionSource firstValidationEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondValidationEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseFirstPrompt = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Mock<IDriveValidationService> validationMock = new();
        validationMock
            .Setup(v => v.ValidateTransferAsync(It.IsAny<IEnumerable<GameEntry>>(), It.IsAny<RemovableDrive>(), It.IsAny<string>()))
            .Returns((IEnumerable<GameEntry> games, RemovableDrive _, string _) =>
            {
                int call = Interlocked.Increment(ref validationCalls);
                if (call == 1)
                {
                    firstValidationEntered.TrySetResult();
                    return Task.FromResult<IReadOnlyList<EasyCopier.Shared.Models.ValidationResult>>(
                        [new(true, EasyCopier.Shared.Models.ValidationSeverity.Info, "OK")]);
                }

                if (call == 2)
                {
                    // Simulate an unexpected failure on the second message; worker must observe/log and continue to the third.
                    throw new NotSupportedException("Simulated unexpected validation failure");
                }

                secondValidationEntered.TrySetResult();
                return Task.FromResult<IReadOnlyList<EasyCopier.Shared.Models.ValidationResult>>(
                    [new(true, EasyCopier.Shared.Models.ValidationSeverity.Info, "OK")]);
            });

        using DriveCoordinatorService coordinator = new(discoveryMock.Object, validationMock.Object);

        int activeConflictPrompts = 0;
        int maxConcurrentPrompts = 0;
        TaskCompletionSource promptEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Mock<IConflictPromptService> conflictMock = new();
        conflictMock
            .Setup(c => c.PromptConflictAsync(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<long>(), It.IsAny<int>()))
            .Returns(async () =>
            {
                int current = Interlocked.Increment(ref activeConflictPrompts);
                maxConcurrentPrompts = Math.Max(maxConcurrentPrompts, current);
                promptEntered.TrySetResult();
                await releaseFirstPrompt.Task;
                _ = Interlocked.Decrement(ref activeConflictPrompts);
                return (CopyAction.Replace, true);
            });

        List<string> enqueuedNames = [];
        TaskCompletionSource thirdEnqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<ITransferQueueService> queueMock = new();
        System.Collections.ObjectModel.ObservableCollection<TransferQueueItem> queueCollection = [];
        queueMock.SetupGet(q => q.QueueItems).Returns(queueCollection);
        queueMock
            .Setup(q => q.Enqueue(It.IsAny<IReadOnlyList<TransferItem>>(), It.IsAny<RemovableDrive>(), It.IsAny<string>()))
            .Callback<IReadOnlyList<TransferItem>, RemovableDrive, string>((items, _, _) =>
            {
                enqueuedNames.AddRange(items.Select(i => i.Game.Name));
                if (enqueuedNames.Contains("GameThree", StringComparer.Ordinal))
                {
                    thirdEnqueued.TrySetResult();
                }
            })
            .Returns((IReadOnlyList<TransferItem> items, RemovableDrive d, string p) => new TransferQueueItem(items, d, p, 100));

        Mock<IFolderStatsService> folderStatsMock = new();
        folderStatsMock.Setup(f => f.GetFolderStatsAsync(It.IsAny<string>())).ReturnsAsync((512L, 1));

        StrongReferenceMessenger messenger = new();

        using TransferQueueViewModel vm = new(
            coordinator,
            queueMock.Object,
            folderStatsMock.Object,
            Mock.Of<IFolderPickerService>(),
            new FileSystemService(),
            conflictMock.Object,
            Mock.Of<IProcessService>(),
            Mock.Of<IDialogService>(),
            CreateSyncDispatcher(),
            messenger,
            NullLogger<TransferQueueViewModel>.Instance);

        await vm.InitializeAsync();
        vm.CustomDestinationPath = destDriveRoot;

        // Send 3 messages rapidly while #1 pauses inside the conflict prompt.
        messenger.Send(new EnqueueTransferRequestMessage([new TransferSourceItem("GameOne", game1Dir, 512, 100, false)], "E:"));
        await promptEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        messenger.Send(new EnqueueTransferRequestMessage([new TransferSourceItem("GameTwo", game2Dir, 512, 100, false)], "E:"));
        messenger.Send(new EnqueueTransferRequestMessage([new TransferSourceItem("GameThree", game2Dir, 512, 100, false)], "E:"));

        // Give background work a brief window; #2 and #3 must NOT have started validation while #1 is still prompting.
        await Task.Delay(75);
        Assert.Equal(1, Volatile.Read(ref validationCalls));

        releaseFirstPrompt.SetResult();

        await thirdEnqueued.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, maxConcurrentPrompts);
        Assert.Equal(["GameOne", "GameThree"], enqueuedNames);
    }

    [Fact]
    public async Task FolderStatsService_ComputesFileAndDirectoryStats()
    {
        string folder = Path.Combine(_tempRoot, "StatsFolder");
        string sub = Path.Combine(folder, "Sub");
        Directory.CreateDirectory(sub);
        string f1 = Path.Combine(folder, "a.bin");
        string f2 = Path.Combine(sub, "b.bin");
        await File.WriteAllBytesAsync(f1, new byte[120]);
        await File.WriteAllBytesAsync(f2, new byte[380]);

        FolderStatsService service = new(NullLogger<FolderStatsService>.Instance);

        (long dirSize, int dirCount) = await service.GetFolderStatsAsync(folder);
        Assert.Equal(500, dirSize);
        Assert.Equal(2, dirCount);

        (long fileSize, int fileCount) = await service.GetFolderStatsAsync(f1);
        Assert.Equal(120, fileSize);
        Assert.Equal(1, fileCount);
    }

    [Fact]
    public async Task TransferQueueViewModel_DriveEmptyState_AggregateSummaries_AndCancelConfirmationWork()
    {
        System.Collections.ObjectModel.ObservableCollection<TransferQueueItem> queue = [];
        Mock<ITransferQueueService> queueMock = new();
        queueMock.SetupGet(q => q.QueueItems).Returns(queue);
        queueMock.Setup(q => q.CancelItem(It.IsAny<TransferQueueItem>()))
            .Callback<TransferQueueItem>(i => i.Cancel());

        Mock<IDialogService> dialogMock = new();
        dialogMock.Setup(d => d.ShowConfirmationDialogAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>()))
            .ReturnsAsync(false);

        using TransferQueueViewModel vm = new(
            Mock.Of<IDriveCoordinatorService>(),
            queueMock.Object,
            Mock.Of<IFolderStatsService>(),
            Mock.Of<IFolderPickerService>(),
            Mock.Of<IFileSystemService>(),
            Mock.Of<IConflictPromptService>(),
            Mock.Of<IProcessService>(),
            dialogMock.Object,
            CreateSyncDispatcher(),
            new StrongReferenceMessenger(),
            NullLogger<TransferQueueViewModel>.Instance);

        Assert.True(vm.HasNoDrives);
        Assert.False(vm.HasAvailableDrives);

        RemovableDrive lowDrive = new("E:", "USB", "exFAT", 100_000_000_000L, 10_000_000_000L, 90.0);
        vm.AvailableDrives.Add(lowDrive);
        vm.SelectedDrive = lowDrive;

        Assert.False(vm.HasNoDrives);
        Assert.True(vm.HasAvailableDrives);
        Assert.True(vm.IsSelectedDriveLowSpace);
        Assert.Equal("90% used", vm.DriveUsedPercentLabel);

        GameEntry game = new("Cyberpunk", @"D:\Games\CP2077", 50_000_000_000L, null, DateTime.UtcNow, false);
        using TransferQueueItem item = new([new TransferItem(game)], lowDrive, @"E:\", 400);
        Assert.True(item.TryBeginRun());
        item.ProgressPercentage = 20.0;
        item.CurrentSpeedMBps = 50.0;

        queue.Add(item);

        Assert.True(vm.HasActiveDriveSummaries);
        DriveTransferSummary summary = Assert.Single(vm.ActiveDriveSummaries);
        Assert.Equal("E:", summary.DriveLetter);
        Assert.Equal(20.0, summary.OverallProgressPercentage);
        Assert.Contains("20%", summary.SummaryText, StringComparison.Ordinal);

        Assert.False(item.ShowSpeedGraph);
        vm.ToggleSpeedGraphCommand.Execute(item);
        Assert.True(item.ShowSpeedGraph);

        await vm.CancelQueueItemCommand.ExecuteAsync(item);
        dialogMock.Verify(d => d.ShowConfirmationDialogAsync(
            "Cancel transfer?",
            It.IsAny<string>(),
            "Cancel transfer",
            "Keep copying"), Times.Once);
        Assert.Equal(TransferQueueItemStatus.InProgress, item.Status);
    }

    [Fact]
    public async Task TransferQueueViewModel_EnqueueToMultipleDrivesAsync_BroadcastsToAllSelectedDrives()
    {
        System.Collections.ObjectModel.ObservableCollection<TransferQueueItem> queue = [];
        List<(string DriveLetter, string DestPath)> enqueued = [];
        Mock<ITransferQueueService> queueMock = new();
        queueMock.SetupGet(q => q.QueueItems).Returns(queue);
        queueMock
            .Setup(q => q.Enqueue(It.IsAny<IReadOnlyList<TransferItem>>(), It.IsAny<RemovableDrive>(), It.IsAny<string>()))
            .Returns((IReadOnlyList<TransferItem> items, RemovableDrive d, string p) =>
            {
                enqueued.Add((d.DriveLetter, p));
                TransferQueueItem item = new(items, d, p, 100);
                queue.Add(item);
                return item;
            });

        RemovableDrive driveE = new("E:", "USB-1", "exFAT", 64_000_000_000L, 32_000_000_000L, 50.0);
        RemovableDrive driveF = new("F:", "USB-2", "exFAT", 64_000_000_000L, 32_000_000_000L, 50.0);

        Mock<IDriveCoordinatorService> coordinatorMock = new();
        coordinatorMock.Setup(c => c.GetRemovableDrivesAsync()).ReturnsAsync([driveE, driveF]);
        coordinatorMock
            .Setup(c => c.ValidateTransferAsync(It.IsAny<IReadOnlyList<GameEntry>>(), It.IsAny<RemovableDrive>(), It.IsAny<string>()))
            .ReturnsAsync([new ValidationResult(true, ValidationSeverity.Info, "OK")]);

        Mock<IFileSystemService> fsMock = new();
        fsMock.Setup(f => f.DirectoryExists(It.IsAny<string>())).Returns(false);
        fsMock.Setup(f => f.FileExists(It.IsAny<string>())).Returns(false);

        using TransferQueueViewModel vm = new(
            coordinatorMock.Object,
            queueMock.Object,
            Mock.Of<IFolderStatsService>(),
            Mock.Of<IFolderPickerService>(),
            fsMock.Object,
            Mock.Of<IConflictPromptService>(),
            Mock.Of<IProcessService>(),
            Mock.Of<IDialogService>(),
            CreateSyncDispatcher(),
            new StrongReferenceMessenger(),
            NullLogger<TransferQueueViewModel>.Instance);

        await vm.InitializeAsync();

        Assert.True(vm.HasMultipleDrives);
        Assert.Equal(2, vm.BroadcastDrives.Count);

        GameEntry game = new("Hades", @"C:\Games\Hades", 8_000_000_000L, null, DateTime.UtcNow, false);
        int queuedCount = await vm.EnqueueToMultipleDrivesAsync([game], [driveE, driveF]);

        Assert.Equal(2, queuedCount);
        Assert.Equal(2, enqueued.Count);
        Assert.Contains(enqueued, x => x.DriveLetter == "E:");
        Assert.Contains(enqueued, x => x.DriveLetter == "F:");
    }
}
