using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace EasyCopier.Features.TransferQueue.Models;

/// <summary>
/// Represents aggregated active-transfer progress and combined speed for a target removable drive.
/// </summary>
public sealed partial class DriveTransferSummary(string driveLetter) : ObservableObject
{
    /// <summary>Gets the target drive letter (e.g. "E:").</summary>
    public string DriveLetter { get; } = driveLetter;

    /// <summary>Gets or sets the number of currently queued or running queue batches for this drive.</summary>
    [ObservableProperty]
    public partial int ActiveCount { get; set; }

    /// <summary>Gets or sets the overall byte-weighted progress percentage (0-100).</summary>
    [ObservableProperty]
    public partial double OverallProgressPercentage { get; set; }

    /// <summary>Gets or sets the combined live speed across running batches in MB/s.</summary>
    [ObservableProperty]
    public partial double CombinedSpeedMBps { get; set; }

    /// <summary>Gets or sets the human-readable single-line drive progress summary.</summary>
    [ObservableProperty]
    public partial string SummaryText { get; set; } = string.Empty;

    /// <summary>
    /// Updates aggregated progress values and regenerates <see cref="SummaryText"/>.
    /// </summary>
    public void Update(int activeCount, double overallProgressPercentage, double combinedSpeedMBps)
    {
        ActiveCount = activeCount;
        OverallProgressPercentage = Math.Clamp(overallProgressPercentage, 0.0, 100.0);
        CombinedSpeedMBps = Math.Max(0.0, combinedSpeedMBps);

        string baseSummary = string.Create(
            CultureInfo.CurrentCulture,
            $"{DriveLetter} \u2022 {ActiveCount} active \u2022 {OverallProgressPercentage:0}%");

        SummaryText = CombinedSpeedMBps > 0.05
            ? string.Create(CultureInfo.CurrentCulture, $"{baseSummary} \u2022 {CombinedSpeedMBps:0.0} MB/s")
            : baseSummary;
    }
}

