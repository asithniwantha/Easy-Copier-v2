using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Features.TransferQueue;
using EasyCopier.Features.TransferQueue.Models;
using Xunit;

namespace EasyCopier.Tests.Features.TransferQueue;

public sealed class BatchProgressTests
{
    private static TransferItem MakeItem(string name, long bytes, CopyAction action = CopyAction.Default) =>
        new(new GameEntry(name, @"C:\Games\" + name, bytes, null, DateTime.UtcNow, false), action);

    [Fact]
    public void BatchProgressTracker_MultiItemBatch_ReportsAggregatePercentageAndBatchEta()
    {
        List<TransferProgress> reported = [];
        CallbackProgress<TransferProgress> outer = new(reported.Add);
        TimeSpan elapsed = TimeSpan.Zero;

        TransferItem game1 = MakeItem("Game1", 400_000_000);
        TransferItem game2 = MakeItem("Game2", 600_000_000);
        TransferItem skipped = MakeItem("Skipped", 900_000_000, CopyAction.Skip);

        BatchProgressTracker tracker = new(outer, [game1, game2, skipped], () => elapsed);

        // 50% of Game1 = 200 MB of 1000 MB active batch = 20% batch progress; at 10s (20 MB/s), remaining 800 MB => 40s ETA.
        IProgress<TransferProgress> item1Progress = tracker.CreateItemProgress(game1)!;
        elapsed = TimeSpan.FromSeconds(10);
        item1Progress.Report(new TransferProgress(50.0, "20 MB/s", "00:00:10", 20_000_000));

        Assert.Equal(20.0, reported[^1].Percentage, precision: 2);
        Assert.Equal("00:00:40", reported[^1].RemainingTimeText);

        // Verification of Game1 must hold batch progress around 40% (never 100% mid-batch).
        item1Progress.Report(new TransferProgress(100.0, "Verifying...", "100%"));
        Assert.Equal(40.0, reported[^1].Percentage, precision: 2);
        Assert.Equal("Verifying...", reported[^1].SpeedText);

        tracker.CompleteItem(game1);

        // 50% of Game2 = 400 + 300 = 700 MB of 1000 MB = 70% batch progress; at 35s (20 MB/s avg), remaining 300 MB => 15s ETA.
        IProgress<TransferProgress> item2Progress = tracker.CreateItemProgress(game2)!;
        elapsed = TimeSpan.FromSeconds(35);
        item2Progress.Report(new TransferProgress(50.0, "20 MB/s", "00:00:15", 20_000_000));

        Assert.Equal(70.0, reported[^1].Percentage, precision: 2);
        Assert.Equal("00:00:15", reported[^1].RemainingTimeText);
        Assert.Null(tracker.CreateItemProgress(skipped));
    }

    [Fact]
    public void BatchProgressTracker_FormatDuration_DoesNotWrapPast24Hours()
    {
        TimeSpan overOneDay = TimeSpan.FromHours(25) + TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(9);
        string formatted = BatchProgressTracker.FormatDuration(overOneDay);

        Assert.Equal("1d 01:05:09", formatted);
        Assert.Equal("23:59:59", BatchProgressTracker.FormatDuration(new TimeSpan(23, 59, 59)));
        Assert.Equal("00:00:00", BatchProgressTracker.FormatDuration(TimeSpan.Zero));
    }

    [Fact]
    public void BatchProgressTracker_FormatRemainingSeconds_HandlesHugeOrInvalidValuesWithoutOverflow()
    {
        Assert.Equal("Calculating...", BatchProgressTracker.FormatRemainingSeconds(double.NaN));
        Assert.Equal("Calculating...", BatchProgressTracker.FormatRemainingSeconds(-5));
        Assert.Equal("> 999d", BatchProgressTracker.FormatRemainingSeconds(TimeSpan.FromDays(2000).TotalSeconds));
        Assert.Equal("2d 02:00:00", BatchProgressTracker.FormatRemainingSeconds(TimeSpan.FromHours(50).TotalSeconds));
    }

    [Fact]
    public void TransferOperationProgressState_FinishOperations_DoesNotForce100Percent()
    {
        List<TransferProgress> reports = [];
        TransferOperationProgressState sink = new(new CallbackProgress<TransferProgress>(reports.Add), 1_000_000);

        Assert.Equal(0u, sink.StartOperations());
        Assert.Equal(0u, sink.UpdateProgress(100, 50));
        int countAfterCopy = reports.Count;
        Assert.Equal(50.0, reports[^1].Percentage, precision: 2);

        Assert.Equal(0u, sink.FinishOperations());
        Assert.False(sink.IsRunning);
        Assert.Equal(countAfterCopy, reports.Count);
        Assert.DoesNotContain(reports, r => r.Percentage >= 100.0 || string.Equals(r.RemainingTimeText, "Completed", StringComparison.Ordinal));
    }

    [Fact]
    public void TransferQueueItem_ApplyProgress_EnforcesActiveStateAndMonotonicPercentage()
    {
        using TransferQueueItem item = new(
            TransferQueueTestFactory.CreateItems(bytes: 1000),
            TransferQueueTestFactory.CreateDrive(),
            @"E:\Games",
            totalPrice: 0);

        // Ignored while still Queued.
        item.ApplyProgress(new TransferProgress(50.0, "10 MB/s", "00:00:50", 10_000_000));
        Assert.Equal(0.0, item.ProgressPercentage);

        Assert.True(item.TryBeginRun());

        item.ApplyProgress(new TransferProgress(45.0, "15 MB/s", "00:00:30", 15_000_000));
        Assert.Equal(45.0, item.ProgressPercentage);
        Assert.Equal("15 MB/s", item.SpeedText);
        Assert.Equal("00:00:30", item.RemainingTimeText);

        // Out-of-order lower progress update must not move bar backward.
        item.ApplyProgress(new TransferProgress(30.0, "12 MB/s", "00:00:35", 12_000_000));
        Assert.Equal(45.0, item.ProgressPercentage);

        item.FinishRun(TransferQueueItemStatus.Completed, "Done");
        Assert.Equal(100.0, item.ProgressPercentage);
        Assert.Equal(string.Empty, item.RemainingTimeText);

        // Late queued dispatcher progress after completion must not clobber Completed state.
        item.ApplyProgress(new TransferProgress(80.0, "12 MB/s", "00:00:10", 12_000_000));
        Assert.Equal(100.0, item.ProgressPercentage);
        Assert.Equal(string.Empty, item.RemainingTimeText);
    }
}
