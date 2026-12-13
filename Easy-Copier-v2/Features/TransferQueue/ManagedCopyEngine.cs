using System.Buffers;
using System.Diagnostics;
using System.Security;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.UI.Helpers;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Managed <see cref="FileStream"/> copy engine using 4 MB pooled buffers, <see cref="FileOptions.SequentialScan"/>,
/// extended-length paths, instant cancellation, and per-file failure isolation for targeted retries.
/// </summary>
public sealed class ManagedCopyEngine : IManagedCopyEngine
{
    internal const int CopyBufferSize = 4 * 1024 * 1024;
    private const int LegacyMaxPathLength = 260;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(150);

    private readonly ILogger<ManagedCopyEngine> _logger;
    private readonly Func<string, string, CancellationToken, bool>? _fileCopyOverride;

    /// <summary>
    /// Initializes a new instance of the <see cref="ManagedCopyEngine"/> class.
    /// </summary>
    public ManagedCopyEngine(ILogger<ManagedCopyEngine> logger)
        : this(logger, null)
    {
    }

    internal ManagedCopyEngine(
        ILogger<ManagedCopyEngine> logger,
        Func<string, string, CancellationToken, bool>? fileCopyOverride)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _fileCopyOverride = fileCopyOverride;
    }

    /// <inheritdoc />
    public ManagedCopyResult Copy(
        string sourcePath,
        string destPath,
        SourceTreeSnapshot? sourceTree,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destPath);

        if (cancellationToken.IsCancellationRequested)
        {
            return new ManagedCopyResult(false, Cancelled: true, 0, Array.Empty<string>());
        }

        string extendedSource = ToExtendedPath(sourcePath);
        string extendedDest = ToExtendedPath(destPath);

        if (File.Exists(extendedSource))
        {
            return CopySingleFile(sourcePath, destPath, extendedSource, extendedDest, progress, cancellationToken);
        }

        if (!Directory.Exists(extendedSource))
        {
            return new ManagedCopyResult(false, Cancelled: false, 0, Array.Empty<string>(), $"Source path does not exist: {sourcePath}");
        }

        SourceTreeSnapshot effectiveTree = sourceTree ?? TransferBatchProcessor.EnumerateSourceTree(sourcePath);
        return CopyDirectoryTree(sourcePath, destPath, extendedDest, effectiveTree, progress, cancellationToken);
    }

    internal static string ToExtendedPath(string path)
    {
        if (!OperatingSystem.IsWindows()
            || path.Length < LegacyMaxPathLength
            || path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path;
        }

        string full = Path.GetFullPath(path);
        return full.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + full[2..]
            : @"\\?\" + full;
    }

    private ManagedCopyResult CopySingleFile(
        string sourcePath,
        string destPath,
        string extendedSource,
        string extendedDest,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        string fileName = Path.GetFileName(sourcePath);
        long doneBytes = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);

        try
        {
            string? parent = Path.GetDirectoryName(extendedDest);
            if (!string.IsNullOrEmpty(parent))
            {
                _ = Directory.CreateDirectory(parent);
            }

            if (_fileCopyOverride is not null)
            {
                bool ok = _fileCopyOverride(sourcePath, destPath, cancellationToken);
                if (!ok)
                {
                    TryDeleteFileQuietly(extendedDest);
                    return cancellationToken.IsCancellationRequested
                        ? new ManagedCopyResult(false, Cancelled: true, 0, Array.Empty<string>())
                        : new ManagedCopyResult(false, Cancelled: false, 0, (string[])[fileName], $"Failed to copy file: {fileName}");
                }

                long len = new FileInfo(extendedSource).Length;
                progress?.Report(new TransferProgress(100.0, string.Empty, "0s"));
                return new ManagedCopyResult(true, Cancelled: false, len, Array.Empty<string>());
            }

            long totalBytes = Math.Max(0, new FileInfo(extendedSource).Length);
            Stopwatch sw = Stopwatch.StartNew();
            SlidingWindowSpeedCalculator speed = new();
            TimeSpan lastReport = -ProgressInterval;

            CopyStreamFile(extendedSource, extendedDest, buffer, totalBytes, ref doneBytes, sw, ref lastReport, speed, progress, cancellationToken);
            if (progress is not null && totalBytes > 0)
            {
                progress.Report(BatchProgressTracker.ComputeProgressMetrics(doneBytes, totalBytes, sw.Elapsed, speed));
            }

            return new ManagedCopyResult(true, Cancelled: false, doneBytes, Array.Empty<string>());
        }
        catch (OperationCanceledException)
        {
            TryDeleteFileQuietly(extendedDest);
            return new ManagedCopyResult(false, Cancelled: true, doneBytes, Array.Empty<string>());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            _logger.LogWarning(ex, "Managed single-file copy failed for {Source} -> {Dest}", sourcePath, destPath);
            TryDeleteFileQuietly(extendedDest);
            return new ManagedCopyResult(false, Cancelled: false, doneBytes, (string[])[fileName], ex.Message);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private ManagedCopyResult CopyDirectoryTree(
        string sourceRoot,
        string destRoot,
        string extendedDestRoot,
        SourceTreeSnapshot sourceTree,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            _ = Directory.CreateDirectory(extendedDestRoot);
            foreach (string relativeDir in sourceTree.Directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _ = Directory.CreateDirectory(ToExtendedPath(Path.Combine(destRoot, relativeDir)));
            }
        }
        catch (OperationCanceledException)
        {
            return new ManagedCopyResult(false, Cancelled: true, 0, Array.Empty<string>());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            _logger.LogError(ex, "Failed preparing destination directory structure at {Dest}", destRoot);
            return new ManagedCopyResult(false, Cancelled: false, 0, Array.Empty<string>(), ex.Message);
        }

        long totalBytes = sourceTree.Files.Sum(f => f.Length);
        long doneBytes = 0;
        Stopwatch sw = Stopwatch.StartNew();
        SlidingWindowSpeedCalculator speed = new();
        TimeSpan lastReport = -ProgressInterval;
        List<string> failedRelativePaths = [];
        string? lastError = null;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);

        try
        {
            foreach (SourceFileEntry fileEntry in sourceTree.Files)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return new ManagedCopyResult(false, Cancelled: true, doneBytes, failedRelativePaths);
                }

                string srcFile = ToExtendedPath(Path.Combine(sourceRoot, fileEntry.RelativePath));
                string dstFile = ToExtendedPath(Path.Combine(destRoot, fileEntry.RelativePath));

                try
                {
                    string? parent = Path.GetDirectoryName(dstFile);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        _ = Directory.CreateDirectory(parent);
                    }

                    if (_fileCopyOverride is not null)
                    {
                        if (!_fileCopyOverride(Path.Combine(sourceRoot, fileEntry.RelativePath), Path.Combine(destRoot, fileEntry.RelativePath), cancellationToken))
                        {
                            if (cancellationToken.IsCancellationRequested)
                            {
                                TryDeleteFileQuietly(dstFile);
                                return new ManagedCopyResult(false, Cancelled: true, doneBytes, failedRelativePaths);
                            }

                            TryDeleteFileQuietly(dstFile);
                            failedRelativePaths.Add(fileEntry.RelativePath);
                            lastError ??= $"Failed to copy {fileEntry.RelativePath}";
                            continue;
                        }

                        doneBytes += fileEntry.Length;
                        if (progress is not null && totalBytes > 0 && sw.Elapsed - lastReport >= ProgressInterval)
                        {
                            lastReport = sw.Elapsed;
                            progress.Report(BatchProgressTracker.ComputeProgressMetrics(doneBytes, totalBytes, sw.Elapsed, speed));
                        }

                        continue;
                    }

                    CopyStreamFile(srcFile, dstFile, buffer, totalBytes, ref doneBytes, sw, ref lastReport, speed, progress, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    TryDeleteFileQuietly(dstFile);
                    return new ManagedCopyResult(false, Cancelled: true, doneBytes, failedRelativePaths);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
                {
                    _logger.LogWarning(ex, "Managed copy failed for file {RelativePath} in {Source}", fileEntry.RelativePath, sourceRoot);
                    TryDeleteFileQuietly(dstFile);
                    failedRelativePaths.Add(fileEntry.RelativePath);
                    lastError ??= ex.Message;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (progress is not null && totalBytes > 0)
        {
            progress.Report(BatchProgressTracker.ComputeProgressMetrics(doneBytes, totalBytes, sw.Elapsed, speed));
        }

        if (failedRelativePaths.Count > 0)
        {
            string summary = $"Failed to copy {failedRelativePaths.Count} file(s): {string.Join(", ", failedRelativePaths.Take(3))}";
            return new ManagedCopyResult(false, Cancelled: false, doneBytes, failedRelativePaths, lastError is null ? summary : $"{summary} ({lastError})");
        }

        return new ManagedCopyResult(true, Cancelled: false, doneBytes, Array.Empty<string>());
    }

    private static void CopyStreamFile(
        string extendedSource,
        string extendedDest,
        byte[] buffer,
        long totalBytes,
        ref long doneBytes,
        Stopwatch sw,
        ref TimeSpan lastReport,
        SlidingWindowSpeedCalculator speed,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        using FileStream input = new(
            extendedSource,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            CopyBufferSize,
            FileOptions.SequentialScan);
        using FileStream output = new(
            extendedDest,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            CopyBufferSize,
            FileOptions.SequentialScan);

        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            output.Write(buffer, 0, read);
            doneBytes += read;

            if (progress is not null && totalBytes > 0 && sw.Elapsed - lastReport >= ProgressInterval)
            {
                lastReport = sw.Elapsed;
                progress.Report(BatchProgressTracker.ComputeProgressMetrics(doneBytes, totalBytes, sw.Elapsed, speed));
            }
        }

        try
        {
            File.SetLastWriteTimeUtc(extendedDest, File.GetLastWriteTimeUtc(extendedSource));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Timestamp preservation is best-effort on restricted filesystems.
        }
    }

    private void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            _logger.LogDebug(ex, "Could not delete partial destination file {Path}", path);
        }
    }
}

