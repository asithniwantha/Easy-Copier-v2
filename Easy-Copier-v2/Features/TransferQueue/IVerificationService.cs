using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Configuration;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Defines operations for verifying the integrity of transferred files and directories against their source.
/// </summary>
public interface IVerificationService
{
    /// <summary>
    /// Asynchronously validates the contents of a destination file or directory against its source.
    /// </summary>
    Task<VerificationResult> VerifyCopyAsync(
        string sourcePath,
        string destinationPath,
        CopyVerificationMode mode,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Asynchronously validates only the listed files (paths relative to the roots) of a destination against its source.
    /// Used when a copy touched just part of the destination, such as a merge that skipped pre-existing files.
    /// </summary>
    Task<VerificationResult> VerifyFilesAsync(
        string sourceRoot,
        string destinationRoot,
        IReadOnlyCollection<string> relativePaths,
        CopyVerificationMode mode,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Asynchronously validates pre-enumerated source file entries (relative paths and known sizes)
    /// against <paramref name="destinationRoot"/> without re-enumerating the source directory.
    /// </summary>
    Task<VerificationResult> VerifyFilesAsync(
        string sourceRoot,
        string destinationRoot,
        IReadOnlyCollection<SourceFileEntry> files,
        CopyVerificationMode mode,
        bool checkExtraDestinationFiles = false,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default);
}

