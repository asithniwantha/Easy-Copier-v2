namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Computes total byte size and file count statistics for source and destination paths.
/// </summary>
public interface IFolderStatsService
{
    /// <summary>
    /// Calculates the total byte size and total count of files contained within a specified file or directory path.
    /// </summary>
    Task<(long Size, int Count)> GetFolderStatsAsync(string path);
}

