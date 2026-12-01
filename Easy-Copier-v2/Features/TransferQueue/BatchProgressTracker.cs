using System.Diagnostics;
using System.Globalization;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.UI.Helpers;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Tracks aggregate transfer percentage, speed, and ETA across every active item in a transfer batch.
/// </summary>
public sealed class BatchProgressTracker
{
    private const double MaxFormattableSeconds = 999d * 86_400d;
    private readonly IProgress<TransferProgress>? _outerProgress;
    private readonly Func<TimeSpan> _elapsedProvider;
    private readonly SlidingWindowSpeedCalculator _speedCalculator = new();
    private readonly long _totalWork;
    private readonly bool _useItemCountFallback;
    private long _completedWork;

    /// <summary>
    /// Initializes a new instance of the <see cref="BatchProgressTracker"/> class.
    /// </summary>
    public BatchProgressTracker(
        IProgress<TransferProgress>? outerProgress,
        IReadOnlyList<TransferItem> items,
        Func<TimeSpan>? elapsedProvider = null)
    {
        ArgumentNullException.ThrowIfNull(items);

        _outerProgress = outerProgress;
        if (elapsedProvider is not null)
        {
            _elapsedProvider = elapsedProvider;
        }
        else
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            _elapsedProvider = () => stopwatch.Elapsed;
        }

        long totalBytes = 0;
        long activeCount = 0;
        foreach (TransferItem item in items)
        {
            if (item.Action != CopyAction.Skip)
            {
                activeCount++;
                if (item.Game.TotalBytes > 0)
                {
                    totalBytes += item.Game.TotalBytes;
                }
            }
        }

        if (totalBytes > 0)
        {
            _totalWork = totalBytes;
            _useItemCountFallback = false;
        }
        else
        {
            _totalWork = activeCount;
            _useItemCountFallback = true;
        }
    }

    /// <summary>
    /// Formats a duration without wrapping days back onto a 24-hour clock.
    /// </summary>
    public static string FormatDuration(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return "00:00:00";
        }

        return duration.Days > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{duration.Days}d {duration.Hours:D2}:{duration.Minutes:D2}:{duration.Seconds:D2}")
            : string.Create(CultureInfo.InvariantCulture, $"{duration.Hours:D2}:{duration.Minutes:D2}:{duration.Seconds:D2}");
    }

    /// <summary>
    /// Formats an estimated remaining duration in seconds cleanly, avoiding overflow or 24-hour wrap-around.
    /// </summary>
    public static string FormatRemainingSeconds(double remainingSeconds)
    {
        if (double.IsNaN(remainingSeconds) || double.IsInfinity(remainingSeconds) || remainingSeconds < 0)
        {
            return "Calculating...";
        }

        if (remainingSeconds > MaxFormattableSeconds)
        {
            return "> 999d";
        }

        return FormatDuration(TimeSpan.FromSeconds(remainingSeconds));
    }

    /// <summary>
    /// Computes percentage, current speed, and ETA metrics from cumulative byte progress and elapsed time.
    /// </summary>
    public static TransferProgress ComputeProgressMetrics(
        long doneBytes,
        long totalBytes,
        TimeSpan elapsed,
        SlidingWindowSpeedCalculator speedCalculator,
        double? percentageOverride = null)
    {
        ArgumentNullException.ThrowIfNull(speedCalculator);

        double percentage = percentageOverride
            ?? (totalBytes > 0 ? Math.Clamp((double)doneBytes / totalBytes * 100.0, 0.0, 100.0) : 0.0);

        double elapsedSeconds = elapsed.TotalSeconds;
        if (elapsedSeconds <= 0)
        {
            return new TransferProgress(percentage, "Calculating...", "Calculating...");
        }

        double currentSpeed = speedCalculator.AddSample(elapsed, doneBytes);
        string speedText = FormattingHelpers.FormatBytes((long)currentSpeed) + "/s";
        string remainingTimeText = "Calculating...";

        double averageSpeed = doneBytes / elapsedSeconds;
        if (averageSpeed > 0 && totalBytes >= doneBytes)
        {
            remainingTimeText = FormatRemainingSeconds((totalBytes - doneBytes) / averageSpeed);
        }

        return new TransferProgress(percentage, speedText, remainingTimeText, currentSpeed);
    }

    /// <summary>
    /// Creates an item-scoped progress sink that translates per-item updates into aggregate batch progress and ETA.
    /// </summary>
    public IProgress<TransferProgress>? CreateItemProgress(TransferItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (_outerProgress is null || item.Action == CopyAction.Skip)
        {
            return null;
        }

        return new ItemProgressAdapter(this, GetItemWeight(item));
    }

    /// <summary>
    /// Marks <paramref name="item"/> finished within the batch so subsequent items start from its accumulated offset.
    /// </summary>
    public void CompleteItem(TransferItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (item.Action != CopyAction.Skip)
        {
            _completedWork = Math.Min(_totalWork, _completedWork + GetItemWeight(item));
        }
    }

    private long GetItemWeight(TransferItem item) =>
        _useItemCountFallback ? 1 : Math.Max(0, item.Game.TotalBytes);

    private void ReportItemProgress(long itemWeight, TransferProgress itemProgress)
    {
        if (_outerProgress is null || _totalWork <= 0)
        {
            return;
        }

        if (string.Equals(itemProgress.SpeedText, "Verifying...", StringComparison.Ordinal))
        {
            long verifiedDone = Math.Min(_totalWork, _completedWork + itemWeight);
            double batchPct = Math.Clamp((double)verifiedDone / _totalWork * 100.0, 0.0, 99.9);
            _outerProgress.Report(new TransferProgress(
                Percentage: batchPct,
                SpeedText: "Verifying...",
                RemainingTimeText: $"Verifying ({Math.Round(itemProgress.Percentage)}%)"));
            return;
        }

        double fraction = Math.Clamp(itemProgress.Percentage / 100.0, 0.0, 1.0);
        if (_useItemCountFallback)
        {
            double pct = Math.Clamp((_completedWork + fraction) / _totalWork * 100.0, 0.0, 100.0);
            _outerProgress.Report(itemProgress with { Percentage = pct });
            return;
        }

        long itemDone = (long)Math.Round(fraction * itemWeight);
        long batchDone = Math.Min(_totalWork, _completedWork + itemDone);

        TransferProgress aggregated = ComputeProgressMetrics(
            batchDone,
            _totalWork,
            _elapsedProvider(),
            _speedCalculator);
        _outerProgress.Report(aggregated);
    }

    private sealed class ItemProgressAdapter(BatchProgressTracker tracker, long itemWeight) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value)
        {
            ArgumentNullException.ThrowIfNull(value);
            tracker.ReportItemProgress(itemWeight, value);
        }
    }
}

/// <summary>
/// Headlessly testable state and progress calculations behind <see cref="FileOperationProgressSink"/>.
/// </summary>
public sealed class TransferOperationProgressState
{
    private const uint CopyEngineUserCancelled = 0x80270000;
    private readonly IProgress<TransferProgress>? _progress;
    private readonly long _totalBytes;
    private readonly CancellationToken _cancellationToken;
    private readonly Stopwatch _stopwatch = new();
    private readonly SlidingWindowSpeedCalculator _speedCalculator = new();
    private long _bytesTransferred;

    /// <summary>
    /// Initializes a new instance of the <see cref="TransferOperationProgressState"/> class.
    /// </summary>
    public TransferOperationProgressState(
        IProgress<TransferProgress>? progress,
        long totalBytes,
        CancellationToken cancellationToken = default)
    {
        _progress = progress;
        _totalBytes = totalBytes;
        _cancellationToken = cancellationToken;
    }

    /// <summary>Gets whether the elapsed operation timer is currently running.</summary>
    public bool IsRunning => _stopwatch.IsRunning;

    /// <summary>Starts the elapsed timer when the Shell begins operations.</summary>
    public uint StartOperations()
    {
        _stopwatch.Start();
        return 0;
    }

    /// <summary>
    /// Stops the elapsed timer without forcing 100% completion, because a single operation may be one item
    /// inside a larger batch or require post-copy verification.
    /// </summary>
    public uint FinishOperations()
    {
        _stopwatch.Stop();
        return 0;
    }

    /// <summary>Checks cancellation before copying an item.</summary>
    public uint CheckCancellation() =>
        _cancellationToken.IsCancellationRequested ? CopyEngineUserCancelled : 0;

    /// <summary>Reports progress for a Shell copy increment.</summary>
    public uint UpdateProgress(uint iWorkTotal, uint iWorkSoFar)
    {
        if (_cancellationToken.IsCancellationRequested)
        {
            return CopyEngineUserCancelled;
        }

        if (_progress is not null && iWorkTotal > 0 && _totalBytes > 0)
        {
            double fraction = Math.Clamp((double)iWorkSoFar / iWorkTotal, 0.0, 1.0);
            _bytesTransferred = (long)(fraction * _totalBytes);
            TransferProgress metrics = BatchProgressTracker.ComputeProgressMetrics(
                _bytesTransferred,
                _totalBytes,
                _stopwatch.Elapsed,
                _speedCalculator,
                percentageOverride: fraction * 100.0);
            _progress.Report(metrics);
        }

        return 0;
    }
}

