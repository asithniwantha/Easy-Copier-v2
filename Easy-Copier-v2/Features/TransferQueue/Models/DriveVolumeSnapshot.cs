namespace EasyCopier.Features.TransferQueue.Models;

/// <summary>
/// Represents a lightweight logical drive volume snapshot inspected during drive discovery.
/// </summary>
public sealed record DriveVolumeSnapshot(
    string Name,
    DriveType DriveType,
    bool IsReady,
    string VolumeLabel,
    string DriveFormat,
    long TotalSize,
    long AvailableFreeSpace);

