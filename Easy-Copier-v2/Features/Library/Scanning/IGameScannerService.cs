using EasyCopier.Features.Shell.Contracts;

namespace EasyCopier.Features.Library.Scanning;

/// <summary>
/// Defines operations for scanning game and content directories, computing folder sizes, and locating metadata assets.
/// </summary>
public interface IGameScannerService
{
    /// <summary>
    /// Asynchronously scans specified source folders for items belonging to the given library category.
    /// <paramref name="onEntryScanned"/> is invoked as each item is found, potentially from several threads at once.
    /// </summary>
    Task<IReadOnlyList<GameEntry>> ScanLibraryAsync(
        IEnumerable<string> sourceFolders,
        LibraryCategory category,
        IProgress<string>? progress = null,
        string? videoExtensions = null,
        string? appFileExtensions = null,
        Action<GameEntry>? onEntryScanned = null,
        int? maxDegreeOfParallelism = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Asynchronously scans specific item paths (folders or files) belonging to the given category for incremental cache updates.
    /// </summary>
    Task<IReadOnlyList<GameEntry>> ScanItemsAsync(
        IEnumerable<string> itemPaths,
        LibraryCategory category,
        IProgress<string>? progress = null,
        string? videoExtensions = null,
        string? appFileExtensions = null,
        int? maxDegreeOfParallelism = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Calculates the total byte size and determines if any contained file exceeds the specified size limit.
    /// </summary>
    Task<(long TotalSize, bool HasLargeFiles)> GetFolderStatsAsync(
        string folderPath,
        long sizeLimit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Invalidates cached folder size statistics for specific paths, or all paths when <paramref name="paths"/> is <see langword="null"/>.
    /// </summary>
    void InvalidateStatsCache(IEnumerable<string>? paths = null) { }

    /// <summary>
    /// Locates a cover image file within a game folder if available.
    /// </summary>
    string? FindCoverImage(string gameFolderPath);

    /// <summary>
    /// Reads genre categories for a game from its local <c>categories.txt</c> file.
    /// </summary>
    IReadOnlyList<GameCategory> GetCategories(string gameFolderPath);
}

