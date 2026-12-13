using EasyCopier.Features.TransferQueue;
using EasyCopier.Features.TransferQueue.Models;
using Xunit;

namespace EasyCopier.Tests.Features.TransferQueue;

public sealed class FileOperationProgressSinkTests
{
    private const uint CopyEngineUserCancelled = 0x80270000;

    [Fact]
    public void ProgressCallbacks_ReportMetricsAndSupportCancellation()
    {
        List<TransferProgress> reports = [];
        IProgress<TransferProgress> progress = new Progress<TransferProgress>();
        _ = progress;

        SynchronousProgress syncProgress = new(reports.Add);
        using CancellationTokenSource cts = new();
        FileOperationProgressSink sink = new(syncProgress, 1_000_000L, cts.Token);

        Assert.Equal(0u, sink.StartOperations());
        Assert.Equal(0u, sink.PreCopyItem(0, null!, null!, "file.bin"));
        Assert.Equal(0u, sink.UpdateProgress(100, 50));

        TransferProgress midpoint = Assert.Single(reports);
        Assert.Equal(50.0, midpoint.Percentage, precision: 2);

        Assert.Equal(0u, sink.PostCopyItem(0, null!, null!, "file.bin", 0, null!));
        Assert.Equal(0u, sink.PreRenameItem(0, null!, "new"));
        Assert.Equal(0u, sink.PostRenameItem(0, null!, "new", 0, null!));
        Assert.Equal(0u, sink.PreMoveItem(0, null!, null!, "moved"));
        Assert.Equal(0u, sink.PostMoveItem(0, null!, null!, "moved", 0, null!));
        Assert.Equal(0u, sink.PreDeleteItem(0, null!));
        Assert.Equal(0u, sink.PostDeleteItem(0, null!, 0, null!));
        Assert.Equal(0u, sink.PreNewItem(0, null!, "item"));
        Assert.Equal(0u, sink.PostNewItem(0, null!, "item", null!, 0, null!));
        Assert.Equal(0u, sink.ResetTimer());
        Assert.Equal(0u, sink.PauseTimer());
        Assert.Equal(0u, sink.ResumeTimer());

        cts.Cancel();
        Assert.Equal(CopyEngineUserCancelled, sink.PreCopyItem(0, null!, null!, "next.bin"));
        Assert.Equal(CopyEngineUserCancelled, sink.UpdateProgress(100, 75));
        Assert.Equal(0u, sink.FinishOperations(CopyEngineUserCancelled));
        Assert.Single(reports);
    }

    private sealed class SynchronousProgress(Action<TransferProgress> callback) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => callback(value);
    }
}

