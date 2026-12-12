using EasyCopier.Shared.Platform;
using Xunit;

namespace EasyCopier.Tests.Shared.Platform;

public sealed class DialogGateTests
{
    [Fact]
    public async Task ExecuteAsync_SerializesConcurrentCallsAndReleasesOnException()
    {
        using DialogGate gate = new();
        int active = 0;
        int maxConcurrent = 0;
        List<int> order = [];
        TaskCompletionSource firstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> first = gate.ExecuteAsync(async () =>
        {
            int now = Interlocked.Increment(ref active);
            maxConcurrent = Math.Max(maxConcurrent, now);
            order.Add(1);
            firstEntered.SetResult();
            await releaseFirst.Task;
            _ = Interlocked.Decrement(ref active);
            return 1;
        });

        await firstEntered.Task;

        Task second = gate.ExecuteAsync(() =>
        {
            int now = Interlocked.Increment(ref active);
            maxConcurrent = Math.Max(maxConcurrent, now);
            order.Add(2);
            _ = Interlocked.Decrement(ref active);
            throw new InvalidOperationException("dialog boom");
        });

        Task<int> third = gate.ExecuteAsync(() =>
        {
            int now = Interlocked.Increment(ref active);
            maxConcurrent = Math.Max(maxConcurrent, now);
            order.Add(3);
            _ = Interlocked.Decrement(ref active);
            return Task.FromResult(3);
        });

        releaseFirst.SetResult();

        Assert.Equal(1, await first);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => second);
        Assert.Equal(3, await third);
        Assert.Equal(1, maxConcurrent);
        Assert.Equal([1, 2, 3], order);
    }
}

