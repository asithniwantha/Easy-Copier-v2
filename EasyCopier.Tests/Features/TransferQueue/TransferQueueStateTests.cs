using System.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.TransferQueue;
using EasyCopier.Features.TransferQueue.Models;
using Xunit;

namespace EasyCopier.Tests.Features.TransferQueue;

public sealed class TransferQueueStateTests
{
    private static async Task WaitForStatusAsync(TransferQueueItem item, TransferQueueItemStatus expected)
    {
        if (item.Status == expected)
        {
            return;
        }

        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(object? _, PropertyChangedEventArgs __)
        {
            if (item.Status == expected)
            {
                _ = tcs.TrySetResult();
            }
        }

        item.PropertyChanged += Handler;
        try
        {
            if (item.Status == expected)
            {
                return;
            }

            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            item.PropertyChanged -= Handler;
        }

        Assert.Equal(expected, item.Status);
    }

    [Fact]
    public async Task Item_MovesFromQueuedToInProgressToCompleted()
    {
        ControllableTransferService transfer = new();
        using TransferQueueService service = TransferQueueTestFactory.CreateService(transfer);

        TransferQueueItem item = service.Enqueue(TransferQueueTestFactory.CreateItems(), TransferQueueTestFactory.CreateDrive(), @"E:\");

        ControllableTransferService.PendingTransfer pending = await transfer.WaitForTransferAsync();
        Assert.Equal(TransferQueueItemStatus.InProgress, item.Status);

        pending.Succeed();

        await WaitForStatusAsync(item, TransferQueueItemStatus.Completed);
        Assert.Equal(100.0, item.ProgressPercentage);
    }

    [Fact]
    public async Task Item_IsFailedWhenTransferReportsFailure()
    {
        ControllableTransferService transfer = new();
        using TransferQueueService service = TransferQueueTestFactory.CreateService(transfer);

        TransferQueueItem item = service.Enqueue(TransferQueueTestFactory.CreateItems(), TransferQueueTestFactory.CreateDrive(), @"E:\");
        (await transfer.WaitForTransferAsync()).Fail("disk full");

        await WaitForStatusAsync(item, TransferQueueItemStatus.Failed);
        Assert.Equal("disk full", item.StatusMessage);
    }

    [Fact]
    public async Task ReservedBytes_AreHeldWhileActiveAndReleasedAfterCompletion()
    {
        ControllableTransferService transfer = new();
        using TransferQueueService service = TransferQueueTestFactory.CreateService(transfer);

        TransferQueueItem item = service.Enqueue(TransferQueueTestFactory.CreateItems(bytes: 4096), TransferQueueTestFactory.CreateDrive(), @"E:\");
        ControllableTransferService.PendingTransfer pending = await transfer.WaitForTransferAsync();

        Assert.Equal(4096L, service.GetReservedBytes("E:"));

        pending.Succeed();
        await WaitForStatusAsync(item, TransferQueueItemStatus.Completed);

        Assert.Equal(0L, service.GetReservedBytes("E:"));
    }

    private static string DestinationRoot => Path.GetTempPath();

    [Fact]
    public async Task Cancel_WhileInProgress_KeepsItemActiveUntilTheWorkerStopsThenReportsCancelled()
    {
        ControllableTransferService transfer = new();
        using TransferQueueService service = TransferQueueTestFactory.CreateService(transfer);

        TransferQueueItem item = service.Enqueue(TransferQueueTestFactory.CreateItems(bytes: 4096), TransferQueueTestFactory.CreateDrive(), DestinationRoot);
        ControllableTransferService.PendingTransfer pending = await transfer.WaitForTransferAsync();

        service.CancelItem(item);

        Assert.True(pending.Token.IsCancellationRequested);
        Assert.Equal(TransferQueueItemStatus.InProgress, item.Status);
        Assert.Equal(4096L, service.GetReservedBytes("E:"));

        service.ClearFinished();
        Assert.Contains(item, service.QueueItems);

        pending.Cancel();
        await WaitForStatusAsync(item, TransferQueueItemStatus.Cancelled);
        Assert.Equal(0L, service.GetReservedBytes("E:"));
    }

    [Fact]
    public async Task Cancel_WhileInProgress_IsNotOverwrittenByFailureReportedAfterCancellation()
    {
        ControllableTransferService transfer = new();
        using TransferQueueService service = TransferQueueTestFactory.CreateService(transfer);

        TransferQueueItem item = service.Enqueue(TransferQueueTestFactory.CreateItems(), TransferQueueTestFactory.CreateDrive(), DestinationRoot);
        ControllableTransferService.PendingTransfer pending = await transfer.WaitForTransferAsync();

        service.CancelItem(item);
        pending.Fail("Copy operation was cancelled or failed");

        await WaitForStatusAsync(item, TransferQueueItemStatus.Cancelled);
    }

    [Fact]
    public async Task CancelThenRetry_BeforeTheWorkerDequeues_CopiesOnlyOnce()
    {
        ControllableTransferService transfer = new();
        using TransferQueueService service = TransferQueueTestFactory.CreateService(transfer);
        RemovableDrive drive = TransferQueueTestFactory.CreateDrive();

        TransferQueueItem first = service.Enqueue(TransferQueueTestFactory.CreateItems("First"), drive, DestinationRoot);
        ControllableTransferService.PendingTransfer firstPending = await transfer.WaitForTransferAsync();

        TransferQueueItem second = service.Enqueue(TransferQueueTestFactory.CreateItems("Second"), drive, DestinationRoot);
        service.CancelItem(second);
        Assert.Equal(TransferQueueItemStatus.Cancelled, second.Status);

        service.RetryItem(second);
        Assert.Equal(TransferQueueItemStatus.Queued, second.Status);

        firstPending.Succeed();
        await WaitForStatusAsync(first, TransferQueueItemStatus.Completed);

        ControllableTransferService.PendingTransfer secondPending = await transfer.WaitForTransferAsync();
        secondPending.Succeed();
        await WaitForStatusAsync(second, TransferQueueItemStatus.Completed);

        // Drain the drive channel with a trailing sentinel item to verify no stale duplicate entry executes.
        TransferQueueItem sentinel = service.Enqueue(TransferQueueTestFactory.CreateItems("Sentinel"), drive, DestinationRoot);
        ControllableTransferService.PendingTransfer sentinelPending = await transfer.WaitForTransferAsync();
        Assert.Equal("Sentinel", sentinelPending.Request.Items[0].Game.Name);
        sentinelPending.Succeed();
        await WaitForStatusAsync(sentinel, TransferQueueItemStatus.Completed);
        Assert.Equal(3, transfer.CallCount);
    }

    [Fact]
    public void TryBeginRun_RejectsStaleGenerationAfterCancelAndRetry()
    {
        using TransferQueueItem item = new(
            TransferQueueTestFactory.CreateItems("Sample"),
            TransferQueueTestFactory.CreateDrive(),
            DestinationRoot,
            totalPrice: 0);

        long initialGeneration = item.RunGeneration;
        Assert.Equal(1L, initialGeneration);

        Assert.True(item.Cancel());
        Assert.True(item.TryResetForRetry(failedFilesOnly: false, out long retryGeneration));
        Assert.Equal(2L, retryGeneration);
        Assert.Equal(retryGeneration, item.RunGeneration);

        Assert.False(item.TryBeginRun(initialGeneration));
        Assert.Equal(TransferQueueItemStatus.Queued, item.Status);
        Assert.True(item.TryBeginRun(retryGeneration));
        Assert.Equal(TransferQueueItemStatus.InProgress, item.Status);
    }

    [Fact]
    public async Task CancelThenRetry_WithInterveningItem_SkipsStaleEntryAndRunsInRetryOrder()
    {
        ControllableTransferService transfer = new();
        using TransferQueueService service = TransferQueueTestFactory.CreateService(transfer);
        RemovableDrive drive = TransferQueueTestFactory.CreateDrive();

        TransferQueueItem first = service.Enqueue(TransferQueueTestFactory.CreateItems("First"), drive, DestinationRoot);
        ControllableTransferService.PendingTransfer firstPending = await transfer.WaitForTransferAsync();

        TransferQueueItem second = service.Enqueue(TransferQueueTestFactory.CreateItems("Second"), drive, DestinationRoot);
        TransferQueueItem third = service.Enqueue(TransferQueueTestFactory.CreateItems("Third"), drive, DestinationRoot);

        service.CancelItem(second);
        Assert.Equal(TransferQueueItemStatus.Cancelled, second.Status);

        service.RetryItem(second);
        Assert.Equal(TransferQueueItemStatus.Queued, second.Status);

        List<string> executionOrder = [];
        firstPending.Succeed();
        executionOrder.Add(firstPending.Request.Items[0].Game.Name);
        await WaitForStatusAsync(first, TransferQueueItemStatus.Completed);

        ControllableTransferService.PendingTransfer nextPending = await transfer.WaitForTransferAsync();
        executionOrder.Add(nextPending.Request.Items[0].Game.Name);
        nextPending.Succeed();
        await WaitForStatusAsync(third, TransferQueueItemStatus.Completed);

        ControllableTransferService.PendingTransfer retriedPending = await transfer.WaitForTransferAsync();
        executionOrder.Add(retriedPending.Request.Items[0].Game.Name);
        retriedPending.Succeed();
        await WaitForStatusAsync(second, TransferQueueItemStatus.Completed);

        TransferQueueItem sentinel = service.Enqueue(TransferQueueTestFactory.CreateItems("Sentinel"), drive, DestinationRoot);
        ControllableTransferService.PendingTransfer sentinelPending = await transfer.WaitForTransferAsync();
        Assert.Equal("Sentinel", sentinelPending.Request.Items[0].Game.Name);
        sentinelPending.Succeed();
        await WaitForStatusAsync(sentinel, TransferQueueItemStatus.Completed);
        Assert.Equal(["First", "Third", "Second"], executionOrder);
        Assert.Equal(4, transfer.CallCount);
    }

    [Fact]
    public async Task Retry_WhileInProgress_IsIgnored()
    {
        ControllableTransferService transfer = new();
        using TransferQueueService service = TransferQueueTestFactory.CreateService(transfer);

        TransferQueueItem item = service.Enqueue(TransferQueueTestFactory.CreateItems(), TransferQueueTestFactory.CreateDrive(), DestinationRoot);
        ControllableTransferService.PendingTransfer pending = await transfer.WaitForTransferAsync();

        service.CancelItem(item);
        service.RetryItem(item);

        Assert.Equal(TransferQueueItemStatus.InProgress, item.Status);
        Assert.False(item.TryResetForRetry());

        pending.Cancel();
        await WaitForStatusAsync(item, TransferQueueItemStatus.Cancelled);
        Assert.Equal(1, transfer.CallCount);
    }

    [Fact]
    public async Task UnexpectedException_FailsOnlyThatItemAndTheDriveQueueKeepsProcessing()
    {
        ControllableTransferService transfer = new();
        int calls = 0;
        transfer.ThrowFor = _ => Interlocked.Increment(ref calls) == 1 ? new NotSupportedException("boom") : null;
        using TransferQueueService service = TransferQueueTestFactory.CreateService(transfer);
        RemovableDrive drive = TransferQueueTestFactory.CreateDrive();

        TransferQueueItem broken = service.Enqueue(TransferQueueTestFactory.CreateItems("Broken"), drive, DestinationRoot);
        await WaitForStatusAsync(broken, TransferQueueItemStatus.Failed);

        TransferQueueItem healthy = service.Enqueue(TransferQueueTestFactory.CreateItems("Healthy"), drive, DestinationRoot);
        (await transfer.WaitForTransferAsync()).Succeed();

        await WaitForStatusAsync(healthy, TransferQueueItemStatus.Completed);
        Assert.Contains("boom", broken.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DriveRemoved_FailsItsRunningAndQueuedItemsButLeavesOtherDrivesAlone()
    {
        ControllableTransferService transfer = new();
        StrongReferenceMessenger messenger = new();
        List<EasyCopier.Shared.Messages.TransferBatchCompletedMessage> messages = [];
        messenger.Register<TransferQueueStateTests, EasyCopier.Shared.Messages.TransferBatchCompletedMessage>(this, (_, m) => messages.Add(m));
        using TransferQueueService service = TransferQueueTestFactory.CreateService(transfer, messenger);
        RemovableDrive driveE = TransferQueueTestFactory.CreateDrive("E:");
        RemovableDrive driveF = TransferQueueTestFactory.CreateDrive("F:");

        TransferQueueItem running = service.Enqueue(TransferQueueTestFactory.CreateItems("Running"), driveE, DestinationRoot);
        ControllableTransferService.PendingTransfer runningPending = await transfer.WaitForTransferAsync();
        TransferQueueItem waiting = service.Enqueue(TransferQueueTestFactory.CreateItems("Waiting"), driveE, DestinationRoot);
        TransferItem otherSourceItem = new(new EasyCopier.Features.Shell.Contracts.GameEntry("Other", @"C:\Games\Other", 1024, null, DateTime.UtcNow, false));
        TransferQueueItem other = service.Enqueue([otherSourceItem], driveF, DestinationRoot);
        ControllableTransferService.PendingTransfer otherPending = await transfer.WaitForTransferAsync();

        _ = messenger.Send(new EasyCopier.Shared.Messages.DriveConnectionChangedMessage("E:", false, 0, 0));

        Assert.True(runningPending.Token.IsCancellationRequested);
        Assert.Equal(TransferQueueItemStatus.Failed, waiting.Status);
        Assert.Contains("removed", waiting.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(TransferQueueItemStatus.InProgress, running.Status);
        Assert.False(otherPending.Token.IsCancellationRequested);

        runningPending.Cancel();
        await WaitForStatusAsync(running, TransferQueueItemStatus.Failed);
        Assert.Contains("removed", running.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.All(messages.SelectMany(m => m.ItemResults!), r => Assert.Equal("Failed", r.StatusText));

        otherPending.Succeed();
        await WaitForStatusAsync(other, TransferQueueItemStatus.Completed);
    }

    [Fact]
    public async Task CancelBeforeStart_PublishesCancelledHistoryAndRaisesItemCompleted()
    {
        ControllableTransferService transfer = new();
        CommunityToolkit.Mvvm.Messaging.StrongReferenceMessenger messenger = new();
        List<EasyCopier.Shared.Messages.TransferBatchCompletedMessage> messages = [];
        messenger.Register<TransferQueueStateTests, EasyCopier.Shared.Messages.TransferBatchCompletedMessage>(this, (_, m) => messages.Add(m));
        using TransferQueueService service = TransferQueueTestFactory.CreateService(transfer, messenger);
        RemovableDrive drive = TransferQueueTestFactory.CreateDrive();

        _ = service.Enqueue(TransferQueueTestFactory.CreateItems("Blocker"), drive, DestinationRoot);
        _ = await transfer.WaitForTransferAsync();

        int completedEvents = 0;
        service.ItemCompleted += (_, _) => completedEvents++;

        TransferQueueItem waiting = service.Enqueue(TransferQueueTestFactory.CreateItems("Waiting"), drive, DestinationRoot);
        service.CancelItem(waiting);

        Assert.Equal(1, completedEvents);
        EasyCopier.Shared.Messages.TransferBatchCompletedMessage message = Assert.Single(messages);
        Assert.Equal("Cancelled", Assert.Single(message.ItemResults!).StatusText);
        Assert.Equal(0, message.SuccessCount);
    }

    [Fact]
    public async Task FinishRun_AndPropertyChangedListeners_AreLockFreeAndSettleBeforeNextItemStarts()
    {
        ControllableTransferService transfer = new();
        using TransferQueueService service = TransferQueueTestFactory.CreateService(transfer);
        RemovableDrive drive = TransferQueueTestFactory.CreateDrive();

        TransferQueueItem first = service.Enqueue(TransferQueueTestFactory.CreateItems("First"), drive, DestinationRoot);
        TransferQueueItem second = service.Enqueue(TransferQueueTestFactory.CreateItems("Second"), drive, DestinationRoot);

        bool secondStartedBeforeFirstSettled = false;
        bool firstFinishedOnUi = false;

        first.PropertyChanged += (_, e) =>
        {
            // Re-entering item state/service queries inside PropertyChanged must never deadlock.
            _ = first.RunGeneration;
            _ = service.GetReservedBytes("E:");
            if (e.PropertyName == nameof(TransferQueueItem.Status) && first.Status == TransferQueueItemStatus.Completed)
            {
                firstFinishedOnUi = true;
            }
        };

        second.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TransferQueueItem.Status)
                && second.Status == TransferQueueItemStatus.InProgress
                && !firstFinishedOnUi)
            {
                secondStartedBeforeFirstSettled = true;
            }
        };

        ControllableTransferService.PendingTransfer firstPending = await transfer.WaitForTransferAsync();
        firstPending.Succeed();

        ControllableTransferService.PendingTransfer secondPending = await transfer.WaitForTransferAsync();
        secondPending.Succeed();

        await WaitForStatusAsync(first, TransferQueueItemStatus.Completed);
        await WaitForStatusAsync(second, TransferQueueItemStatus.Completed);

        Assert.True(firstFinishedOnUi);
        Assert.False(secondStartedBeforeFirstSettled);
    }

    [Fact]
    public async Task SameSourceVolumeTransfersToDifferentDrives_RespectSourceConcurrencyCap()
    {
        ControllableTransferService transfer = new();
        using TransferQueueService service = TransferQueueTestFactory.CreateService(transfer);

        EasyCopier.Features.Shell.Contracts.GameEntry g1 = new("G1", @"D:\Games\G1", 1024, null, DateTime.UtcNow, false);
        EasyCopier.Features.Shell.Contracts.GameEntry g2 = new("G2", @"D:\Games\G2", 1024, null, DateTime.UtcNow, false);

        TransferQueueItem driveE = service.Enqueue([new TransferItem(g1)], TransferQueueTestFactory.CreateDrive("E:"), @"E:\");
        TransferQueueItem driveF = service.Enqueue([new TransferItem(g2)], TransferQueueTestFactory.CreateDrive("F:"), @"F:\");

        ControllableTransferService.PendingTransfer firstPending = await transfer.WaitForTransferAsync();
        await Task.Delay(50);

        // Second drive pulls from the same D:\ source volume, so whichever didn't win the source gate stays Queued until the first finishes.
        TransferQueueItem waitingItem = string.Equals(firstPending.Request.TargetDrive.DriveLetter, "E:", StringComparison.OrdinalIgnoreCase)
            ? driveF
            : driveE;
        Assert.Equal(TransferQueueItemStatus.Queued, waitingItem.Status);
        Assert.Equal(1, transfer.CallCount);

        firstPending.Succeed();

        ControllableTransferService.PendingTransfer secondPending = await transfer.WaitForTransferAsync();
        secondPending.Succeed();

        await WaitForStatusAsync(driveE, TransferQueueItemStatus.Completed);
        await WaitForStatusAsync(driveF, TransferQueueItemStatus.Completed);
    }
}
