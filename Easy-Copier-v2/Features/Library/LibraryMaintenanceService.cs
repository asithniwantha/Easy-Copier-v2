using EasyCopier.Features.Library.Scanning;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Platform;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.Library;

/// <summary>
/// Implements library cache garbage collection decoupled behind <see cref="ILibraryMaintenanceService"/>.
/// </summary>
public sealed class LibraryMaintenanceService : ILibraryMaintenanceService
{
    private readonly ILibraryCatalogService _catalogService;
    private readonly ISettingsService _settingsService;
    private readonly ILogger<LibraryMaintenanceService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryMaintenanceService"/> class.
    /// </summary>
    public LibraryMaintenanceService(
        ILibraryCatalogService catalogService,
        ISettingsService settingsService,
        ILogger<LibraryMaintenanceService> logger)
    {
        ArgumentNullException.ThrowIfNull(catalogService);
        ArgumentNullException.ThrowIfNull(settingsService);
        ArgumentNullException.ThrowIfNull(logger);

        _catalogService = catalogService;
        _settingsService = settingsService;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<LibraryCacheCleanupResult> CleanOrphanedCachesAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<GameEntry> snapshot = _catalogService.GetCachedCoreSnapshot();
        List<string> validEntryPaths = snapshot.Select(e => e.FolderPath).ToList();
        List<string> validThumbs = snapshot
            .Where(e => !string.IsNullOrWhiteSpace(e.CoverImagePath))
            .Select(e => e.CoverImagePath!)
            .ToList();

        AppSettings settings = await _settingsService.LoadSettingsAsync().ConfigureAwait(false);
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool hasConfiguredFolders = settings.GameSourceFolders.Count > 0
                || settings.AppSourceFolders.Count > 0
                || settings.TvAndFilmSourceFolders.Count > 0;
            if (validEntryPaths.Count == 0 && hasConfiguredFolders)
            {
                // Avoid deleting valid caches before the initial library scan populates the catalog.
                return default;
            }

            return GameMetadataStorage.CleanOrphanedCaches(validEntryPaths, validThumbs, logger: _logger);
        }, cancellationToken).ConfigureAwait(false);
    }
}
