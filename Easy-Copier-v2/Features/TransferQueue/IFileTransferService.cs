using EasyCopier.Features.TransferQueue.Models;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Defines operations for executing file transfer requests.
/// </summary>
public interface IFileTransferService
{
    /// <summary>
    /// Asynchronously transfers items according to the provided transfer request configuration.
    /// </summary>
    Task<TransferOutcome> TransferGamesAsync(
        TransferRequest request,
        IProgress<TransferProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
