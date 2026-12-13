using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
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
/// Summary of orphaned swap artifacts repaired or cleaned in a destination folder.
/// </summary>
public readonly record struct SwapRecoveryReport(
    int RestoredBackups,
    int DeletedOldBackups,
    int DeletedTempCopies);

/// <summary>
/// Runs a transfer batch item by item on the calling (STA) thread. Contains all conflict handling, verification and
/// cancellation rules, and talks to the Windows Shell only through <see cref="IShellCopyEngine"/> so it can be tested headlessly.
/// </summary>
public sealed class TransferBatchProcessor
{
    internal const string TempSuffix = ".ec-tmp";
    internal const string OldBackupSuffix = ".ec-old";
    internal const int LegacyMaxPathLength = 260;
    private const int MergeBufferSize = 1024 * 1024;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(150);

    private readonly ILogger<TransferBatchProcessor> _logger;
    private readonly ISettingsService _settingsService;
    private readonly IVerificationService _verificationService;
    private readonly IShellCopyEngine _copyEngine;
    private readonly IManagedCopyEngine? _managedCopyEngine;
    private readonly Func<string, SourceTreeSnapshot> _sourceTreeEnumerator;
    private readonly Action<string, string> _pathMover;

    private enum StepOutcome
    {
        Succeeded,
        Failed,
        Cancelled
    }

    private sealed record StepResult(
        StepOutcome Outcome,
        string Error = "",
        long BytesCopied = 0,
        IReadOnlyList<string>? FailedRelativePaths = null);

    /// <summary>
    /// Initializes a new instance of the <see cref="TransferBatchProcessor"/> class.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public TransferBatchProcessor(
        ILogger<TransferBatchProcessor> logger,
        ISettingsService settingsService,
        IVerificationService verificationService,
        IShellCopyEngine copyEngine,
        IManagedCopyEngine? managedCopyEngine = null)
        : this(logger, settingsService, verificationService, copyEngine, EnumerateSourceTree, null, managedCopyEngine)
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
        Func<string, SourceTreeSnapshot> sourceTreeEnumerator,
        Action<string, string>? pathMover = null,
        IManagedCopyEngine? managedCopyEngine = null)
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
        _managedCopyEngine = managedCopyEngine;
        _sourceTreeEnumerator = sourceTreeEnumerator;
        _pathMover = pathMover ?? MovePath;
    }

    private static void MovePath(string sourcePath, string destinationPath)
    {
        if (Directory.Exists(sourcePath))
        {
            Directory.Move(sourcePath, destinationPath);
        }
        else
        {
            File.Move(sourcePath, destinationPath);
        }
    }

    /// <summary>
    /// Repairs or removes orphaned <c>.ec-old</c> and <c>.ec-tmp</c> artifacts left behind by an interrupted Replace swap.
    /// </summary>
    public static SwapRecoveryReport RecoverOrphanedSwapArtifacts(string folderPath, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return default;
        }

        int restoredBackups = 0;
        int deletedOldBackups = 0;
        int deletedTempCopies = 0;

        try
        {
            foreach (string backupPath in Directory.EnumerateFileSystemEntries(folderPath, "*" + OldBackupSuffix, SearchOption.TopDirectoryOnly))
            {
                if (!backupPath.EndsWith(OldBackupSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string originalPath = backupPath[..^OldBackupSuffix.Length];
                try
                {
                    if (!PathExists(originalPath))
                    {
                        MovePath(backupPath, originalPath);
                        restoredBackups++;
                        logger?.LogInformation("Restored interrupted replacement backup {Backup} to {Original}", backupPath, originalPath);
                    }
                    else
                    {
                        DeleteFileSystemEntry(backupPath);
                        deletedOldBackups++;
                        logger?.LogInformation("Removed leftover replacement backup {Backup}", backupPath);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
                {
                    logger?.LogWarning(ex, "Could not recover leftover backup {Backup}", backupPath);
                }
            }

            foreach (string tempPath in Directory.EnumerateFileSystemEntries(folderPath, "*" + TempSuffix, SearchOption.TopDirectoryOnly))
            {
                if (!tempPath.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    DeleteFileSystemEntry(tempPath);
                    deletedTempCopies++;
                    logger?.LogInformation("Removed orphaned temporary copy {Temp}", tempPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
                {
                    logger?.LogWarning(ex, "Could not remove orphaned temporary copy {Temp}", tempPath);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            logger?.LogWarning(ex, "Could not enumerate swap recovery artifacts in {Folder}", folderPath);
        }

        return new SwapRecoveryReport(restoredBackups, deletedOldBackups, deletedTempCopies);
    }

    private static void DeleteFileSystemEntry(string path)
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
            if (!request.IsDryRun)
            {
                if (!Directory.Exists(request.DestinationPath))
                {
                    _ = Directory.CreateDirectory(request.DestinationPath);
                    _logger.LogInformation("Created destination directory: {Path}", request.DestinationPath);
                }

                _ = RecoverOrphanedSwapArtifacts(request.DestinationPath, _logger);
            }

            AppSettings settings = _settingsService.LoadSettingsSync();
            AppSettings effectiveSettings = settings;
            if (request.VerificationModeOverride is { } overrideMode && overrideMode != settings.VerificationMode)
            {
                effectiveSettings = settings.Clone();
                effectiveSettings.VerificationMode = overrideMode;
            }

            BatchProgressTracker progressTracker = new(progress, request.Items);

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

                IProgress<TransferProgress>? itemProgress = progressTracker.CreateItemProgress(request.Items[i]);
                results.Add(ProcessItem(request.Items[i], request, effectiveSettings, itemProgress, cancellationToken));
                progressTracker.CompleteItem(request.Items[i]);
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
        if (request.IsDryRun)
        {
            message = allSuccess
                ? $"Dry run: would copy {successCount} item(s) ({FormattingHelpers.FormatBytes(totalBytes)})"
                : wasCancelled && errors.Count == 0
                    ? $"Dry run cancelled. Simulated {successCount} of {request.Items.Count} items."
                    : $"Dry run: simulated {successCount} of {request.Items.Count} items. Issues: {string.Join("; ", errors)}";
        }
        else if (allSuccess)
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
            wasCancelled,
            request.IsDryRun);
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

            if (item.Action == CopyAction.Skip)
            {
                _logger.LogInformation("Skipping {Game}", game.Name);
                string skipError = request.IsDryRun ? "Dry run: would skip" : string.Empty;
                return Describe(game.Name, game.FolderPath, destPath, "Skipped", 0, 0, skipError, string.Empty, stopwatch.Elapsed);
            }

            if (request.IsDryRun)
            {
                return SimulateItem(game, item, destPath, progress, stopwatch, cancellationToken);
            }

            _logger.LogInformation("Copying {Game} to {Dest} with action {Action}", game.Name, destPath, item.Action);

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

            StepResult step = item.OnlyRelativePaths is { Count: > 0 } && Directory.Exists(game.FolderPath)
                ? CopySelectedFiles(game, destPath, item.OnlyRelativePaths, settings, progress, cancellationToken)
                : item.Action switch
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
                        stopwatch.Elapsed,
                        step.FailedRelativePaths);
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

    private TransferCompletedItemDescriptor SimulateItem(
        GameEntry game,
        TransferItem item,
        string destPath,
        IProgress<TransferProgress>? progress,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        bool isFile = File.Exists(game.FolderPath);
        bool isDir = Directory.Exists(game.FolderPath);
        if (!isFile && !isDir)
        {
            return Describe(game.Name, game.FolderPath, destPath, "Failed", 0, 0, "Source path not found", string.Empty, stopwatch.Elapsed);
        }

        long simulatedBytes;
        int fileCount;
        if (isFile)
        {
            fileCount = 1;
            simulatedBytes = Math.Max(0, new FileInfo(game.FolderPath).Length);
        }
        else
        {
            SourceTreeSnapshot snapshot = _sourceTreeEnumerator(game.FolderPath);
            IEnumerable<SourceFileEntry> selectedFiles = snapshot.Files;
            if (item.OnlyRelativePaths is { Count: > 0 })
            {
                HashSet<string> filter = new(item.OnlyRelativePaths, StringComparer.OrdinalIgnoreCase);
                selectedFiles = selectedFiles.Where(f => filter.Contains(f.RelativePath));
            }

            if (item.Action == CopyAction.Merge && Directory.Exists(destPath))
            {
                selectedFiles = selectedFiles.Where(f => !File.Exists(Path.Combine(destPath, f.RelativePath)));
            }

            List<SourceFileEntry> targetFiles = [.. selectedFiles];
            fileCount = targetFiles.Count;
            simulatedBytes = targetFiles.Sum(f => f.Length);
        }

        progress?.Report(new TransferProgress(100.0, "Dry run", "0s"));
        string actionLabel = item.Action == CopyAction.Replace && PathExists(destPath)
            ? "Dry run: would replace"
            : item.Action == CopyAction.Merge && Directory.Exists(destPath)
                ? "Dry run: would merge"
                : "Dry run: would copy";
        _logger.LogInformation("{ActionLabel} {Game} ({FileCount} file(s), {Bytes} bytes) to {Dest}", actionLabel, game.Name, fileCount, simulatedBytes, destPath);

        return Describe(
            game.Name,
            game.FolderPath,
            destPath,
            "Completed",
            simulatedBytes,
            amount: 0,
            error: $"{actionLabel} ({fileCount} file(s))",
            subFilesJson: string.Empty,
            duration: stopwatch.Elapsed);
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
        TimeSpan duration,
        IReadOnlyList<string>? failedRelativePaths = null)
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
            Timestamp: DateTime.Now,
            FailedRelativePaths: failedRelativePaths);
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
        SourceTreeSnapshot? sourceTree = Directory.Exists(game.FolderPath) ? ensureSourceTree() : null;
        bool useManagedLongPathCopy = ExceedsLegacyMaxPath(game.FolderPath, destPath, sourceTree);

        if (_managedCopyEngine is not null && (settings.UseManagedCopyEngine || useManagedLongPathCopy))
        {
            ManagedCopyResult managed = _managedCopyEngine.Copy(game.FolderPath, destPath, sourceTree, progress, cancellationToken);
            if (!managed.Succeeded)
            {
                if (managed.Cancelled || cancellationToken.IsCancellationRequested)
                {
                    if (!existedBefore)
                    {
                        TryDeletePartial(destPath);
                    }

                    return new StepResult(StepOutcome.Cancelled);
                }

                IReadOnlyList<string>? failedRel = managed.FailedRelativePaths.Count > 0 ? managed.FailedRelativePaths : null;
                return new StepResult(
                    StepOutcome.Failed,
                    managed.ErrorMessage ?? "Copy operation failed",
                    managed.BytesCopied,
                    failedRel);
            }
        }
        else
        {
            bool copied = useManagedLongPathCopy
                ? TryCopyManaged(game.FolderPath, destPath, sourceTree, progress, cancellationToken)
                : _copyEngine.TryCopy(game.FolderPath, destFolder, Path.GetFileName(destPath), progress, game.TotalBytes, cancellationToken);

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
        string destName = Path.GetFileName(destPath);
        string tempName = destName + TempSuffix;
        string tempPath = Path.Combine(destFolder, tempName);
        string backupName = destName + OldBackupSuffix;
        string backupPath = Path.Combine(destFolder, backupName);

        if (PathExists(tempPath))
        {
            TryDeletePartial(tempPath);
            if (PathExists(tempPath))
            {
                return new StepResult(StepOutcome.Failed, $"Could not clear leftover temporary copy '{tempName}'; the original was kept.");
            }
        }

        if (PathExists(backupPath))
        {
            TryDeletePartial(backupPath);
            if (PathExists(backupPath))
            {
                return new StepResult(StepOutcome.Failed, $"Could not clear leftover backup '{backupName}'; the original was kept.");
            }
        }

        SourceTreeSnapshot? sourceTree = Directory.Exists(game.FolderPath) ? ensureSourceTree() : null;
        bool useManagedLongPathCopy = ExceedsLegacyMaxPath(game.FolderPath, tempPath, sourceTree);

        if (_managedCopyEngine is not null && (settings.UseManagedCopyEngine || useManagedLongPathCopy))
        {
            ManagedCopyResult managed = _managedCopyEngine.Copy(game.FolderPath, tempPath, sourceTree, progress, cancellationToken);
            if (!managed.Succeeded)
            {
                TryDeletePartial(tempPath);
                if (managed.Cancelled || cancellationToken.IsCancellationRequested)
                {
                    return new StepResult(StepOutcome.Cancelled);
                }

                IReadOnlyList<string>? failedRel = managed.FailedRelativePaths.Count > 0 ? managed.FailedRelativePaths : null;
                return new StepResult(
                    StepOutcome.Failed,
                    $"{managed.ErrorMessage ?? "Copy operation failed"} The original was kept.",
                    managed.BytesCopied,
                    failedRel);
            }
        }
        else
        {
            bool copied = useManagedLongPathCopy
                ? TryCopyManaged(game.FolderPath, tempPath, sourceTree, progress, cancellationToken)
                : _copyEngine.TryCopy(game.FolderPath, destFolder, tempName, progress, game.TotalBytes, cancellationToken);

            if (!copied)
            {
                TryDeletePartial(tempPath);
                return cancellationToken.IsCancellationRequested
                    ? new StepResult(StepOutcome.Cancelled)
                    : new StepResult(StepOutcome.Failed, "Copy operation failed; the original was kept.");
            }
        }

        StepResult? verificationFailure = Verify(game.FolderPath, tempPath, ensureSourceTree, settings, progress, cancellationToken);
        if (verificationFailure is not null)
        {
            TryDeletePartial(tempPath);
            return verificationFailure.Outcome == StepOutcome.Failed
                ? verificationFailure with { Error = verificationFailure.Error + " The original was kept." }
                : verificationFailure;
        }

        // Phase A: move the original destination aside before promoting the verified replacement.
        try
        {
            _pathMover(destPath, backupPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            _logger.LogError(ex, "Could not move existing destination {Dest} aside to {Backup}", destPath, backupPath);
            TryDeletePartial(tempPath);
            return new StepResult(StepOutcome.Failed, $"Could not move the existing destination aside; the original was kept. {ex.Message}");
        }

        // Phase B: promote the verified temp copy into place, rolling back the original if promotion fails.
        try
        {
            _pathMover(tempPath, destPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            _logger.LogError(ex, "Could not promote {Temp} to {Dest}; attempting rollback from {Backup}", tempPath, destPath, backupPath);
            try
            {
                _pathMover(backupPath, destPath);
                TryDeletePartial(tempPath);
                return new StepResult(StepOutcome.Failed, $"Could not swap the new copy into place; the original was restored. {ex.Message}");
            }
            catch (Exception rollbackEx) when (rollbackEx is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
            {
                _logger.LogError(rollbackEx, "Rollback of {Backup} to {Dest} also failed; preserving backup and {Temp}", backupPath, destPath, tempPath);
                return new StepResult(
                    StepOutcome.Failed,
                    $"Could not swap the new copy into place or restore the original automatically; both '{backupName}' and '{tempName}' were preserved. {ex.Message}");
            }
        }

        // Phase C: verified replacement is live at destPath; best-effort delete of backup without rolling back.
        if (!_copyEngine.TryDelete(backupPath))
        {
            _logger.LogWarning("Verified replacement is live at {Dest}, but leftover backup {Backup} could not be deleted now and will be cleaned on next recovery.", destPath, backupPath);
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
        List<(string Source, SourceFileEntry Entry)> pendingFiles = [];
        string? currentFile = null;
        int failedIndex = 0;

        try
        {
            SourceTreeSnapshot sourceTree = ensureSourceTree();
            foreach (string directory in sourceTree.Directories)
            {
                _ = Directory.CreateDirectory(Path.Combine(destPath, directory));
            }

            foreach (SourceFileEntry entry in sourceTree.Files)
            {
                if (!File.Exists(Path.Combine(destPath, entry.RelativePath)))
                {
                    pendingFiles.Add((Path.Combine(game.FolderPath, entry.RelativePath), entry));
                }
            }

            long copiedBytes = CopyFileBatch(
                pendingFiles,
                destPath,
                copiedFiles,
                progress,
                path => currentFile = path,
                idx => failedIndex = idx,
                overwrite: false,
                cancellationToken);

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

            string[] remaining = pendingFiles.Count > failedIndex
                ? pendingFiles.Skip(failedIndex).Select(p => p.Entry.RelativePath).ToArray()
                : [];
            return new StepResult(StepOutcome.Failed, $"Merge failed: {ex.Message}", FailedRelativePaths: remaining.Length > 0 ? remaining : null);
        }
    }

    private StepResult CopySelectedFiles(
        GameEntry game,
        string destPath,
        IReadOnlyList<string> relativePaths,
        AppSettings settings,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        string normalizedSourceRoot = EnsureTrailingSeparator(Path.GetFullPath(game.FolderPath));
        string normalizedDestRoot = EnsureTrailingSeparator(Path.GetFullPath(destPath));
        _ = Directory.CreateDirectory(normalizedDestRoot);

        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        List<SourceFileEntry> copiedEntries = [];
        List<string> stillFailed = [];
        List<(string Source, string Target, SourceFileEntry Entry)> planned = [];

        foreach (string rawRel in relativePaths)
        {
            if (string.IsNullOrWhiteSpace(rawRel) || Path.IsPathRooted(rawRel) || !seen.Add(rawRel))
            {
                continue;
            }

            string fullSource = Path.GetFullPath(Path.Combine(normalizedSourceRoot, rawRel));
            string fullTarget = Path.GetFullPath(Path.Combine(normalizedDestRoot, rawRel));
            if (!fullSource.StartsWith(normalizedSourceRoot, StringComparison.OrdinalIgnoreCase)
                || !fullTarget.StartsWith(normalizedDestRoot, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(fullSource))
            {
                stillFailed.Add(rawRel);
                continue;
            }

            long length = new FileInfo(fullSource).Length;
            planned.Add((fullSource, fullTarget, new SourceFileEntry(rawRel, length)));
        }

        if (planned.Count == 0 && stillFailed.Count == 0)
        {
            return new StepResult(StepOutcome.Succeeded, BytesCopied: 0);
        }

        long totalBytes = planned.Sum(p => p.Entry.Length);
        long doneBytes = 0;
        Stopwatch stopwatch = Stopwatch.StartNew();
        SlidingWindowSpeedCalculator speed = new();
        TimeSpan lastReport = -ProgressInterval;
        byte[] buffer = new byte[MergeBufferSize];

        foreach ((string source, string target, SourceFileEntry entry) in planned)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new StepResult(StepOutcome.Cancelled);
            }

            try
            {
                string? targetParent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(targetParent))
                {
                    _ = Directory.CreateDirectory(targetParent);
                }

                using (FileStream input = new(source, FileMode.Open, FileAccess.Read, FileShare.Read, MergeBufferSize))
                using (FileStream output = new(target, FileMode.Create, FileAccess.Write, FileShare.None, MergeBufferSize))
                {
                    CopyStreamWithProgress(
                        input,
                        output,
                        buffer,
                        totalBytes,
                        ref doneBytes,
                        stopwatch,
                        ref lastReport,
                        speed,
                        progress,
                        cancellationToken);
                }

                copiedEntries.Add(entry);
            }
            catch (OperationCanceledException)
            {
                TryDeletePartial(target);
                return new StepResult(StepOutcome.Cancelled);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
            {
                _logger.LogWarning(ex, "Retry of failed file {RelativePath} failed.", entry.RelativePath);
                TryDeletePartial(target);
                stillFailed.Add(entry.RelativePath);
            }
        }

        StepResult? verificationFailure = copiedEntries.Count > 0
            ? VerifyFiles(game.FolderPath, destPath, copiedEntries, settings, progress, cancellationToken)
            : null;
        if (verificationFailure?.Outcome == StepOutcome.Cancelled)
        {
            return verificationFailure;
        }

        if (verificationFailure?.FailedRelativePaths is { Count: > 0 } verifyFailed)
        {
            foreach (string failedRel in verifyFailed)
            {
                if (!stillFailed.Contains(failedRel, StringComparer.OrdinalIgnoreCase))
                {
                    stillFailed.Add(failedRel);
                }
            }
        }

        if (stillFailed.Count > 0)
        {
            return new StepResult(
                StepOutcome.Failed,
                $"Failed to copy {stillFailed.Count} file(s): {string.Join(", ", stillFailed.Take(3))}",
                doneBytes,
                stillFailed);
        }

        return verificationFailure ?? new StepResult(StepOutcome.Succeeded, BytesCopied: doneBytes);
    }

    internal static bool ExceedsLegacyMaxPath(string sourcePath, string destPath, SourceTreeSnapshot? sourceTree = null)
    {
        if (sourcePath.Length >= LegacyMaxPathLength || destPath.Length >= LegacyMaxPathLength)
        {
            return true;
        }

        if (sourceTree is null)
        {
            return false;
        }

        foreach (string directory in sourceTree.Directories)
        {
            if (sourcePath.Length + 1 + directory.Length >= LegacyMaxPathLength
                || destPath.Length + 1 + directory.Length >= LegacyMaxPathLength)
            {
                return true;
            }
        }

        foreach (SourceFileEntry file in sourceTree.Files)
        {
            if (sourcePath.Length + 1 + file.RelativePath.Length >= LegacyMaxPathLength
                || destPath.Length + 1 + file.RelativePath.Length >= LegacyMaxPathLength)
            {
                return true;
            }
        }

        return false;
    }

    private static string ToExtendedPath(string path)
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

    private bool TryCopyManaged(
        string sourcePath,
        string destPath,
        SourceTreeSnapshot? sourceTree,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            if (File.Exists(ToExtendedPath(sourcePath)))
            {
                string extendedSource = ToExtendedPath(sourcePath);
                string extendedDest = ToExtendedPath(destPath);
                string? parent = Path.GetDirectoryName(extendedDest);
                if (!string.IsNullOrEmpty(parent))
                {
                    _ = Directory.CreateDirectory(parent);
                }

                long totalBytes = Math.Max(0, new FileInfo(extendedSource).Length);
                long doneBytes = 0;
                Stopwatch sw = Stopwatch.StartNew();
                SlidingWindowSpeedCalculator speed = new();
                TimeSpan lastReport = -ProgressInterval;
                byte[] buffer = new byte[MergeBufferSize];

                using FileStream input = new(extendedSource, FileMode.Open, FileAccess.Read, FileShare.Read, MergeBufferSize);
                using FileStream output = new(extendedDest, FileMode.Create, FileAccess.Write, FileShare.None, MergeBufferSize);
                CopyStreamWithProgress(input, output, buffer, totalBytes, ref doneBytes, sw, ref lastReport, speed, progress, cancellationToken);
                return true;
            }

            if (sourceTree is null || !Directory.Exists(ToExtendedPath(sourcePath)))
            {
                return false;
            }

            _ = Directory.CreateDirectory(ToExtendedPath(destPath));
            foreach (string directory in sourceTree.Directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _ = Directory.CreateDirectory(ToExtendedPath(Path.Combine(destPath, directory)));
            }

            List<(string Source, SourceFileEntry Entry)> pending = new(sourceTree.Files.Count);
            foreach (SourceFileEntry entry in sourceTree.Files)
            {
                pending.Add((ToExtendedPath(Path.Combine(sourcePath, entry.RelativePath)), entry));
            }

            List<SourceFileEntry> copiedFiles = [];
            _ = CopyFileBatch(
                pending,
                ToExtendedPath(destPath),
                copiedFiles,
                progress,
                _ => { },
                _ => { },
                overwrite: true,
                cancellationToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            _logger.LogError(ex, "Managed long-path copy failed for {Source} -> {Dest}", sourcePath, destPath);
            return false;
        }
    }

    private static string EnsureTrailingSeparator(string fullPath) =>
        Path.EndsInDirectorySeparator(fullPath)
            ? fullPath
            : fullPath + Path.DirectorySeparatorChar;

    /// <summary>
    /// Copies every pending file, recording each completed file in <paramref name="copiedFiles"/>.
    /// </summary>
    private static long CopyFileBatch(
        List<(string Source, SourceFileEntry Entry)> pending,
        string destDir,
        List<SourceFileEntry> copiedFiles,
        IProgress<TransferProgress>? progress,
        Action<string?> setCurrentFile,
        Action<int> setCurrentIndex,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        long totalBytes = pending.Sum(p => p.Entry.Length);
        long doneBytes = 0;
        Stopwatch stopwatch = Stopwatch.StartNew();
        SlidingWindowSpeedCalculator speed = new();
        TimeSpan lastReport = -ProgressInterval;
        byte[] buffer = new byte[MergeBufferSize];
        FileMode outputMode = overwrite ? FileMode.Create : FileMode.CreateNew;

        for (int index = 0; index < pending.Count; index++)
        {
            (string source, SourceFileEntry entry) = pending[index];
            setCurrentIndex(index);
            cancellationToken.ThrowIfCancellationRequested();

            string target = Path.Combine(destDir, entry.RelativePath);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            setCurrentFile(target);

            using (FileStream input = new(source, FileMode.Open, FileAccess.Read, FileShare.Read, MergeBufferSize))
            using (FileStream output = new(target, outputMode, FileAccess.Write, FileShare.None, MergeBufferSize))
            {
                CopyStreamWithProgress(
                    input,
                    output,
                    buffer,
                    totalBytes,
                    ref doneBytes,
                    stopwatch,
                    ref lastReport,
                    speed,
                    progress,
                    cancellationToken);
            }

            setCurrentFile(null);
            copiedFiles.Add(entry);
        }

        return doneBytes;
    }

    private static void CopyStreamWithProgress(
        FileStream input,
        FileStream output,
        byte[] buffer,
        long totalBytes,
        ref long doneBytes,
        Stopwatch stopwatch,
        ref TimeSpan lastReport,
        SlidingWindowSpeedCalculator speed,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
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
                progress.Report(BatchProgressTracker.ComputeProgressMetrics(doneBytes, totalBytes, stopwatch.Elapsed, speed));
            }
        }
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

    private static VerifyProgressAdapter? CreateVerifyProgress(IProgress<TransferProgress>? progress) =>
        progress is null ? null : new VerifyProgressAdapter(progress);

    private sealed class VerifyProgressAdapter(IProgress<TransferProgress> inner) : IProgress<double>
    {
        public void Report(double value) => inner.Report(new TransferProgress(
            Percentage: value,
            SpeedText: "Verifying...",
            RemainingTimeText: $"{Math.Round(value)}%"));
    }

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
        return new StepResult(StepOutcome.Failed, error, FailedRelativePaths: result.FailedRelativePaths);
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
            string target = ToExtendedPath(path);
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }
            else if (File.Exists(target))
            {
                File.Delete(target);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            _logger.LogWarning(ex, "Could not remove partial output {Path}", path);
        }
    }
}
