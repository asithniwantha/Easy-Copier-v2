using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Models;
using EasyCopier.Shared.UI.Helpers;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Computes a fast whole-batch "will it fit" preflight summary for the active selection
/// against the selected removable drive and currently reserved queue capacity.
/// </summary>
public static class BatchPreflightEvaluator
{
    private const long TightFitThresholdBytes = 512L * 1024 * 1024;
    private const double TightFitFreeRatio = 0.05;

    /// <summary>
    /// Evaluates whether <paramref name="selectedEntries"/> fit on <paramref name="targetDrive"/>
    /// after accounting for <paramref name="queuedReservedBytes"/>.
    /// </summary>
    public static BatchPreflightSummary? Evaluate(
        IReadOnlyList<GameEntry> selectedEntries,
        RemovableDrive? targetDrive,
        long queuedReservedBytes)
    {
        ArgumentNullException.ThrowIfNull(selectedEntries);

        if (selectedEntries.Count == 0 || targetDrive is null)
        {
            return null;
        }

        long selectedBytes = selectedEntries.Sum(e => Math.Max(0, e.TotalBytes));
        long safeReserved = Math.Max(0, queuedReservedBytes);
        long totalRequired = selectedBytes + safeReserved;
        long remaining = targetDrive.FreeBytes - totalRequired;
        int fat32Oversized = targetDrive.IsFat32 ? selectedEntries.Count(e => e.HasLargeFiles) : 0;

        bool willFit = remaining >= 0 && fat32Oversized == 0;
        ValidationSeverity severity;
        if (!willFit)
        {
            severity = ValidationSeverity.Error;
        }
        else if (remaining < TightFitThresholdBytes
                 || (targetDrive.TotalBytes > 0 && (double)remaining / targetDrive.TotalBytes < TightFitFreeRatio))
        {
            severity = ValidationSeverity.Warning;
        }
        else
        {
            severity = ValidationSeverity.Success;
        }

        string summaryText;
        if (fat32Oversized > 0)
        {
            summaryText = $"Won't fit on FAT32 ({targetDrive.DriveLetter}): {fat32Oversized} item(s) exceed 4 GB file limit";
        }
        else if (remaining < 0)
        {
            summaryText = $"Won't fit on {targetDrive.DriveLetter}: short by {FormattingHelpers.FormatBytes(-remaining)} " +
                          $"(need {FormattingHelpers.FormatBytes(totalRequired)}, {FormattingHelpers.FormatBytes(targetDrive.FreeBytes)} free)";
        }
        else
        {
            summaryText = $"Fits on {targetDrive.DriveLetter}: {FormattingHelpers.FormatBytes(remaining)} free remaining after batch";
        }

        return new BatchPreflightSummary(
            selectedBytes,
            safeReserved,
            targetDrive.FreeBytes,
            remaining,
            fat32Oversized,
            willFit,
            severity,
            summaryText);
    }
}

