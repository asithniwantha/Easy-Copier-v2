using EasyCopier.Features.TransferQueue.Models;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Outcome returned by <see cref="IManagedCopyEngine"/> including exact per-file failure relative paths.
/// </summary>
public sealed record ManagedCopyResult(
    bool Succeeded,
    bool Cancelled,
    long BytesCopied,
    IReadOnlyList<string> FailedRelativePaths,
    string? ErrorMessage = null);

/// <summary>
/// High-throughput managed file/directory copy engine supporting 4 MB pooled buffers,
/// extended-length paths, cancellation, and per-file failure isolation.
/// </summary>
public interface IManagedCopyEngine
{
    /// <summary>
    /// Copies <paramref name="sourcePath"/> to <paramref name="destPath"/>.
    /// </summary>
    ManagedCopyResult Copy(
        string sourcePath,
        string destPath,
        SourceTreeSnapshot? sourceTree,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken);
}

