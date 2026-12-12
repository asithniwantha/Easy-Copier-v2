using EasyCopier.Features.Library.Models;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;

namespace EasyCopier.Features.Library.Scanning;

/// <summary>
/// Defines high-level library scanning operations across configured source paths and duplicate detection.
/// </summary>
public interface ILibraryScannerService
{
    /// <summary>
    /// Asynchronously scans game, app, and film/TV source directories.
    /// <paramref name="onEntryScanned"/> is invoked as each item is found, potentially from several threads at once.
    /// </summary>
    Task<(IReadOnlyList<GameEntry> Games, IReadOnlyList<GameEntry> Apps, IReadOnlyList<GameEntry> TvAndFilms)> ScanCoreLibrariesAsync(
        AppSettings settings,
        IProgress<string>? progress = null,
        Action<GameEntry>? onEntryScanned = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Asynchronously scans specific changed or newly added item paths belonging to <paramref name="category"/>.
    /// </summary>
    Task<IReadOnlyList<GameEntry>> ScanItemsAsync(
        IEnumerable<string> itemPaths,
        LibraryCategory category,
        AppSettings settings,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Asynchronously scans all configured source directories (games, apps, film/TV, and OS images).
    /// </summary>
    Task<(IReadOnlyList<GameEntry> Games, IReadOnlyList<GameEntry> Apps, IReadOnlyList<GameEntry> TvAndFilms, IReadOnlyList<GameEntry> OsImages)> ScanAllLibrariesAsync(
        AppSettings settings,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Scans all source libraries and returns grouped duplicate item entries.
    /// </summary>
    Task<IReadOnlyList<DuplicateGroup>> GetDuplicateGroupsAsync(
        AppSettings settings,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Scans all source libraries and generates a formatted text report of duplicate items.
    /// </summary>
    Task<string> FindDuplicatesReportAsync(
        AppSettings settings,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Invalidates cached folder statistics for specific paths, or all paths when <paramref name="paths"/> is <see langword="null"/>.
    /// </summary>
    void InvalidateStatsCache(IEnumerable<string>? paths = null) { }
}

