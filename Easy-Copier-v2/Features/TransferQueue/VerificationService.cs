using System.Buffers;
using System.Diagnostics;
using System.IO.Hashing;
using System.Security;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Service providing file and folder integrity verification through file presence, size/count checks, and parallel chunked comparison.
/// </summary>
public sealed class VerificationService : IVerificationService
{
    private const int ChunkBufferSize = 1024 * 1024;
    private static readonly TimeSpan DefaultProgressReportInterval = TimeSpan.FromMilliseconds(150);
    private readonly ILogger<VerificationService> _logger;
    private readonly TimeSpan _progressReportInterval;
    private readonly ISourceChecksumCacheService? _sourceChecksumCache;
    private int _sourceFileReadsPerformed;

    internal int SourceFileReadsPerformed => Volatile.Read(ref _sourceFileReadsPerformed);

    /// <summary>
    /// Initializes a new instance of the <see cref="VerificationService"/> class.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public VerificationService(
        ILogger<VerificationService> logger,
        ISourceChecksumCacheService? sourceChecksumCache = null)
        : this(logger, DefaultProgressReportInterval, sourceChecksumCache)
    {
    }

    internal VerificationService(
        ILogger<VerificationService> logger,
        TimeSpan progressReportInterval,
        ISourceChecksumCacheService? sourceChecksumCache = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _progressReportInterval = progressReportInterval < TimeSpan.Zero ? TimeSpan.Zero : progressReportInterval;
        _sourceChecksumCache = sourceChecksumCache;
    }

    /// <inheritdoc />
    public async Task<VerificationResult> VerifyCopyAsync(
        string sourcePath,
        string destinationPath,
        CopyVerificationMode mode,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (mode == CopyVerificationMode.None)
        {
            return new VerificationResult(true);
        }

        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(destinationPath))
        {
            return new VerificationResult(false, "Source or destination path is empty.");
        }

        try
        {
            bool isSourceFile = File.Exists(sourcePath);
            bool isSourceDir = Directory.Exists(sourcePath);

            if (!isSourceFile && !isSourceDir)
            {
                return new VerificationResult(false, $"Source path does not exist: {sourcePath}");
            }

            return isSourceFile
                ? await VerifySingleFileAsync(sourcePath, destinationPath, mode, progress, cancellationToken)
                : await VerifyDirectoryAsync(sourcePath, destinationPath, mode, progress, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Verification cancelled by user for {Dest}", destinationPath);
            return new VerificationResult(false, "Verification was cancelled by user.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            _logger.LogError(ex, "Unexpected error during verification between {Source} and {Dest}", sourcePath, destinationPath);
            return new VerificationResult(false, $"Verification error: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public async Task<VerificationResult> VerifyFilesAsync(
        string sourceRoot,
        string destinationRoot,
        IReadOnlyCollection<string> relativePaths,
        CopyVerificationMode mode,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relativePaths);

        if (mode == CopyVerificationMode.None || relativePaths.Count == 0)
        {
            return new VerificationResult(true);
        }

        try
        {
            List<(string SrcPath, string DstPath, string RelPath, long Size)> workList = await Task.Run(() =>
            {
                List<(string SrcPath, string DstPath, string RelPath, long Size)> items = new(relativePaths.Count);
                foreach (string relPath in relativePaths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string srcFile = Path.Combine(sourceRoot, relPath);
                    items.Add((srcFile, Path.Combine(destinationRoot, relPath), relPath, new FileInfo(srcFile).Length));
                }

                return items;
            }, cancellationToken);

            return await VerifyWorkListAsync(workList, destinationRoot, mode, checkExtraDestinationFiles: false, progress, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Verification cancelled by user for {Dest}", destinationRoot);
            return new VerificationResult(false, "Verification was cancelled by user.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            _logger.LogError(ex, "Unexpected error during verification between {Source} and {Dest}", sourceRoot, destinationRoot);
            return new VerificationResult(false, $"Verification error: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public async Task<VerificationResult> VerifyFilesAsync(
        string sourceRoot,
        string destinationRoot,
        IReadOnlyCollection<SourceFileEntry> files,
        CopyVerificationMode mode,
        bool checkExtraDestinationFiles = false,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);

        if (mode == CopyVerificationMode.None)
        {
            return new VerificationResult(true);
        }

        try
        {
            if (!Directory.Exists(destinationRoot))
            {
                return new VerificationResult(false, $"Destination directory does not exist: {destinationRoot}");
            }

            if (files.Count == 0 && !checkExtraDestinationFiles)
            {
                progress?.Report(100.0);
                return new VerificationResult(true);
            }

            List<(string SrcPath, string DstPath, string RelPath, long Size)> workList = new(files.Count);
            foreach (SourceFileEntry entry in files)
            {
                workList.Add((
                    Path.Combine(sourceRoot, entry.RelativePath),
                    Path.Combine(destinationRoot, entry.RelativePath),
                    entry.RelativePath,
                    entry.Length));
            }

            return await VerifyWorkListAsync(workList, destinationRoot, mode, checkExtraDestinationFiles, progress, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Verification cancelled by user for {Dest}", destinationRoot);
            return new VerificationResult(false, "Verification was cancelled by user.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            _logger.LogError(ex, "Unexpected error during verification between {Source} and {Dest}", sourceRoot, destinationRoot);
            return new VerificationResult(false, $"Verification error: {ex.Message}");
        }
    }

    private async Task<VerificationResult> VerifySingleFileAsync(
        string sourceFile,
        string destinationFile,
        CopyVerificationMode mode,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(destinationFile))
        {
            string missingName = Path.GetFileName(destinationFile);
            return new VerificationResult(false, $"Destination file does not exist: {destinationFile}", (string[])[missingName], (string[])[missingName]);
        }

        FileInfo srcInfo = new(sourceFile);
        FileInfo dstInfo = new(destinationFile);

        if (srcInfo.Length != dstInfo.Length)
        {
            string msg = $"File size mismatch: source ({srcInfo.Length:N0} bytes) != destination ({dstInfo.Length:N0} bytes)";
            string mismatchName = Path.GetFileName(destinationFile);
            return new VerificationResult(false, msg, (string[])[mismatchName], (string[])[mismatchName]);
        }

        if (mode == CopyVerificationMode.QuickSizeAndCount)
        {
            progress?.Report(100.0);
            return new VerificationResult(true);
        }

        Stopwatch progressClock = Stopwatch.StartNew();
        TimeSpan lastReport = -_progressReportInterval;
        IProgress<double>? throttledProgress = progress is null
            ? null
            : new SynchronousProgress<double>(pct =>
            {
                if (_progressReportInterval <= TimeSpan.Zero || progressClock.Elapsed - lastReport >= _progressReportInterval)
                {
                    lastReport = progressClock.Elapsed;
                    progress.Report(Math.Min(100.0, pct));
                }
            });

        bool matches = mode == CopyVerificationMode.FastXxHash64 && _sourceChecksumCache is not null
            ? await CompareWithXxHash64CacheAsync(sourceFile, destinationFile, srcInfo.Length, srcInfo.LastWriteTimeUtc, throttledProgress, cancellationToken)
            : await CompareFilesInParallelAsync(sourceFile, destinationFile, srcInfo.Length, throttledProgress, cancellationToken);

        progress?.Report(100.0);

        if (!matches)
        {
            string contentName = Path.GetFileName(destinationFile);
            return new VerificationResult(false, "Byte content mismatch", (string[])[contentName], (string[])[contentName]);
        }

        return new VerificationResult(true);
    }

    private async Task<VerificationResult> VerifyDirectoryAsync(
        string sourceDir,
        string destinationDir,
        CopyVerificationMode mode,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(destinationDir))
        {
            return new VerificationResult(false, $"Destination directory does not exist: {destinationDir}");
        }

        List<(string SrcPath, string DstPath, string RelPath, long Size)> workList = await Task.Run(() =>
        {
            DirectoryInfo srcRoot = new(sourceDir);
            List<(string SrcPath, string DstPath, string RelPath, long Size)> items = [];
            foreach (FileInfo file in srcRoot.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string relPath = Path.GetRelativePath(sourceDir, file.FullName);
                items.Add((file.FullName, Path.Combine(destinationDir, relPath), relPath, file.Length));
            }

            return items;
        }, cancellationToken);

        return await VerifyWorkListAsync(workList, destinationDir, mode, checkExtraDestinationFiles: true, progress, cancellationToken);
    }

    private async Task<VerificationResult> VerifyWorkListAsync(
        List<(string SrcPath, string DstPath, string RelPath, long Size)> workList,
        string destinationDir,
        CopyVerificationMode mode,
        bool checkExtraDestinationFiles,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        List<string> mismatchedFiles = [];
        List<string> failedRelativePaths = [];
        long totalBytes = workList.Sum(w => w.Size);
        long processedBytes = 0;
        Stopwatch progressClock = Stopwatch.StartNew();
        TimeSpan lastReport = -_progressReportInterval;

        foreach ((string srcPath, string dstPath, string relPath, long size) in workList)
        {
            cancellationToken.ThrowIfCancellationRequested();

            FileInfo dstInfo = new(dstPath);
            if (!dstInfo.Exists)
            {
                mismatchedFiles.Add($"{relPath} (missing at destination)");
                failedRelativePaths.Add(relPath);
                processedBytes += size;
                continue;
            }

            if (size != dstInfo.Length)
            {
                mismatchedFiles.Add($"{relPath} (size mismatch: {size:N0} != {dstInfo.Length:N0} bytes)");
                failedRelativePaths.Add(relPath);
                processedBytes += size;
                continue;
            }

            if (mode == CopyVerificationMode.QuickSizeAndCount)
            {
                processedBytes += size;
                if (progress is not null && totalBytes > 0
                    && (_progressReportInterval <= TimeSpan.Zero || progressClock.Elapsed - lastReport >= _progressReportInterval))
                {
                    lastReport = progressClock.Elapsed;
                    progress.Report(Math.Min(100.0, (double)processedBytes / totalBytes * 100.0));
                }

                continue;
            }

            long baseBytes = processedBytes;
            IProgress<double>? subFileProgress = progress is not null && totalBytes > 0 && size > 0
                ? new SynchronousProgress<double>(filePct =>
                {
                    if (_progressReportInterval <= TimeSpan.Zero || progressClock.Elapsed - lastReport >= _progressReportInterval)
                    {
                        lastReport = progressClock.Elapsed;
                        double overallPct = Math.Min(100.0, (baseBytes + (size * (filePct / 100.0))) / totalBytes * 100.0);
                        progress.Report(overallPct);
                    }
                })
                : null;

            bool matches = mode == CopyVerificationMode.FastXxHash64 && _sourceChecksumCache is not null
                ? await CompareWithXxHash64CacheAsync(srcPath, dstPath, size, new FileInfo(srcPath).LastWriteTimeUtc, subFileProgress, cancellationToken)
                : await CompareFilesInParallelAsync(srcPath, dstPath, size, subFileProgress, cancellationToken);
            if (!matches)
            {
                mismatchedFiles.Add($"{relPath} (content mismatch)");
                failedRelativePaths.Add(relPath);
            }

            processedBytes += size;
            if (progress is not null && totalBytes > 0
                && (_progressReportInterval <= TimeSpan.Zero || progressClock.Elapsed - lastReport >= _progressReportInterval))
            {
                lastReport = progressClock.Elapsed;
                progress.Report(Math.Min(100.0, (double)processedBytes / totalBytes * 100.0));
            }
        }

        if (checkExtraDestinationFiles)
        {
            HashSet<string> expected = new(workList.Select(w => w.RelPath), StringComparer.OrdinalIgnoreCase);
            List<string> extraFiles = await Task.Run(() =>
            {
                List<string> extras = [];
                foreach (string dstFile in Directory.EnumerateFiles(destinationDir, "*", SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string rel = Path.GetRelativePath(destinationDir, dstFile);
                    if (!expected.Contains(rel))
                    {
                        extras.Add($"{rel} (unexpected extra file at destination)");
                    }
                }

                return extras;
            }, cancellationToken);

            mismatchedFiles.AddRange(extraFiles);
        }

        progress?.Report(100.0);

        if (mismatchedFiles.Count > 0)
        {
            string summary = $"Integrity verification failed for {mismatchedFiles.Count} file(s).";
            _logger.LogWarning(
                "Verification failed for {Dest}: {Summary} Details: {Details}",
                destinationDir,
                summary,
                string.Join("; ", mismatchedFiles));
            return new VerificationResult(false, summary, mismatchedFiles, failedRelativePaths);
        }

        _logger.LogInformation(
            "Successfully verified {Count} file(s) ({Bytes:N0} bytes) in {Dest}",
            workList.Count,
            totalBytes,
            destinationDir);
        return new VerificationResult(true);
    }

    private async Task<bool> CompareWithXxHash64CacheAsync(
        string srcPath,
        string dstPath,
        long fileSize,
        DateTime lastWriteTimeUtc,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (fileSize == 0)
        {
            progress?.Report(100.0);
            return true;
        }

        ulong? cachedSourceHash = await _sourceChecksumCache!
            .TryGetHashAsync(srcPath, fileSize, lastWriteTimeUtc, cancellationToken)
            .ConfigureAwait(false);

        if (cachedSourceHash.HasValue)
        {
            ulong dstHash = await ComputeXxHash64Async(dstPath, fileSize, progress, cancellationToken).ConfigureAwait(false);
            return dstHash == cachedSourceHash.Value;
        }

        _ = Interlocked.Increment(ref _sourceFileReadsPerformed);
        Task<ulong> srcHashTask = ComputeXxHash64Async(srcPath, fileSize, null, cancellationToken);
        Task<ulong> dstHashTask = ComputeXxHash64Async(dstPath, fileSize, progress, cancellationToken);
        ulong[] hashes = await Task.WhenAll(srcHashTask, dstHashTask).ConfigureAwait(false);

        ulong sourceHash = hashes[0];
        ulong destinationHash = hashes[1];

        await _sourceChecksumCache
            .SetHashAsync(srcPath, fileSize, lastWriteTimeUtc, sourceHash, cancellationToken)
            .ConfigureAwait(false);

        return sourceHash == destinationHash;
    }

    private static async Task<ulong> ComputeXxHash64Async(
        string filePath,
        long fileSize,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkBufferSize);
        try
        {
            await using FileStream stream = new(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                ChunkBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            XxHash64 hasher = new();
            long bytesReadTotal = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, ChunkBufferSize), cancellationToken).ConfigureAwait(false)) > 0)
            {
                hasher.Append(buffer.AsSpan(0, read));
                bytesReadTotal += read;
                progress?.Report(Math.Min(100.0, (double)bytesReadTotal / fileSize * 100.0));
            }

            return hasher.GetCurrentHashAsUInt64();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task<bool> CompareFilesInParallelAsync(
        string srcPath,
        string dstPath,
        long fileSize,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (fileSize == 0)
        {
            progress?.Report(100.0);
            return true;
        }

        _ = Interlocked.Increment(ref _sourceFileReadsPerformed);
        byte[] srcBuf = ArrayPool<byte>.Shared.Rent(ChunkBufferSize);
        byte[] dstBuf = ArrayPool<byte>.Shared.Rent(ChunkBufferSize);

        try
        {
            await using FileStream srcStream = new(
                srcPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                ChunkBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using FileStream dstStream = new(
                dstPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                ChunkBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            long bytesReadTotal = 0;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                Task<int> srcReadTask = srcStream.ReadAtLeastAsync(
                    srcBuf.AsMemory(0, ChunkBufferSize),
                    ChunkBufferSize,
                    throwOnEndOfStream: false,
                    cancellationToken).AsTask();
                Task<int> dstReadTask = dstStream.ReadAtLeastAsync(
                    dstBuf.AsMemory(0, ChunkBufferSize),
                    ChunkBufferSize,
                    throwOnEndOfStream: false,
                    cancellationToken).AsTask();

                int[] counts = await Task.WhenAll(srcReadTask, dstReadTask);
                int srcRead = counts[0];
                int dstRead = counts[1];

                if (srcRead != dstRead || !srcBuf.AsSpan(0, srcRead).SequenceEqual(dstBuf.AsSpan(0, dstRead)))
                {
                    return false;
                }

                if (srcRead == 0)
                {
                    return true;
                }

                bytesReadTotal += srcRead;
                progress?.Report(Math.Min(100.0, (double)bytesReadTotal / fileSize * 100.0));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(srcBuf);
            ArrayPool<byte>.Shared.Return(dstBuf);
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
