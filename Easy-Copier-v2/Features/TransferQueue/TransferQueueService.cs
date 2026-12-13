using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Platform;
using EasyCopier.Shared.UI.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Service managing background asynchronous file transfer queues with per-drive channels,
/// sound alerts, toast notifications, and cross-slice <see cref="TransferBatchCompletedMessage"/> publishing.
/// </summary>
public sealed class TransferQueueService : ITransferQueueService, IDisposable
{
    private readonly record struct QueuedWorkItem(TransferQueueItem Item, long Generation);

    private readonly IFileTransferService _fileTransferService;
    private readonly ILogger<TransferQueueService> _logger;
    private readonly IDispatcherService _dispatcherService;
    private readonly ISettingsService _settingsService;
    private readonly IBatchNotificationService _batchNotificationService;
    private readonly IMessenger _messenger;
    private readonly ITransferQueuePersistenceService? _persistenceService;
    private readonly Channel<QueuedWorkItem> _channel = Channel.CreateUnbounded<QueuedWorkItem>();
    private readonly Channel<Func<Task>> _persistenceChannel = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<string, Channel<QueuedWorkItem>> _driveChannels = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sourceVolumeGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _settingsCacheLock = new();

    private AppSettings? _cachedSettings;
    private int _isDisposed;

    /// <inheritdoc />
    public ObservableCollection<TransferQueueItem> QueueItems { get; } = [];

    /// <inheritdoc />
    public event EventHandler<TransferQueueItem>? ItemCompleted;

    /// <inheritdoc />
    public event EventHandler<(string Title, string Message, bool IsSuccess)>? BatchCompleted;

    /// <summary>
    /// Initializes a new instance of the <see cref="TransferQueueService"/> class and starts background consumer tasks.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public TransferQueueService(
        IFileTransferService fileTransferService,
        ILogger<TransferQueueService> logger,
        IDispatcherService dispatcherService,
        ISettingsService settingsService,
        IBatchNotificationService batchNotificationService,
        IMessenger messenger,
        ITransferQueuePersistenceService? persistenceService = null)
    {
        ArgumentNullException.ThrowIfNull(fileTransferService);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(dispatcherService);
        ArgumentNullException.ThrowIfNull(settingsService);
        ArgumentNullException.ThrowIfNull(batchNotificationService);
        ArgumentNullException.ThrowIfNull(messenger);

        _fileTransferService = fileTransferService;
        _logger = logger;
        _dispatcherService = dispatcherService;
        _settingsService = settingsService;
        _batchNotificationService = batchNotificationService;
        _messenger = messenger;
        _persistenceService = persistenceService;

        _batchNotificationService.BatchCompleted += OnNotificationBatchCompleted;
        _messenger.Register<TransferQueueService, DriveConnectionChangedMessage>(this, static (recipient, message) => recipient.OnDriveConnectionChanged(message));
        _messenger.Register<TransferQueueService, SettingsChangedMessage>(this, static (recipient, _) =>
        {
            lock (recipient._settingsCacheLock)
            {
                recipient._cachedSettings = null;
            }
        });

        _ = Task.Run(ProcessQueueAsync);
        if (_persistenceService is not null)
        {
            _ = Task.Run(ProcessPersistenceQueueAsync);
        }
    }

    private void OnDriveConnectionChanged(DriveConnectionChangedMessage message)
    {
        if (message.IsConnected)
        {
            string driveRoot = NormalizeDriveKey(message.DriveLetter);
            if (!string.IsNullOrEmpty(driveRoot))
            {
                if (!driveRoot.EndsWith('\\', StringComparison.Ordinal))
                {
                    driveRoot += "\\";
                }

                _ = Task.Run(() => TransferBatchProcessor.RecoverOrphanedSwapArtifacts(driveRoot, _logger));
            }

            return;
        }

        string removedKey = NormalizeDriveKey(message.DriveLetter);
        RunOnUiThread(() =>
        {
            List<TransferQueueItem> affected =
            [
                .. QueueItems.Where(i => i.IsActive && NormalizeDriveKey(i.TargetDrive.DriveLetter) == removedKey)
            ];

            foreach (TransferQueueItem item in affected)
            {
                string reason = $"Drive {item.TargetDrive.DriveLetter} was removed";
                _logger.LogWarning("Drive {Drive} removed; aborting queue item {Id}", item.TargetDrive.DriveLetter, item.Id);

                if (item.Abort(reason))
                {
                    RemovePendingItemSafely(item.Id);
                    PublishBatchCompleted(item, outcome: null, cancelled: false, failureMessage: reason);
                    ItemCompleted?.Invoke(this, item);
                    _batchNotificationService.EvaluateAndNotifyBatchCompletion(item.TargetDrive.DriveLetter, QueueItems);
                }
            }
        });
    }

    private void OnNotificationBatchCompleted(object? sender, (string Title, string Message, bool IsSuccess) args)
    {
        BatchCompleted?.Invoke(sender, args);
    }

    /// <inheritdoc />
    public TransferQueueItem Enqueue(IReadOnlyList<TransferItem> items, RemovableDrive targetDrive, string destinationPath) =>
        Enqueue(items, targetDrive, destinationPath, default);

    /// <inheritdoc />
    public TransferQueueItem Enqueue(
        IReadOnlyList<TransferItem> items,
        RemovableDrive targetDrive,
        string destinationPath,
        TransferEnqueueOptions options)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(targetDrive);

        AppSettings settings = GetCachedSettings();
        int totalPrice = options.IsDryRun ? 0 : items.Sum(i => FormattingHelpers.CalculatePrice(i.Game.TotalBytes, settings));

        TransferQueueItem item = new(
            items,
            targetDrive,
            destinationPath,
            totalPrice,
            options.IsDryRun,
            options.VerificationModeOverride,
            showPrice: settings.EnablePricing && !options.IsDryRun,
            currencySymbol: settings.CurrencySymbol);

        QueueItems.Add(item);
        if (!options.IsDryRun)
        {
            PersistPendingItemSafely(item);
        }

        _ = _channel.Writer.TryWrite(new QueuedWorkItem(item, item.RunGeneration));

        _logger.LogInformation(
            "Enqueued {Mode}transfer of {Count} item(s) to {Drive} (queue depth: {Depth})",
            options.IsDryRun ? "dry-run " : string.Empty,
            items.Count,
            targetDrive.DriveLetter,
            QueueItems.Count);

        return item;
    }

    private AppSettings GetCachedSettings()
    {
        lock (_settingsCacheLock)
        {
            _cachedSettings ??= _settingsService.LoadSettingsSync();
            return _cachedSettings;
        }
    }

    /// <inheritdoc />
    public long GetReservedBytes(string driveLetter)
    {
        return QueueItems
            .Where(i => i.IsActive && !i.IsDryRun && string.Equals(i.TargetDrive.DriveLetter, driveLetter, StringComparison.OrdinalIgnoreCase))
            .Sum(i => i.TotalBytes);
    }

    /// <inheritdoc />
    public void ClearFinished()
    {
        List<TransferQueueItem> toRemove = [.. QueueItems.Where(i => !i.IsActive)];
        foreach (TransferQueueItem item in toRemove)
        {
            _ = QueueItems.Remove(item);
            item.Dispose();
        }
    }

    /// <inheritdoc />
    public void CancelItem(TransferQueueItem item)
    {
        if (item is null || !item.IsActive)
        {
            return;
        }

        _logger.LogInformation("User requested cancellation of queue item {Id} for drive {Drive}", item.Id, item.TargetDrive.DriveLetter);

        if (item.Cancel())
        {
            // Never started: no worker will report it, so record the cancellation here.
            _logger.LogInformation("Queue item {Id} was cancelled before starting.", item.Id);
            RemovePendingItemSafely(item.Id);
            PublishBatchCompleted(item, outcome: null, cancelled: true);
            ItemCompleted?.Invoke(this, item);
        }
    }

    /// <inheritdoc />
    public void RetryItem(TransferQueueItem item) => RetryItemCore(item, failedFilesOnly: false);

    /// <inheritdoc />
    public void RetryFailedFiles(TransferQueueItem item) => RetryItemCore(item, failedFilesOnly: true);

    private void RetryItemCore(TransferQueueItem item, bool failedFilesOnly)
    {
        if (item is null || !item.CanRetry)
        {
            return;
        }

        if (failedFilesOnly && !item.CanRetryFailedFilesOnly)
        {
            return;
        }

        string? root = Path.GetPathRoot(item.DestinationPath);
        if (!item.IsDryRun && !string.IsNullOrEmpty(root) && !Directory.Exists(root))
        {
            _logger.LogWarning("Cannot retry item {Id}: destination drive {Root} is not accessible", item.Id, root);
            RunOnUiThread(() =>
            {
                item.FinishRun(TransferQueueItemStatus.Failed, $"Target drive {item.TargetDrive.DriveLetter} is not connected");
            });
            return;
        }

        _logger.LogInformation(
            "Retrying queue item {Id} for drive {Drive} (failedFilesOnly={FailedFilesOnly})",
            item.Id,
            item.TargetDrive.DriveLetter,
            failedFilesOnly);

        RunOnUiThread(() =>
        {
            if (item.TryResetForRetry(failedFilesOnly, out long newGeneration))
            {
                if (!item.IsDryRun)
                {
                    PersistPendingItemSafely(item);
                }

                _ = _channel.Writer.TryWrite(new QueuedWorkItem(item, newGeneration));
            }
        });
    }

    private async Task ProcessQueueAsync()
    {
        await foreach (QueuedWorkItem workItem in _channel.Reader.ReadAllAsync())
        {
            string driveKey = NormalizeDriveKey(workItem.Item.TargetDrive.DriveLetter);
            Channel<QueuedWorkItem> driveChannel = _driveChannels.GetOrAdd(driveKey, key =>
            {
                Channel<QueuedWorkItem> channel = Channel.CreateUnbounded<QueuedWorkItem>();
                _ = Task.Run(() => ProcessDriveQueueAsync(key, channel));
                return channel;
            });

            _ = driveChannel.Writer.TryWrite(workItem);
        }
    }

    private async Task ProcessDriveQueueAsync(string driveKey, Channel<QueuedWorkItem> driveChannel)
    {
        await foreach (QueuedWorkItem workItem in driveChannel.Reader.ReadAllAsync())
        {
            await ProcessItemSafelyAsync(workItem);
        }

        _ = _driveChannels.TryRemove(driveKey, out _);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Worker boundary: an unexpected failure must fail only this item and never end the drive's consumer loop.")]
    private async Task ProcessItemSafelyAsync(QueuedWorkItem workItem)
    {
        TransferQueueItem item = workItem.Item;
        try
        {
            await ProcessItemAsync(workItem);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error while processing queue item {Id}", item.Id);
            RunOnUiThread(() =>
            {
                if (item.Status is TransferQueueItemStatus.Queued or TransferQueueItemStatus.InProgress)
                {
                    item.FinishRun(TransferQueueItemStatus.Failed, $"Transfer failed unexpectedly: {ex.Message}");
                }
            });
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Any failure of a single transfer is converted into a failed outcome for that item.")]
    private async Task ProcessItemAsync(QueuedWorkItem workItem)
    {
        TransferQueueItem item = workItem.Item;
        bool shouldAttemptStart = await RunOnUiThreadAsync(() =>
            item.Status == TransferQueueItemStatus.Queued
            && item.RunGeneration == workItem.Generation
            && !item.IsCancellationRequested).ConfigureAwait(false);

        if (!shouldAttemptStart)
        {
            _logger.LogInformation(
                "Queue item {Id} (generation {Generation}) is no longer waiting to run (current generation {CurrentGeneration}, status {Status}); skipping.",
                item.Id,
                workItem.Generation,
                item.RunGeneration,
                item.Status);
            return;
        }

        TransferOutcome? outcome = null;
        string? failureMessage = null;
        bool cancelledByException = false;
        bool started = false;
        List<SemaphoreSlim> acquiredVolumeGates = [];

        try
        {
            if (!item.IsDryRun)
            {
                acquiredVolumeGates = await AcquireSourceVolumeGatesAsync(item).ConfigureAwait(false);
            }

            started = await RunOnUiThreadAsync(() =>
            {
                if (!item.TryBeginRun(workItem.Generation))
                {
                    return false;
                }

                item.StatusMessage = item.IsDryRun
                    ? $"Simulating dry run to {item.TargetDrive.DriveLetter}..."
                    : $"Copying to {item.TargetDrive.DriveLetter}...";
                return true;
            }).ConfigureAwait(false);

            if (!started)
            {
                _logger.LogInformation(
                    "Queue item {Id} (generation {Generation}) was cancelled or stale before acquisition completed (current generation {CurrentGeneration}, status {Status}); skipping.",
                    item.Id,
                    workItem.Generation,
                    item.RunGeneration,
                    item.Status);
                return;
            }

            Progress<TransferProgress> progress = new(p => RunOnUiThread(() => item.ApplyProgress(p)));

            TransferRequest request = new(
                item.ItemsForRun,
                item.TargetDrive,
                item.DestinationPath,
                item.IsDryRun,
                item.VerificationModeOverride);
            outcome = await _fileTransferService.TransferGamesAsync(request, progress, item.CancellationToken);
        }
        catch (OperationCanceledException) when (!started)
        {
            return;
        }
        catch (OperationCanceledException)
        {
            cancelledByException = true;
        }
        catch (Exception ex)
        {
            if (!started)
            {
                _logger.LogError(ex, "Queue item failed before transfer began for {Drive}", item.TargetDrive.DriveLetter);
                return;
            }

            _logger.LogError(ex, "Queue item transfer failed for {Drive}", item.TargetDrive.DriveLetter);
            failureMessage = $"Transfer failed unexpectedly: {ex.Message}";
        }
        finally
        {
            for (int i = acquiredVolumeGates.Count - 1; i >= 0; i--)
            {
                _ = acquiredVolumeGates[i].Release();
            }
        }

        bool succeeded = outcome?.Success == true;
        string? abortReason = item.AbortReason;
        if (!succeeded && abortReason is not null)
        {
            failureMessage = abortReason;
        }

        bool cancelled = !succeeded && abortReason is null && (cancelledByException || outcome?.WasCancelled == true || item.IsCancellationRequested);

        if (!item.IsDryRun)
        {
            RemovePendingItemSafely(item.Id);
        }

        await RunOnUiThreadAsync(() =>
        {
            if (succeeded)
            {
                item.RecordRunFailures(null);
                item.FinishRun(TransferQueueItemStatus.Completed, outcome!.Message);
            }
            else if (cancelled)
            {
                item.RecordRunFailures(outcome?.ItemResults);
                item.FinishRun(TransferQueueItemStatus.Cancelled, "Transfer cancelled by user");
            }
            else
            {
                item.RecordRunFailures(outcome?.ItemResults);
                item.FinishRun(TransferQueueItemStatus.Failed, abortReason ?? outcome?.Message ?? failureMessage ?? "Transfer failed unexpectedly");
            }

            PublishBatchCompleted(item, outcome, cancelled, failureMessage);
            ItemCompleted?.Invoke(this, item);

            if (!item.IsDryRun)
            {
                _batchNotificationService.EvaluateAndNotifyBatchCompletion(item.TargetDrive.DriveLetter, QueueItems);
            }

            return true;
        }).ConfigureAwait(false);
    }

    private void PublishBatchCompleted(TransferQueueItem item, TransferOutcome? outcome, bool cancelled, string? failureMessage = null)
    {
        Guid batchId = Guid.TryParse(item.Id, out Guid parsedId) ? parsedId : Guid.NewGuid();
        string fallbackStatus = outcome?.Success == true ? "Completed" : cancelled ? "Cancelled" : "Failed";
        string fallbackError = outcome?.Message ?? failureMessage ?? (cancelled ? "Transfer cancelled by user" : "Transfer failed unexpectedly");

        IReadOnlyList<TransferCompletedItemDescriptor> descriptors = outcome?.ItemResults is { Count: > 0 } results
            ? results
            : item.Items.Select(t => new TransferCompletedItemDescriptor(
                t.Game.Name,
                t.Game.FolderPath,
                Path.Combine(item.DestinationPath, t.Game.Name),
                BytesTransferred: outcome?.Success == true ? t.Game.TotalBytes : 0,
                IsSuccess: outcome?.Success ?? false,
                Amount: 0,
                BatchAmount: 0,
                ErrorLog: fallbackError,
                SubFilesJson: string.Empty,
                Duration: outcome?.Duration ?? TimeSpan.Zero,
                StatusText: fallbackStatus,
                Timestamp: outcome?.CompletedAt ?? DateTime.Now)).ToList();

        // Items stopped by the system (not the user) are failures, not cancellations.
        if (item.AbortReason is { } abortReason)
        {
            descriptors = descriptors.Select(d => string.Equals(d.StatusText, "Cancelled", StringComparison.OrdinalIgnoreCase)
                ? d with { StatusText = "Failed", ErrorLog = abortReason }
                : d).ToList();
        }

        int successCount = descriptors.Count(d => d.IsSuccess && !string.Equals(d.StatusText, "Skipped", StringComparison.OrdinalIgnoreCase));
        int skippedCount = descriptors.Count(d => string.Equals(d.StatusText, "Skipped", StringComparison.OrdinalIgnoreCase));
        int failureCount = descriptors.Count(d => !d.IsSuccess && !string.Equals(d.StatusText, "Cancelled", StringComparison.OrdinalIgnoreCase));
        long bytesTransferred = outcome?.BytesTransferred ?? descriptors.Sum(d => d.BytesTransferred);

        _messenger.Send(new TransferBatchCompletedMessage(
            batchId,
            item.TargetDrive.DriveLetter,
            successCount,
            failureCount,
            bytesTransferred,
            outcome?.Duration ?? TimeSpan.Zero,
            item.TargetDrive.DriveLabel,
            descriptors,
            item.IsDryRun,
            skippedCount));
    }

    private async Task<List<SemaphoreSlim>> AcquireSourceVolumeGatesAsync(TransferQueueItem item)
    {
        string[] volumeKeys = item.Items
            .Select(t => Path.GetPathRoot(t.Game.FolderPath))
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => NormalizeDriveKey(r!))
            .Where(k => !string.IsNullOrEmpty(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (volumeKeys.Length == 0)
        {
            return [];
        }

        int maxConcurrentReads = Math.Clamp(GetCachedSettings().MaxConcurrentReadsPerSourceDrive, 1, 4);
        List<SemaphoreSlim> acquired = new(volumeKeys.Length);

        try
        {
            foreach (string key in volumeKeys)
            {
                SemaphoreSlim gate = _sourceVolumeGates.GetOrAdd(
                    key,
                    _ => new SemaphoreSlim(maxConcurrentReads, maxConcurrentReads));
                await gate.WaitAsync(item.CancellationToken).ConfigureAwait(false);
                acquired.Add(gate);
            }

            return acquired;
        }
        catch
        {
            for (int i = acquired.Count - 1; i >= 0; i--)
            {
                _ = acquired[i].Release();
            }

            throw;
        }
    }

    private static string NormalizeDriveKey(string driveLetter) =>
        (driveLetter ?? string.Empty).Trim().TrimEnd('\\').ToUpperInvariant();

    private void RunOnUiThread(Action action)
    {
        if (!_dispatcherService.HasThreadAccess)
        {
            _ = _dispatcherService.TryEnqueue(action);
        }
        else
        {
            action();
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The exception is forwarded to the awaiting caller through the TaskCompletionSource.")]
    private Task<T> RunOnUiThreadAsync<T>(Func<T> func)
    {
        if (_dispatcherService.HasThreadAccess)
        {
            return Task.FromResult(func());
        }

        TaskCompletionSource<T> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool queued = _dispatcherService.TryEnqueue(() =>
        {
            try
            {
                tcs.SetResult(func());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });

        if (!queued)
        {
            tcs.SetException(new InvalidOperationException("The UI dispatcher is not available."));
        }

        return tcs.Task;
    }

    internal Task FlushPersistenceAsync()
    {
        if (_persistenceService is null || Volatile.Read(ref _isDisposed) != 0)
        {
            return Task.CompletedTask;
        }

        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_persistenceChannel.Writer.TryWrite(() =>
            {
                _ = tcs.TrySetResult();
                return Task.CompletedTask;
            }))
        {
            _ = tcs.TrySetResult();
        }

        return tcs.Task;
    }

    private async Task ProcessPersistenceQueueAsync()
    {
        await foreach (Func<Task> work in _persistenceChannel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            await work().ConfigureAwait(false);
        }
    }

    private void PersistPendingItemSafely(TransferQueueItem item)
    {
        if (_persistenceService is null)
        {
            return;
        }

        _ = _persistenceChannel.Writer.TryWrite(async () =>
        {
            try
            {
                await _persistenceService.SavePendingItemAsync(item).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _logger.LogWarning(ex, "Could not persist pending queue item {Id}.", item.Id);
            }
        });
    }

    private void RemovePendingItemSafely(string queueItemId)
    {
        if (_persistenceService is null)
        {
            return;
        }

        _ = _persistenceChannel.Writer.TryWrite(async () =>
        {
            try
            {
                await _persistenceService.RemovePendingItemAsync(queueItemId).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _logger.LogWarning(ex, "Could not remove persisted queue item {Id}.", queueItemId);
            }
        });
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        _batchNotificationService.BatchCompleted -= OnNotificationBatchCompleted;
        _messenger.UnregisterAll(this);
        _ = _channel.Writer.TryComplete();
        _ = _persistenceChannel.Writer.TryComplete();
        foreach (Channel<QueuedWorkItem> driveChannel in _driveChannels.Values)
        {
            _ = driveChannel.Writer.TryComplete();
        }

        foreach (SemaphoreSlim gate in _sourceVolumeGates.Values)
        {
            gate.Dispose();
        }

        _sourceVolumeGates.Clear();
    }
}

