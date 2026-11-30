using EasyCopier.Features.TransferQueue;
using EasyCopier.Features.TransferQueue.Models;
using Xunit;

namespace EasyCopier.Tests.Features.TransferQueue;

public sealed class TransferQueueStateTests
{
    private static async Task WaitForStatusAsync(TransferQueueItem item, TransferQueueItemStatus expected)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (item.Status == expected)
            {
                return;
            }

            await Task.Delay(10);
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
}
