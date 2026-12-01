using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security;
using System.Text.Json;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.UI.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Runs a transfer batch item by item on the calling (STA) thread. Contains all conflict handling, verification and
/// cancellation rules, and talks to the Windows Shell only through <see cref="IShellCopyEngine"/> so it can be tested headlessly.
/// </summary>
public sealed class TransferBatchProcessor
{
    private const string TempSuffix = ".ec-tmp";
    private const int MergeBufferSize = 1024 * 1024;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(150);

    private readonly ILogger<TransferBatchProcessor> _logger;
    private readonly ISettingsService _settingsService;
    private readonly IVerificationService _verificationService;
    private readonly IShellCopyEngine _copyEngine;
    private readonly Func<string, SourceTreeSnapshot> _sourceTreeEnumerator;

    private enum StepOutcome
    {
        Succeeded,
        Failed,
        Cancelled
    }

    private sealed record StepResult(StepOutcome Outcome, string Error = "", long BytesCopied = 0);

    /// <summary>
    /// Initializes a new instance of the <see cref="TransferBatchProcessor"/> class.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public TransferBatchProcessor(
        ILogger<TransferBatchProcessor> logger,
        ISettingsService settingsService,
        IVerificationService verificationService,
        IShellCopyEngine copyEngine)
        : this(logger, settingsService, verificationService, copyEngine, EnumerateSourceTree)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TransferBatchProcessor"/> class with a custom source-tree enumerator (used in unit tests).
    /// </summary>
    public TransferBatchProcessor(
        ILogger<TransferBatchProcessor> logger,
        ISettingsService settingsService,
        IVerificationService verificationService,
        IShellCopyEngine copyEngine,
        Func<string, SourceTreeSnapshot> sourceTreeEnumerator)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(settingsService);
        ArgumentNullException.ThrowIfNull(verificationService);
        ArgumentNullException.ThrowIfNull(copyEngine);
        ArgumentNullException.ThrowIfNull(sourceTreeEnumerator);

        _logger = logger;
        _settingsService = settingsService;
        _verificationService = verificationService;
        _copyEngine = copyEngine;
        _sourceTreeEnumerator = sourceTreeEnumerator;
    }

    /// <summary>
    /// Enumerates subdirectories and files under <paramref name="sourcePath"/> in a single filesystem pass.
    /// </summary>
    public static SourceTreeSnapshot EnumerateSourceTree(string sourcePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);

        List<string> directories = [];
        List<SourceFileEntry> files = [];
        long totalBytes = 0;

        DirectoryInfo root = new(sourcePath);
        foreach (FileSystemInfo entry in root.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(sourcePath, entry.FullName);
            if (entry is DirectoryInfo)
            {
                directories.Add(relative);
            }
            else if (entry is FileInfo file)
            {
                totalBytes += file.Length;
                files.Add(new SourceFileEntry(relative, file.Length));
            }
        }

        return new SourceTreeSnapshot(directories, files, totalBytes);
    }

    /// <summary>
    /// Transfers every item of the request and returns per-item results. Never throws for per-item failures,
    /// so results of already-copied items are always preserved.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Batch boundary: an unexpected failure is converted into failed item results so completed work is still reported.")]
    public TransferOutcome Process(
        TransferRequest request,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        Stopwatch batchStopwatch = Stopwatch.StartNew();
        List<TransferCompletedItemDescriptor> results = new(request.Items.Count);
        string? batchError = null;

        _logger.LogInformation("Starting transfer of {Count} items to {Drive}", request.Items.Count, request.TargetDrive.DriveLetter);

        try
        {
            if (!Directory.Exists(request.DestinationPath))
            {
                _ = Directory.CreateDirectory(request.DestinationPath);
                _logger.LogInformation("Created destination directory: {Path}", request.DestinationPath);
            }

            AppSettings settings = _settingsService.LoadSettingsSync();

            for (int i = 0; i < request.Items.Count; i++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    _logger.LogInformation("Transfer cancelled by user; marking {Count} remaining item(s) as cancelled.", request.Items.Count - i);
                    for (int j = i; j < request.Items.Count; j++)
                    {
                        results.Add(DescribeUnstarted(request, request.Items[j], "Cancelled", "Cancelled before it started"));
                    }

                    break;
                }

                results.Add(ProcessItem(request.Items[i], request, settings, progress, cancellationToken));
            }
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            _logger.LogError(ex, "Transfer batch failed unexpectedly");
            batchError = ex.Message;
        }

        // Anything without a result (only possible after a batch-level failure) is reported as failed.
        for (int k = results.Count; k < request.Items.Count; k++)
        {
            results.Add(DescribeUnstarted(request, request.Items[k], "Failed", batchError ?? "Transfer failed"));
        }

        batchStopwatch.Stop();
        return BuildOutcome(request, results, batchStopwatch.Elapsed);
    }

    private static bool IsFatal(Exception ex) => ex is OutOfMemoryException or AccessViolationException;

    private static TransferOutcome BuildOutcome(
        TransferRequest request,
        List<TransferCompletedItemDescriptor> results,
        TimeSpan duration)
    {
        int totalBatchAmount = results.Sum(r => r.Amount);
        List<TransferCompletedItemDescriptor> finalized = results.Select(r => r with { BatchAmount = totalBatchAmount }).ToList();

        int successCount = finalized.Count(r => IsStatus(r, "Completed"));
        int skippedCount = finalized.Count(r => IsStatus(r, "Skipped"));
        int cancelledCount = finalized.Count(r => IsStatus(r, "Cancelled"));
        long totalBytes = finalized.Where(r => IsStatus(r, "Completed")).Sum(r => r.BytesTransferred);
        List<string> errors = finalized
            .Where(r => IsStatus(r, "Failed"))
            .Select(r => $"{r.ItemName}: {r.ErrorLog}")
            .ToList();

        bool wasCancelled = cancelledCount > 0;
        bool allSuccess = !wasCancelled && errors.Count == 0 && successCount + skippedCount == request.Items.Count;

        string message;
        if (allSuccess)
        {
            message = $"Successfully copied {successCount} item(s)";
        }
        else if (wasCancelled && errors.Count == 0)
        {
            message = $"Cancelled. Copied {successCount} of {request.Items.Count} items.";
        }
        else
        {
            message = $"Copied {successCount} of {request.Items.Count} items. Errors: {string.Join("; ", errors)}";
        }

        return new TransferOutcome(
            allSuccess,
            message,
            successCount,
            totalBytes,
            DateTime.Now,
            duration,
            finalized,
            wasCancelled);
    }

    private static bool IsStatus(TransferCompletedItemDescriptor descriptor, string status) =>
        string.Equals(descriptor.StatusText, status, StringComparison.Ordinal);

    private static TransferCompletedItemDescriptor DescribeUnstarted(TransferRequest request, TransferItem? item, string status, string error)
    {
        string name = item?.Game?.Name ?? "Unknown item";
        string destination = string.IsNullOrEmpty(item?.Game?.Name) ? request.DestinationPath : Path.Combine(request.DestinationPath, name);
        return new TransferCompletedItemDescriptor(
            name,
            item?.Game?.FolderPath ?? string.Empty,
            destination,
            BytesTransferred: 0,
            IsSuccess: false,
            Amount: 0,
            BatchAmount: 0,
            ErrorLog: error,
            SubFilesJson: string.Empty,
            Duration: TimeSpan.Zero,
            StatusText: status,
            Timestamp: DateTime.Now);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Per-item boundary: one item's unexpected failure must not abort the rest of the batch.")]
    private TransferCompletedItemDescriptor ProcessItem(
        TransferItem? item,
        TransferRequest request,
        AppSettings settings,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        string itemName = item?.Game?.Name ?? "Unknown item";
        string sourcePath = item?.Game?.FolderPath ?? string.Empty;
        string destPath = request.DestinationPath;

        try
        {
            if (item?.Game is null)
            {
                _logger.LogWarning("Found null transfer item or game reference.");
                return Describe(itemName, sourcePath, destPath, "Failed", 0, 0, "Invalid transfer item", string.Empty, stopwatch.Elapsed);
            }

            GameEntry game = item.Game;
            destPath = File.Exists(game.FolderPath)
                ? Path.Combine(request.DestinationPath, Path.GetFileName(game.FolderPath))
                : Path.Combine(request.DestinationPath, game.Name);

            _logger.LogInformation("Copying {Game} to {Dest} with action {Action}", game.Name, destPath, item.Action);

            if (item.Action == CopyAction.Skip)
            {
                _logger.LogInformation("Skipping {Game}", game.Name);
                return Describe(game.Name, game.FolderPath, destPath, "Skipped", 0, 0, string.Empty, string.Empty, stopwatch.Elapsed);
            }

            bool sourceTreeFailed = false;
            SourceTreeSnapshot? sourceTree = null;
            SourceTreeSnapshot EnsureSourceTree()
            {
                if (sourceTree is null)
                {
                    try
                    {
                        sourceTree = _sourceTreeEnumerator(game.FolderPath);
                    }
                    catch
                    {
                        sourceTreeFailed = true;
                        throw;
                    }
                }

                return sourceTree;
            }

            StepResult step = item.Action switch
            {
                CopyAction.Replace when PathExists(destPath) => ReplaceExisting(game, request.DestinationPath, destPath, EnsureSourceTree, settings, progress, cancellationToken),
                CopyAction.Merge when Directory.Exists(destPath) && Directory.Exists(game.FolderPath) => MergeInto(game, destPath, EnsureSourceTree, settings, progress, cancellationToken),
                _ => CopyNew(game, request.DestinationPath, destPath, EnsureSourceTree, settings, progress, cancellationToken)
            };

            switch (step.Outcome)
            {
                case StepOutcome.Succeeded:
                    _logger.LogInformation("Successfully copied: {Game}", game.Name);
                    return Describe(
                        game.Name,
                        game.FolderPath,
                        destPath,
                        "Completed",
                        game.TotalBytes,
                        FormattingHelpers.CalculatePrice(game.TotalBytes, settings),
                        string.Empty,
                        sourceTreeFailed ? string.Empty : CaptureSubFilesJson(sourceTree ?? TryCaptureSourceTree(game.FolderPath), game.FolderPath),
                        stopwatch.Elapsed);

                case StepOutcome.Cancelled:
                    _logger.LogInformation("Copy cancelled: {Game}", game.Name);
                    return Describe(game.Name, game.FolderPath, destPath, "Cancelled", 0, 0, "Cancelled by user", string.Empty, stopwatch.Elapsed);

                default:
                    _logger.LogWarning("Copy failed: {Game}: {Error}", game.Name, step.Error);
                    return Describe(
                        game.Name,
                        game.FolderPath,
                        destPath,
                        "Failed",
                        0,
                        0,
                        step.Error,
                        sourceTreeFailed ? string.Empty : CaptureSubFilesJson(sourceTree ?? TryCaptureSourceTree(game.FolderPath), game.FolderPath),
                        stopwatch.Elapsed);
            }
        }
        catch (OperationCanceledException)
        {
            return Describe(itemName, sourcePath, destPath, "Cancelled", 0, 0, "Cancelled by user", string.Empty, stopwatch.Elapsed);
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            _logger.LogError(ex, "Error copying item: {Item}", itemName);
            return Describe(itemName, sourcePath, destPath, "Failed", 0, 0, ex.Message, string.Empty, stopwatch.Elapsed);
        }
    }

    private static TransferCompletedItemDescriptor Describe(
        string name,
        string source,
        string destination,
        string status,
        long bytes,
        int amount,
        string error,
        string subFilesJson,
        TimeSpan duration)
    {
        return new TransferCompletedItemDescriptor(
            name,
            source,
            destination,
            BytesTransferred: bytes,
            IsSuccess: status is "Completed" or "Skipped",
            Amount: amount,
            BatchAmount: 0,
            ErrorLog: error,
            SubFilesJson: subFilesJson,
            Duration: duration,
            StatusText: status,
            Timestamp: DateTime.Now);
    }

    private static bool PathExists(string path) => Directory.Exists(path) || File.Exists(path);

    private StepResult CopyNew(
        GameEntry game,
        string destFolder,
        string destPath,
        Func<SourceTreeSnapshot> ensureSourceTree,
        AppSettings settings,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        bool existedBefore = PathExists(destPath);

        bool copied = _copyEngine.TryCopy(game.FolderPath, destFolder, Path.GetFileName(destPath), progress, game.TotalBytes, cancellationToken);
        if (!copied)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                // Only remove output this batch created; a pre-existing destination is not ours to delete.
                if (!existedBefore)
                {
                    TryDeletePartial(destPath);
                }

                return new StepResult(StepOutcome.Cancelled);
            }

            return new StepResult(StepOutcome.Failed, "Copy operation failed");
        }

        StepResult? verificationFailure = Verify(game.FolderPath, destPath, ensureSourceTree, settings, progress, cancellationToken);
        if (verificationFailure is not null)
        {
            if (verificationFailure.Outcome == StepOutcome.Cancelled && !existedBefore)
            {
                TryDeletePartial(destPath);
            }

            return verificationFailure;
        }

        return new StepResult(StepOutcome.Succeeded, BytesCopied: game.TotalBytes);
    }

    private StepResult ReplaceExisting(
        GameEntry game,
        string destFolder,
        string destPath,
        Func<SourceTreeSnapshot> ensureSourceTree,
        AppSettings settings,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        string tempName = Path.GetFileName(destPath) + TempSuffix;
        string tempPath = Path.Combine(destFolder, tempName);

        if (PathExists(tempPath))
        {
            TryDeletePartial(tempPath);
            if (PathExists(tempPath))
            {
                return new StepResult(StepOutcome.Failed, $"Could not clear leftover temporary copy '{tempName}'; the original was kept.");
            }
        }

        if (!_copyEngine.TryCopy(game.FolderPath, destFolder, tempName, progress, game.TotalBytes, cancellationToken))
        {
            TryDeletePartial(tempPath);
            return cancellationToken.IsCancellationRequested
                ? new StepResult(StepOutcome.Cancelled)
                : new StepResult(StepOutcome.Failed, "Copy operation failed; the original was kept.");
        }

        StepResult? verificationFailure = Verify(game.FolderPath, tempPath, ensureSourceTree, settings, progress, cancellationToken);
        if (verificationFailure is not null)
        {
            TryDeletePartial(tempPath);
            return verificationFailure.Outcome == StepOutcome.Failed
                ? verificationFailure with { Error = verificationFailure.Error + " The original was kept." }
                : verificationFailure;
        }

        // The new copy is complete and verified, so the swap below runs to the end even if the user cancels now.
        if (!_copyEngine.TryDelete(destPath))
        {
            TryDeletePartial(tempPath);
            return new StepResult(StepOutcome.Failed, "Could not remove the existing destination; the original was kept.");
        }

        try
        {
            if (Directory.Exists(tempPath))
            {
                Directory.Move(tempPath, destPath);
            }
            else
            {
                File.Move(tempPath, destPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            _logger.LogError(ex, "Could not rename {Temp} to {Dest}", tempPath, destPath);
            return new StepResult(StepOutcome.Failed, $"The new copy is complete but could not be renamed; it is available as '{tempName}'. {ex.Message}");
        }

        return new StepResult(StepOutcome.Succeeded, BytesCopied: game.TotalBytes);
    }

    private StepResult MergeInto(
        GameEntry game,
        string destPath,
        Func<SourceTreeSnapshot> ensureSourceTree,
        AppSettings settings,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        List<SourceFileEntry> copiedFiles = [];
        string? currentFile = null;

        try
        {
            SourceTreeSnapshot sourceTree = ensureSourceTree();
            long copiedBytes = MergeDirectory(game.FolderPath, destPath, sourceTree, copiedFiles, progress, path => currentFile = path, cancellationToken);

            StepResult? verificationFailure = VerifyFiles(game.FolderPath, destPath, copiedFiles, settings, progress, cancellationToken);
            return verificationFailure ?? new StepResult(StepOutcome.Succeeded, BytesCopied: copiedBytes);
        }
        catch (OperationCanceledException)
        {
            if (currentFile is not null)
            {
                TryDeletePartial(currentFile);
            }

            // Roll back to the state before the merge so a cancelled merge leaves nothing half-copied.
            foreach (SourceFileEntry entry in copiedFiles)
            {
                TryDeletePartial(Path.Combine(destPath, entry.RelativePath));
            }

            return new StepResult(StepOutcome.Cancelled);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            _logger.LogError(ex, "Merge operation failed for {Source}", game.FolderPath);
            if (currentFile is not null)
            {
                TryDeletePartial(currentFile);
            }

            return new StepResult(StepOutcome.Failed, $"Merge failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Copies every source file missing at the destination, recording each in <paramref name="copiedFiles"/>.
    /// Existing destination files are left untouched.
    /// </summary>
    private static long MergeDirectory(
        string sourceDir,
        string destDir,
        SourceTreeSnapshot sourceTree,
        List<SourceFileEntry> copiedFiles,
        IProgress<TransferProgress>? progress,
        Action<string?> setCurrentFile,
        CancellationToken cancellationToken)
    {
        foreach (string directory in sourceTree.Directories)
        {
            _ = Directory.CreateDirectory(Path.Combine(destDir, directory));
        }

        List<(string Source, SourceFileEntry Entry)> pending = [];
        foreach (SourceFileEntry entry in sourceTree.Files)
        {
            if (!File.Exists(Path.Combine(destDir, entry.RelativePath)))
            {
                pending.Add((Path.Combine(sourceDir, entry.RelativePath), entry));
            }
        }

        long totalBytes = pending.Sum(p => p.Entry.Length);
        long doneBytes = 0;
        Stopwatch stopwatch = Stopwatch.StartNew();
        SlidingWindowSpeedCalculator speed = new();
        TimeSpan lastReport = -ProgressInterval;
        byte[] buffer = new byte[MergeBufferSize];

        foreach ((string source, SourceFileEntry entry) in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string target = Path.Combine(destDir, entry.RelativePath);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            setCurrentFile(target);

            using (FileStream input = new(source, FileMode.Open, FileAccess.Read, FileShare.Read, MergeBufferSize))
            using (FileStream output = new(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, MergeBufferSize))
            {
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                    doneBytes += read;

                    if (progress is not null && totalBytes > 0 && stopwatch.Elapsed - lastReport >= ProgressInterval)
                    {
                        lastReport = stopwatch.Elapsed;
                        ReportMergeProgress(progress, speed, stopwatch.Elapsed, doneBytes, totalBytes);
                    }
                }
            }

            setCurrentFile(null);
            copiedFiles.Add(entry);
        }

        progress?.Report(new TransferProgress(100.0, string.Empty, "Completed", 0));
        return doneBytes;
    }

    private static void ReportMergeProgress(
        IProgress<TransferProgress> progress,
        SlidingWindowSpeedCalculator speed,
        TimeSpan elapsed,
        long doneBytes,
        long totalBytes)
    {
        double currentSpeed = speed.AddSample(elapsed, doneBytes);
        double averageSpeed = elapsed.TotalSeconds > 0 ? doneBytes / elapsed.TotalSeconds : 0;
        string remaining = averageSpeed > 0
            ? TimeSpan.FromSeconds((totalBytes - doneBytes) / averageSpeed).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture)
            : "Calculating...";

        progress.Report(new TransferProgress(
            (double)doneBytes / totalBytes * 100.0,
            FormattingHelpers.FormatBytes((long)currentSpeed) + "/s",
            remaining,
            currentSpeed));
    }

    private StepResult? Verify(
        string sourcePath,
        string destPath,
        Func<SourceTreeSnapshot> ensureSourceTree,
        AppSettings settings,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (settings.VerificationMode == CopyVerificationMode.None)
        {
            return null;
        }

        _logger.LogInformation("Verifying {Dest} with mode {Mode}", destPath, settings.VerificationMode);

        VerificationResult result;
        if (Directory.Exists(sourcePath))
        {
            SourceTreeSnapshot snapshot;
            try
            {
                snapshot = ensureSourceTree();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
            {
                _logger.LogError(ex, "Verification enumeration failed for {Source}", sourcePath);
                return new StepResult(StepOutcome.Failed, $"Verification error: {ex.Message}");
            }

            result = _verificationService
                .VerifyFilesAsync(
                    sourcePath,
                    destPath,
                    snapshot.Files,
                    settings.VerificationMode,
                    checkExtraDestinationFiles: true,
                    CreateVerifyProgress(progress),
                    cancellationToken)
                .GetAwaiter()
                .GetResult();
        }
        else
        {
            result = _verificationService
                .VerifyCopyAsync(sourcePath, destPath, settings.VerificationMode, CreateVerifyProgress(progress), cancellationToken)
                .GetAwaiter()
                .GetResult();
        }

        return ToStepFailure(result, cancellationToken);
    }

    private StepResult? VerifyFiles(
        string sourceRoot,
        string destRoot,
        List<SourceFileEntry> copiedFiles,
        AppSettings settings,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (settings.VerificationMode == CopyVerificationMode.None)
        {
            return null;
        }

        _logger.LogInformation("Verifying {Count} merged file(s) in {Dest}", copiedFiles.Count, destRoot);
        VerificationResult result = _verificationService
            .VerifyFilesAsync(
                sourceRoot,
                destRoot,
                copiedFiles,
                settings.VerificationMode,
                checkExtraDestinationFiles: false,
                CreateVerifyProgress(progress),
                cancellationToken)
            .GetAwaiter()
            .GetResult();

        return ToStepFailure(result, cancellationToken);
    }

    private static Progress<double> CreateVerifyProgress(IProgress<TransferProgress>? progress) =>
        new(p => progress?.Report(new TransferProgress(
            Percentage: p,
            SpeedText: "Verifying...",
            RemainingTimeText: $"{Math.Round(p)}%")));

    private StepResult? ToStepFailure(VerificationResult result, CancellationToken cancellationToken)
    {
        if (result.IsSuccess)
        {
            return null;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return new StepResult(StepOutcome.Cancelled);
        }

        string error = result.ErrorMessage ?? "Data verification failed";
        if (result.MismatchedFiles is { Count: > 0 })
        {
            error += $" ({string.Join(", ", result.MismatchedFiles)})";
        }

        _logger.LogWarning("Post-copy verification failed: {Error}", error);
        return new StepResult(StepOutcome.Failed, error);
    }

    private SourceTreeSnapshot? TryCaptureSourceTree(string sourcePath)
    {
        try
        {
            if (Directory.Exists(sourcePath))
            {
                return _sourceTreeEnumerator(sourcePath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            _logger.LogWarning(ex, "Failed to scan source directory for sub-files: {Path}", sourcePath);
        }

        return null;
    }

    private string CaptureSubFilesJson(SourceTreeSnapshot? sourceTree, string sourcePath)
    {
        if (sourceTree is null)
        {
            return string.Empty;
        }

        if (sourceTree.Files.Count == 0)
        {
            return "[]";
        }

        try
        {
            string[] paths = new string[sourceTree.Files.Count];
            for (int i = 0; i < sourceTree.Files.Count; i++)
            {
                paths[i] = sourceTree.Files[i].RelativePath;
            }

            return JsonSerializer.Serialize(paths);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            _logger.LogWarning(ex, "Failed to serialize sub-files for: {Path}", sourcePath);
            return string.Empty;
        }
    }

    /// <summary>Best-effort removal of output this service created itself.</summary>
    private void TryDeletePartial(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            _logger.LogWarning(ex, "Could not remove partial output {Path}", path);
        }
    }
}
