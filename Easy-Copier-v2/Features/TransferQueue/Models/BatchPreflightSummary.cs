using EasyCopier.Shared.Models;

namespace EasyCopier.Features.TransferQueue.Models;

/// <summary>
/// Represents the real-time whole-batch capacity and compatibility preflight summary
/// for the currently selected items against the target drive.
/// </summary>
public sealed record BatchPreflightSummary(
    long SelectedBytes,
    long QueuedReservedBytes,
    long DriveFreeBytes,
    long RemainingBytesAfterBatch,
    int Fat32OversizedCount,
    bool WillFit,
    ValidationSeverity Severity,
    string SummaryText);

