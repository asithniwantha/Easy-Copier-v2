using System.Collections.Concurrent;
using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.TransferQueue;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Platform;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EasyCopier.Tests.Features.TransferQueue;

/// <summary>
/// A controllable <see cref="IFileTransferService"/> whose transfers stay pending until a test completes them.
/// </summary>
internal sealed class ControllableTransferService : IFileTransferService
{
    private readonly ConcurrentQueue<PendingTransfer> _pending = new();
    private int _callCount;

    public int CallCount => Volatile.Read(ref _callCount);

    public Func<TransferRequest, Exception?>? ThrowFor { get; set; }

    public Task<(long Size, int Count)> GetFolderStatsAsync(string path) => Task.FromResult((0L, 0));

    public Task<TransferOutcome> TransferGamesAsync(
        TransferRequest request,
        IProgress<TransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        _ = Interlocked.Increment(ref _callCount);

        Exception? toThrow = ThrowFor?.Invoke(request);
        if (toThrow is not null)
        {
            throw toThrow;
        }

        PendingTransfer pending = new(request, cancellationToken);
        _pending.Enqueue(pending);
        return pending.Completion.Task;
    }

    public async Task<PendingTransfer> WaitForTransferAsync()
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (_pending.TryDequeue(out PendingTransfer? pending))
            {
                return pending;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("No transfer was started within 5 seconds.");
    }

    internal sealed class PendingTransfer(TransferRequest request, CancellationToken token)
    {
        public TransferRequest Request { get; } = request;

        public CancellationToken Token { get; } = token;

        public TaskCompletionSource<TransferOutcome> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Succeed() => Completion.TrySetResult(
            new TransferOutcome(true, "Copied", Request.Items.Count, Request.Items.Sum(i => i.Game.TotalBytes), DateTime.Now));

        public void Fail(string message) => Completion.TrySetResult(
            new TransferOutcome(false, message, 0, 0, DateTime.Now));

        public void Cancel() => Completion.TrySetResult(
            new TransferOutcome(false, "Cancelled", 0, 0, DateTime.Now, WasCancelled: true));
    }
}

internal static class TransferQueueTestFactory
{
    public static IDispatcherService CreateSyncDispatcher()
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

    public static TransferQueueService CreateService(
        IFileTransferService transferService,
        IMessenger? messenger = null,
        IBatchNotificationService? notifications = null)
    {
        Mock<ISettingsService> settings = new();
        settings.Setup(s => s.LoadSettingsSync()).Returns(new AppSettings { PriceTier1 = 100 });

        return new TransferQueueService(
            transferService,
            NullLogger<TransferQueueService>.Instance,
            CreateSyncDispatcher(),
            settings.Object,
            notifications ?? new Mock<IBatchNotificationService>().Object,
            messenger ?? new StrongReferenceMessenger());
    }

    public static RemovableDrive CreateDrive(string letter = "E:")
        => new(letter, "USB", "exFAT", 10_000_000_000L, 5_000_000_000L, 10.0);

    public static IReadOnlyList<TransferItem> CreateItems(string name = "Game A", long bytes = 2048)
        => [new TransferItem(new EasyCopier.Features.Shell.Contracts.GameEntry(name, $@"D:\Games\{name}", bytes, null, DateTime.UtcNow, false))];
}
