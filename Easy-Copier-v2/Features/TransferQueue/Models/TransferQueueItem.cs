using System.Diagnostics;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.UI.Helpers;

namespace EasyCopier.Features.TransferQueue.Models;

/// <summary>
/// Specifies the execution status of an item or batch in the transfer queue.
/// </summary>
public enum TransferQueueItemStatus
{
    Queued,
    InProgress,
    Completed,
    Failed,
    Cancelled
}

/// <summary>
/// Represents a queued transfer job batch in the queue UI with progress monitoring and status tracking.
/// </summary>
public sealed partial class TransferQueueItem(
    IReadOnlyList<TransferItem> items,
    RemovableDrive targetDrive,
    string destinationPath,
    int totalPrice,
    bool isDryRun = false,
    CopyVerificationMode? verificationModeOverride = null,
    bool showPrice = true,
    string currencySymbol = "Rs.") : ObservableObject, IDisposable
{
    private readonly TransferSpeedHistory _speedHistory = new();
    private readonly Lock _stateLock = new();
    private long _speedClockOrigin = Stopwatch.GetTimestamp();
    private CancellationTokenSource _cancellationTokenSource = new();
    private IReadOnlyList<TransferItem>? _retryItemsOverride;
    private IReadOnlyList<TransferItem>? _failedItemsForRetry;
    private TransferQueueItemStatus _lockedStatus = TransferQueueItemStatus.Queued;
    private string? _lockedAbortReason;
    private long _runGeneration = 1;
    private bool _disposed;

    /// <summary>Gets the monotonic run generation incremented on every retry reset to reject stale dequeues.</summary>
    public long RunGeneration
    {
        get
        {
            lock (_stateLock)
            {
                return _runGeneration;
            }
        }
    }

    /// <summary>Gets the unique identifier for this queue item job.</summary>
    public string Id { get; } = Guid.NewGuid().ToString();

    /// <summary>Gets the list of transfer items included in this batch.</summary>
    public IReadOnlyList<TransferItem> Items { get; } = items;

    /// <summary>Gets the target drive destination details.</summary>
    public RemovableDrive TargetDrive { get; } = targetDrive;

    /// <summary>Gets the destination directory path on the target volume.</summary>
    public string DestinationPath { get; } = destinationPath;

    /// <summary>Gets the timestamp when this batch was added to the transfer queue.</summary>
    public DateTime EnqueuedAt { get; } = DateTime.Now;

    /// <summary>Gets the total byte size of all items in this transfer batch.</summary>
    public long TotalBytes { get; } = items.Sum(i => i.Game.TotalBytes);

    /// <summary>Gets the total calculated price for this batch transfer.</summary>
    public int TotalPrice { get; } = totalPrice;

    /// <summary>Gets a value indicating whether pricing should be displayed for this batch.</summary>
    public bool ShowPrice { get; } = showPrice;

    /// <summary>Gets the formatted price text with configured currency symbol.</summary>
    public string FormattedTotalPrice { get; } = showPrice
        ? FormattingHelpers.FormatPrice(totalPrice, new AppSettings { EnablePricing = true, CurrencySymbol = currencySymbol })
        : string.Empty;

    /// <summary>Gets a value indicating whether this queued transfer is a dry-run simulation.</summary>
    public bool IsDryRun { get; } = isDryRun;

    /// <summary>Gets the optional per-drive verification mode override applied to this queue item.</summary>
    public CopyVerificationMode? VerificationModeOverride { get; } = verificationModeOverride;

    /// <summary>Gets the cancellation token associated with this queue item transfer operation.</summary>
    public CancellationToken CancellationToken
    {
        get
        {
            lock (_stateLock)
            {
                return _disposed ? new CancellationToken(canceled: true) : _cancellationTokenSource.Token;
            }
        }
    }

    /// <summary>Gets a value indicating whether cancellation has been requested for the current run.</summary>
    public bool IsCancellationRequested => CancellationToken.IsCancellationRequested;

    /// <summary>
    /// Gets or sets the current execution status of the queue item.
    /// </summary>
    [ObservableProperty]
    public partial TransferQueueItemStatus Status { get; set; } = TransferQueueItemStatus.Queued;

    /// <summary>
    /// Gets or sets a user-visible message describing the current queue status or error reason.
    /// </summary>
    [ObservableProperty]
    public partial string StatusMessage { get; set; } = "Waiting in queue...";

    /// <summary>
    /// Gets or sets the overall completion percentage of the active transfer (0 to 100).
    /// </summary>
    [ObservableProperty]
    public partial double ProgressPercentage { get; set; }

    /// <summary>
    /// Gets or sets the formatted real-time transfer speed string (e.g. "25 MB/s").
    /// </summary>
    [ObservableProperty]
    public partial string SpeedText { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the current transfer speed in MB/s.
    /// </summary>
    [ObservableProperty]
    public partial double CurrentSpeedMBps { get; set; }

    /// <summary>
    /// Gets or sets the rolling history of speed samples (MB/s, oldest first) used by the speed graph.
    /// A new list instance is assigned on every update so bindings refresh.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlyList<double> SpeedSamples { get; set; } = [];

    /// <summary>
    /// Gets or sets the highest speed observed during this transfer, in MB/s.
    /// </summary>
    [ObservableProperty]
    public partial double PeakSpeedMBps { get; set; }

    /// <summary>
    /// Gets or sets the formatted estimated remaining transfer time string.
    /// </summary>
    [ObservableProperty]
    public partial string RemainingTimeText { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the timestamp when the transfer completed or failed.
    /// </summary>
    [ObservableProperty]
    public partial DateTime? CompletedAt { get; set; }

    /// <summary>Gets a summary text describing the items in the batch.</summary>
    public string ItemsSummary => Items.Count == 1 ? Items[0].Game.Name : $"{Items.Count} items";

    /// <summary>Gets the Segoe MDL2 Assets icon glyph matching the current transfer status.</summary>
    public string StatusGlyph => Status switch
    {
        TransferQueueItemStatus.Queued => "\uE823",
        TransferQueueItemStatus.InProgress => "\uE895",
        TransferQueueItemStatus.Completed => "\uE73E",
        TransferQueueItemStatus.Failed => "\uE783",
        TransferQueueItemStatus.Cancelled => "\uE711",
        _ => "\uE9CE"
    };

    /// <summary>Gets a short human-readable label for the current status.</summary>
    public string StatusLabel => Status switch
    {
        TransferQueueItemStatus.Queued => "Queued",
        TransferQueueItemStatus.InProgress => "Copying",
        TransferQueueItemStatus.Completed => "Completed",
        TransferQueueItemStatus.Failed => "Failed",
        TransferQueueItemStatus.Cancelled => "Cancelled",
        _ => string.Empty
    };

    /// <summary>Gets a value indicating whether this item is currently queued or in progress.</summary>
    public bool IsActive => Status is TransferQueueItemStatus.Queued or TransferQueueItemStatus.InProgress;

    /// <summary>Gets the current speed formatted for display (e.g. "42.5 MB/s").</summary>
    public string CurrentSpeedLabel => string.Create(CultureInfo.CurrentCulture, $"{CurrentSpeedMBps:0.0} MB/s");

    /// <summary>Gets a value indicating whether this item is currently being transferred.</summary>
    public bool IsInProgress => Status is TransferQueueItemStatus.InProgress;

    /// <summary>Gets or sets a value indicating whether the real-time speed graph is expanded on this queue card.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSpeedGraph))]
    public partial bool IsSpeedGraphExpanded { get; set; }

    /// <summary>Gets a value indicating whether the speed graph section should be displayed for this card.</summary>
    public bool ShowSpeedGraph => IsInProgress && IsSpeedGraphExpanded;

    /// <summary>Gets a value indicating whether this queue item ended in a user-cancelled state.</summary>
    public bool IsCancelled => Status == TransferQueueItemStatus.Cancelled;

    /// <summary>Gets the estimated number of bytes copied so far for confirmation prompts.</summary>
    public long EstimatedBytesCopied => (long)Math.Round(TotalBytes * (Math.Clamp(ProgressPercentage, 0.0, 100.0) / 100.0));

    /// <summary>Gets a value indicating whether this item can be retried (only when failed or cancelled).</summary>
    public bool CanRetry => Status is TransferQueueItemStatus.Failed or TransferQueueItemStatus.Cancelled;

    /// <summary>Gets a value indicating whether the previous run recorded specific failed items or sub-files that can be retried selectively.</summary>
    public bool HasFailedFilesForRetry { get; private set; }

    /// <summary>Gets a value indicating whether selective retry of failed items/files is available.</summary>
    public bool CanRetryFailedFilesOnly => CanRetry && HasFailedFilesForRetry;

    /// <summary>Gets the reason the run was aborted by the system (for example the drive was removed), or <see langword="null"/>.</summary>
    public string? AbortReason => Volatile.Read(ref _lockedAbortReason);

    /// <summary>Gets the items to execute for the next run (either all items or only failed files/items during selective retry).</summary>
    public IReadOnlyList<TransferItem> ItemsForRun
    {
        get
        {
            lock (_stateLock)
            {
                return _retryItemsOverride ?? Items;
            }
        }
    }

    /// <summary>
    /// Captures failed items and failed sub-file relative paths from the most recent batch run so the user can retry only failures.
    /// </summary>
    public void RecordRunFailures(IReadOnlyList<TransferCompletedItemDescriptor>? results)
    {
        List<TransferItem>? retrySubset = null;

        if (results is { Count: > 0 })
        {
            IReadOnlyList<TransferItem> currentItems = ItemsForRun;
            List<TransferItem> failedItems = [];
            bool hasSpecificSubFiles = false;

            foreach (TransferCompletedItemDescriptor descriptor in results)
            {
                if (descriptor.IsSuccess)
                {
                    continue;
                }

                TransferItem? matchingItem = currentItems.FirstOrDefault(i =>
                    (!string.IsNullOrEmpty(descriptor.SourcePath)
                     && string.Equals(i.Game.FolderPath, descriptor.SourcePath, StringComparison.OrdinalIgnoreCase))
                    || string.Equals(i.Game.Name, descriptor.ItemName, StringComparison.OrdinalIgnoreCase));

                if (matchingItem is null)
                {
                    continue;
                }

                if (descriptor.FailedRelativePaths is { Count: > 0 } failedPaths)
                {
                    hasSpecificSubFiles = true;
                    failedItems.Add(matchingItem with { OnlyRelativePaths = failedPaths });
                }
                else
                {
                    failedItems.Add(matchingItem);
                }
            }

            if (failedItems.Count > 0 && (hasSpecificSubFiles || failedItems.Count < Items.Count))
            {
                retrySubset = failedItems;
            }
        }

        bool hasFailedFiles;
        lock (_stateLock)
        {
            _failedItemsForRetry = retrySubset;
            hasFailedFiles = retrySubset is { Count: > 0 };
        }

        HasFailedFilesForRetry = hasFailedFiles;
        OnPropertyChanged(nameof(HasFailedFilesForRetry));
        OnPropertyChanged(nameof(CanRetryFailedFilesOnly));
    }

    /// <summary>
    /// Requests cancellation. A queued item is cancelled immediately; an in-progress item stays in progress
    /// (still reserving drive space) until the running transfer stops and the worker records the final status.
    /// </summary>
    /// <returns><see langword="true"/> when the item was cancelled before it started running.</returns>
    public bool Cancel()
    {
        bool cancelledBeforeStart = false;
        bool markCancelling = false;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return false;
            }

            if (_lockedStatus == TransferQueueItemStatus.Queued)
            {
                _cancellationTokenSource.Cancel();
                _lockedStatus = TransferQueueItemStatus.Cancelled;
                cancelledBeforeStart = true;
            }
            else if (_lockedStatus == TransferQueueItemStatus.InProgress && !_cancellationTokenSource.IsCancellationRequested)
            {
                _cancellationTokenSource.Cancel();
                markCancelling = true;
            }
        }

        if (cancelledBeforeStart)
        {
            Status = TransferQueueItemStatus.Cancelled;
            StatusMessage = "Transfer cancelled by user";
            CompletedAt = DateTime.Now;
        }
        else if (markCancelling)
        {
            StatusMessage = "Cancelling...";
        }

        return cancelledBeforeStart;
    }

    /// <summary>
    /// Stops the item because of a system condition rather than a user choice. The item ends as <see cref="TransferQueueItemStatus.Failed"/>
    /// with <paramref name="reason"/>; a running item first has to stop, which the worker then records.
    /// </summary>
    /// <returns><see langword="true"/> when the item was failed immediately because it had not started.</returns>
    public bool Abort(string reason)
    {
        bool failedBeforeStart = false;

        lock (_stateLock)
        {
            if (_disposed || _lockedStatus is not (TransferQueueItemStatus.Queued or TransferQueueItemStatus.InProgress))
            {
                return false;
            }

            Volatile.Write(ref _lockedAbortReason, reason);
            _cancellationTokenSource.Cancel();

            if (_lockedStatus == TransferQueueItemStatus.Queued)
            {
                _lockedStatus = TransferQueueItemStatus.Failed;
                failedBeforeStart = true;
            }
        }

        if (failedBeforeStart)
        {
            Status = TransferQueueItemStatus.Failed;
            StatusMessage = reason;
            CompletedAt = DateTime.Now;
            return true;
        }

        StatusMessage = $"{reason} - stopping...";
        return false;
    }

    /// <summary>Atomically moves a queued item to in-progress. Returns <see langword="false"/> for stale or duplicate dequeues.</summary>
    public bool TryBeginRun()
    {
        bool started;
        lock (_stateLock)
        {
            started = TryBeginRunLocked(_runGeneration);
        }

        if (started)
        {
            Status = TransferQueueItemStatus.InProgress;
        }

        return started;
    }

    /// <summary>
    /// Atomically moves a queued item to in-progress only when its current <see cref="RunGeneration"/> matches
    /// <paramref name="expectedGeneration"/>, rejecting stale entries left in a channel after Cancel→Retry.
    /// </summary>
    public bool TryBeginRun(long expectedGeneration)
    {
        bool started;
        lock (_stateLock)
        {
            started = TryBeginRunLocked(expectedGeneration);
        }

        if (started)
        {
            Status = TransferQueueItemStatus.InProgress;
        }

        return started;
    }

    private bool TryBeginRunLocked(long expectedGeneration)
    {
        if (_disposed
            || expectedGeneration != _runGeneration
            || _lockedStatus != TransferQueueItemStatus.Queued
            || _cancellationTokenSource.IsCancellationRequested)
        {
            return false;
        }

        _lockedStatus = TransferQueueItemStatus.InProgress;
        return true;
    }

    /// <summary>Applies an active batch progress update while this item is running, keeping progress monotonic.</summary>
    public void ApplyProgress(TransferProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);

        lock (_stateLock)
        {
            if (_disposed || _lockedStatus != TransferQueueItemStatus.InProgress)
            {
                return;
            }
        }

        double clamped = Math.Clamp(progress.Percentage, 0.0, 100.0);
        if (clamped >= ProgressPercentage)
        {
            ProgressPercentage = clamped;
        }

        SpeedText = progress.SpeedText;
        RemainingTimeText = progress.RemainingTimeText;

        if (progress.BytesPerSecond is { } bytesPerSecond)
        {
            RecordSpeed(bytesPerSecond);
        }
    }

    /// <summary>Records the final status of a run that was started with <see cref="TryBeginRun"/>.</summary>
    public void FinishRun(TransferQueueItemStatus finalStatus, string message)
    {
        lock (_stateLock)
        {
            _lockedStatus = finalStatus;
        }

        Status = finalStatus;
        StatusMessage = message;
        CompletedAt = DateTime.Now;
        CurrentSpeedMBps = 0;

        if (finalStatus == TransferQueueItemStatus.Completed)
        {
            ProgressPercentage = 100.0;
            SpeedText = string.Empty;
            RemainingTimeText = string.Empty;
        }
    }

    /// <summary>Records a current transfer rate sample for the speed graph. Call on the UI thread.</summary>
    /// <param name="bytesPerSecond">The current transfer rate in bytes per second.</param>
    public void RecordSpeed(double bytesPerSecond)
    {
        double mbps = TransferSpeedHistory.ToMBps(bytesPerSecond);
        CurrentSpeedMBps = mbps;

        if (_speedHistory.TryAdd(mbps, Stopwatch.GetElapsedTime(_speedClockOrigin)))
        {
            SpeedSamples = _speedHistory.Snapshot();
            PeakSpeedMBps = _speedHistory.PeakMBps;
        }
    }

    /// <summary>Clears the current speed and the graph history.</summary>
    public void ResetSpeedHistory()
    {
        _speedHistory.Clear();
        _speedClockOrigin = Stopwatch.GetTimestamp();
        CurrentSpeedMBps = 0;
        PeakSpeedMBps = 0;
        SpeedSamples = [];
    }

    /// <summary>
    /// Resets a failed or cancelled queue item to a fresh queued state with a renewed cancellation token.
    /// </summary>
    /// <returns><see langword="false"/> when the item is not in a retryable state (for example it is still running).</returns>
    public bool TryResetForRetry(bool failedFilesOnly = false) => TryResetForRetry(failedFilesOnly, out _);

    /// <summary>
    /// Resets a failed or cancelled queue item to a fresh queued state with a renewed cancellation token
    /// and outputs the incremented <see cref="RunGeneration"/>.
    /// </summary>
    /// <returns><see langword="false"/> when the item is not in a retryable state (for example it is still running).</returns>
    public bool TryResetForRetry(bool failedFilesOnly, out long newGeneration)
    {
        CancellationTokenSource previous;

        lock (_stateLock)
        {
            if (_disposed || _lockedStatus is not (TransferQueueItemStatus.Failed or TransferQueueItemStatus.Cancelled))
            {
                newGeneration = 0;
                return false;
            }

            if (failedFilesOnly)
            {
                if (_failedItemsForRetry is not { Count: > 0 })
                {
                    newGeneration = 0;
                    return false;
                }

                _retryItemsOverride = _failedItemsForRetry;
            }
            else
            {
                _retryItemsOverride = null;
            }

            previous = _cancellationTokenSource;
            _cancellationTokenSource = new CancellationTokenSource();
            _runGeneration++;
            newGeneration = _runGeneration;
            _lockedStatus = TransferQueueItemStatus.Queued;
            Volatile.Write(ref _lockedAbortReason, null);
        }

        Status = TransferQueueItemStatus.Queued;
        StatusMessage = failedFilesOnly ? "Retrying failed files..." : "Waiting in queue...";
        ProgressPercentage = 0;
        SpeedText = string.Empty;
        RemainingTimeText = string.Empty;
        ResetSpeedHistory();
        CompletedAt = null;

        previous.Dispose();
        return true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _cancellationTokenSource.Dispose();
    }

    partial void OnCurrentSpeedMBpsChanged(double value) => OnPropertyChanged(nameof(CurrentSpeedLabel));

    partial void OnStatusChanged(TransferQueueItemStatus value)
    {
        if (value != TransferQueueItemStatus.InProgress && IsSpeedGraphExpanded)
        {
            IsSpeedGraphExpanded = false;
        }

        OnPropertyChanged(nameof(StatusGlyph));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsInProgress));
        OnPropertyChanged(nameof(ShowSpeedGraph));
        OnPropertyChanged(nameof(IsCancelled));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(CanRetryFailedFilesOnly));
    }
}
