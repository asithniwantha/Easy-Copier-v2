using System.Globalization;
using EasyCopier.Shared.UI.Helpers;

namespace EasyCopier.Features.History.Models;

/// <summary>
/// Represents the tri-fold completion state of a transfer history entry.
/// </summary>
public enum TransferStatus
{
    /// <summary>The item was copied and verified successfully.</summary>
    Completed,

    /// <summary>The transfer encountered an error or verification failure.</summary>
    Failed,

    /// <summary>The item was skipped (for example due to a destination conflict choice).</summary>
    Skipped,

    /// <summary>The user cancelled the transfer before this item finished.</summary>
    Cancelled
}

/// <summary>
/// Specifies the column used to sort transfer history records.
/// </summary>
public enum HistorySortColumn
{
    Timestamp,
    GameName,
    Status,
    BytesTransferred,
    Amount,
    DurationMs
}

/// <summary>
/// Represents a persistent database history entry recording a completed transfer.
/// </summary>
public sealed record CopyHistoryRecord(
    int Id,
    DateTime Timestamp,
    string GameName,
    string TargetDriveLetter,
    string TargetDriveLabel,
    long BytesTransferred,
    bool IsSuccess,
    int Amount,
    string SourcePath = "",
    string DestinationPath = "",
    string ErrorLog = "",
    string SubFilesJson = "",
    long DurationMs = 0,
    string StatusText = "")
{
    /// <summary>Gets or sets the total batch price amount for grouped transfer operations.</summary>
    public int BatchAmount { get; set; }

    /// <summary>Gets the formatted human-readable byte size string.</summary>
    public string FormattedSize => FormattingHelpers.FormatBytes(BytesTransferred);

    /// <summary>Gets the formatted timestamp string in local time for single-line table rows.</summary>
    public string FormattedTimestamp => ToDisplayLocalTime(Timestamp).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static DateTime ToDisplayLocalTime(DateTime timestamp) => timestamp.Kind switch
    {
        DateTimeKind.Utc => timestamp.ToLocalTime(),
        DateTimeKind.Local => timestamp,
        _ => DateTime.SpecifyKind(timestamp, DateTimeKind.Local)
    };

    /// <summary>Gets the transfer duration derived from <see cref="DurationMs"/>.</summary>
    public TimeSpan Duration => TimeSpan.FromMilliseconds(Math.Max(0, DurationMs));

    /// <summary>Gets the formatted transfer duration string (e.g., <c>01:24</c> or <c>1:02:15</c>).</summary>
    public string FormattedDuration
    {
        get
        {
            if (DurationMs <= 0)
            {
                return "\u2014";
            }

            TimeSpan duration = Duration;
            return duration.TotalHours >= 1.0
                ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:mm\\:ss}", (int)duration.TotalHours, duration)
                : duration.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Gets the normalized tri-fold status for this transfer record.</summary>
    public TransferStatus Status => StatusText.Trim().ToUpperInvariant() switch
    {
        "SKIPPED" => TransferStatus.Skipped,
        "CANCELLED" => TransferStatus.Cancelled,
        "FAILED" => TransferStatus.Failed,
        "COMPLETED" => TransferStatus.Completed,
        _ => IsSuccess ? TransferStatus.Completed : TransferStatus.Failed
    };

    /// <summary>Gets the tri-fold status label.</summary>
    public string DisplayStatusText => Status.ToString();

    /// <summary>Gets a value indicating whether the transfer completed successfully.</summary>
    public bool IsCompletedStatus => Status == TransferStatus.Completed;

    /// <summary>Gets a value indicating whether the transfer failed.</summary>
    public bool IsFailedStatus => Status == TransferStatus.Failed;

    /// <summary>Gets a value indicating whether the transfer was skipped.</summary>
    public bool IsSkippedStatus => Status == TransferStatus.Skipped;

    /// <summary>Gets a value indicating whether the transfer was cancelled by the user.</summary>
    public bool IsCancelledStatus => Status == TransferStatus.Cancelled;

    /// <summary>Gets a value indicating whether a source path was recorded.</summary>
    public bool HasSourcePath => !string.IsNullOrWhiteSpace(SourcePath);

    /// <summary>Gets a value indicating whether a destination path was recorded.</summary>
    public bool HasDestinationPath => !string.IsNullOrWhiteSpace(DestinationPath);

    /// <summary>Gets a value indicating whether either a source or destination path was recorded.</summary>
    public bool HasAnyPath => HasSourcePath || HasDestinationPath;

    /// <summary>Gets the preferred path to copy or open (destination first, falling back to source).</summary>
    public string PreferredPath => HasDestinationPath ? DestinationPath : SourcePath;

    /// <summary>Gets an accessible summary string for screen readers describing this row.</summary>
    public string AccessibleRowSummary =>
        $"{GameName}, {DisplayStatusText}, {FormattedSize}, {FormattedTimestamp}, {TargetDriveLetter} {TargetDriveLabel}".Trim();
}

/// <summary>
/// Represents aggregated summary statistics calculated for a subset of copy history records.
/// </summary>
public sealed record HistoryStats(
    int TotalItems,
    int SuccessfulItems,
    long TotalBytes,
    int TotalAmount,
    string SuccessRate);

/// <summary>
/// Represents aggregated totals for a single reporting period (day or week).
/// </summary>
public sealed record PeriodTotal(
    string Label,
    int TotalItems,
    int FailedItems,
    long TotalBytes,
    double BarRatio)
{
    /// <summary>Gets the failure rate percentage (0 to 100) for the period.</summary>
    public double FailureRate => TotalItems == 0 ? 0 : (double)FailedItems / TotalItems * 100;

    /// <summary>Gets the bar height in device-independent pixels for chart rendering.</summary>
    public double BarHeight => Math.Max(2, BarRatio * 120);

    /// <summary>Gets the formatted human-readable byte size for this period.</summary>
    public string FormattedSize => FormattingHelpers.FormatBytes(TotalBytes);

    /// <summary>Gets the tooltip text containing the period label and transfer metrics.</summary>
    public string TooltipText => $"{Label}: {TotalItems} transfer(s), {FormattedSize}, {FailedItems} failed";

    /// <summary>Gets an accessible name describing the chart bar metrics for screen readers.</summary>
    public string AccessibleSummary => $"{Label}: {TotalItems} transfers, {FormattedSize}, {FailedItems} failed";
}

/// <summary>
/// Represents an item ranked by the number of times it was copied.
/// </summary>
public sealed record TopCopiedItem(string Name, int CopyCount, long TotalBytes);

/// <summary>
/// Represents dashboard reporting data for a time range.
/// </summary>
public sealed record DashboardStats(
    IReadOnlyList<PeriodTotal> DailyTotals,
    IReadOnlyList<PeriodTotal> WeeklyTotals,
    IReadOnlyList<TopCopiedItem> TopItems,
    double OverallFailureRate);

/// <summary>
/// Represents a paginated query result containing a slice of items and total count metadata.
/// </summary>
public sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    int TotalCount,
    int Page,
    int PageSize)
{
    /// <summary>Gets the total number of pages available.</summary>
    public int TotalPages => PageSize > 0 ? (int)Math.Ceiling((double)TotalCount / PageSize) : 0;

    /// <summary>Gets a value indicating whether there is a subsequent page.</summary>
    public bool HasNextPage => Page < TotalPages;

    /// <summary>Gets a value indicating whether there is a preceding page.</summary>
    public bool HasPreviousPage => Page > 1;
}
