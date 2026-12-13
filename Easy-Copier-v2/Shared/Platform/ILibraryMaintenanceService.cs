namespace EasyCopier.Shared.Platform;

/// <summary>
/// Summary of orphaned metadata folders and cached thumbnail files removed during maintenance cleanup.
/// </summary>
public readonly record struct LibraryCacheCleanupResult(
    int DeletedMetadataFolders,
    int DeletedThumbnailFiles,
    long ReclaimedBytes);

/// <summary>
/// Provides maintenance operations (such as orphaned metadata/thumbnail garbage collection)
/// consumable from Settings without coupling directly to the Library feature slice.
/// </summary>
public interface ILibraryMaintenanceService
{
    /// <summary>
    /// Removes orphaned metadata directories and stale extracted thumbnails that no longer match active library items.
    /// </summary>
    Task<LibraryCacheCleanupResult> CleanOrphanedCachesAsync(CancellationToken cancellationToken = default);
}

internal sealed class NoOpLibraryMaintenanceService : ILibraryMaintenanceService
{
    public Task<LibraryCacheCleanupResult> CleanOrphanedCachesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(default(LibraryCacheCleanupResult));
}

