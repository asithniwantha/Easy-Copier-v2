using EasyCopier.Features.TransferQueue.Models;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Low-level copy and delete primitives backed by the Windows Shell. Implementations must be called from an STA thread.
/// Keeping this seam small lets the batch logic around it run headlessly in tests.
/// </summary>
public interface IShellCopyEngine
{
    /// <summary>
    /// Copies <paramref name="sourcePath"/> into <paramref name="destFolder"/> under <paramref name="destName"/>.
    /// Returns <see langword="false"/> when the copy failed or was cancelled.
    /// </summary>
    bool TryCopy(
        string sourcePath,
        string destFolder,
        string destName,
        IProgress<TransferProgress>? progress,
        long totalBytes,
        CancellationToken cancellationToken);

    /// <summary>
    /// Deletes a file or folder. Returns <see langword="true"/> only when the item no longer exists afterwards.
    /// </summary>
    bool TryDelete(string path);
}
