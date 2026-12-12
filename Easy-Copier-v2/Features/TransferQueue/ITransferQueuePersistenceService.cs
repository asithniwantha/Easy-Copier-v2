using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Configuration;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Represents an unfinished transfer batch restored from persistent SQLite storage on startup.
/// </summary>
public sealed record PersistedTransferQueueBatch(
    string QueueItemId,
    IReadOnlyList<TransferItem> Items,
    RemovableDrive TargetDrive,
    string DestinationPath,
    DateTime EnqueuedAtUtc,
    CopyVerificationMode? VerificationModeOverride = null);

/// <summary>
/// Persists pending transfer queue items in SQLite so interrupted queues can be resumed on startup.
/// </summary>
public interface ITransferQueuePersistenceService
{
    /// <summary>Ensures the SQLite schema for pending transfer batches exists.</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>Persists or updates a pending transfer queue batch.</summary>
    Task SavePendingItemAsync(TransferQueueItem item, CancellationToken cancellationToken = default);

    /// <summary>Removes a completed, failed, or cancelled transfer batch from pending storage.</summary>
    Task RemovePendingItemAsync(string queueItemId, CancellationToken cancellationToken = default);

    /// <summary>Loads all unfinished transfer batches ordered by enqueue time.</summary>
    Task<IReadOnlyList<PersistedTransferQueueBatch>> LoadPendingItemsAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes all pending transfer batches from storage.</summary>
    Task ClearAllAsync(CancellationToken cancellationToken = default);
}

