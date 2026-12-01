using System.Security;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Calculates file counts and total sizes for files and directory trees.
/// </summary>
public sealed class FolderStatsService : IFolderStatsService
{
    private readonly ILogger<FolderStatsService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="FolderStatsService"/> class.
    /// </summary>
    public FolderStatsService(ILogger<FolderStatsService> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <inheritdoc />
    public Task<(long Size, int Count)> GetFolderStatsAsync(string path)
    {
        return Task.Run(() =>
        {
            if (string.IsNullOrEmpty(path))
            {
                return (0L, 0);
            }

            try
            {
                if (File.Exists(path))
                {
                    return (new FileInfo(path).Length, 1);
                }

                if (Directory.Exists(path))
                {
                    DirectoryInfo dirInfo = new(path);
                    long size = 0;
                    int count = 0;

                    foreach (FileInfo file in dirInfo.EnumerateFiles("*", SearchOption.AllDirectories))
                    {
                        size += file.Length;
                        count++;
                    }

                    return (size, count);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
            {
                _logger.LogWarning(ex, "Failed to calculate stats for {Path}", path);
            }

            return (0L, 0);
        });
    }
}

