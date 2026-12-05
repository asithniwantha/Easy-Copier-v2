using System.Globalization;
using System.Text;
using EasyCopier.Features.Library.Models;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;

namespace EasyCopier.Features.Library.Scanning;

/// <summary>
/// Service coordinating overall scanning across configured source libraries and duplicate detection.
/// </summary>
public class LibraryScannerService : ILibraryScannerService
{
    private static readonly Task<IReadOnlyList<GameEntry>> EmptyScan = Task.FromResult<IReadOnlyList<GameEntry>>([]);

    private readonly IGameScannerService _gameScannerService;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryScannerService"/> class.
    /// </summary>
    public LibraryScannerService(IGameScannerService gameScannerService)
    {
        _gameScannerService = gameScannerService ?? throw new ArgumentNullException(nameof(gameScannerService));
    }

    /// <inheritdoc />
    public async Task<(IReadOnlyList<GameEntry> Games, IReadOnlyList<GameEntry> Apps, IReadOnlyList<GameEntry> TvAndFilms)> ScanCoreLibrariesAsync(
        AppSettings settings,
        IProgress<string>? progress = null,
        Action<GameEntry>? onEntryScanned = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        int? maxParallelism = settings.ScanParallelism > 0 ? settings.ScanParallelism : null;

        Task<IReadOnlyList<GameEntry>> gamesTask = settings.GameSourceFolders?.Count > 0
            ? _gameScannerService.ScanLibraryAsync(
                settings.GameSourceFolders,
                LibraryCategory.Game,
                progress,
                onEntryScanned: onEntryScanned,
                maxDegreeOfParallelism: maxParallelism,
                cancellationToken: cancellationToken)
            : EmptyScan;

        Task<IReadOnlyList<GameEntry>> appsTask = settings.AppSourceFolders?.Count > 0
            ? _gameScannerService.ScanLibraryAsync(
                settings.AppSourceFolders,
                LibraryCategory.App,
                progress,
                appFileExtensions: settings.AppFileExtensions,
                onEntryScanned: onEntryScanned,
                maxDegreeOfParallelism: maxParallelism,
                cancellationToken: cancellationToken)
            : EmptyScan;

        Task<IReadOnlyList<GameEntry>> tvAndFilmsTask = settings.TvAndFilmSourceFolders?.Count > 0
            ? _gameScannerService.ScanLibraryAsync(
                settings.TvAndFilmSourceFolders,
                LibraryCategory.TvAndFilm,
                progress,
                settings.VideoFileExtensions,
                onEntryScanned: onEntryScanned,
                maxDegreeOfParallelism: maxParallelism,
                cancellationToken: cancellationToken)
            : EmptyScan;

        // Categories are independent, so scan them concurrently instead of one after another.
        IReadOnlyList<GameEntry>[] results = await Task.WhenAll(gamesTask, appsTask, tvAndFilmsTask).ConfigureAwait(false);

        return (results[0], results[1], results[2]);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<GameEntry>> ScanItemsAsync(
        IEnumerable<string> itemPaths,
        LibraryCategory category,
        AppSettings settings,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(itemPaths);
        ArgumentNullException.ThrowIfNull(settings);

        int? maxParallelism = settings.ScanParallelism > 0 ? settings.ScanParallelism : null;
        return _gameScannerService.ScanItemsAsync(
            itemPaths,
            category,
            progress,
            videoExtensions: settings.VideoFileExtensions,
            appFileExtensions: settings.AppFileExtensions,
            maxDegreeOfParallelism: maxParallelism,
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public async Task<(IReadOnlyList<GameEntry> Games, IReadOnlyList<GameEntry> Apps, IReadOnlyList<GameEntry> TvAndFilms, IReadOnlyList<GameEntry> OsImages)> ScanAllLibrariesAsync(
        AppSettings settings,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        (IReadOnlyList<GameEntry> games, IReadOnlyList<GameEntry> apps, IReadOnlyList<GameEntry> tvAndFilms) =
            await ScanCoreLibrariesAsync(settings, progress, cancellationToken: cancellationToken).ConfigureAwait(false);

        List<GameEntry> allOsImages = [];
        if (settings.OsImageSourceFolders?.Count > 0)
        {
            int? maxParallelism = settings.ScanParallelism > 0 ? settings.ScanParallelism : null;
            IReadOnlyList<GameEntry> osImages = await _gameScannerService.ScanLibraryAsync(
                settings.OsImageSourceFolders,
                LibraryCategory.OsImage,
                progress,
                maxDegreeOfParallelism: maxParallelism,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            allOsImages.AddRange(osImages);
        }

        return (games, apps, tvAndFilms, allOsImages);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DuplicateGroup>> GetDuplicateGroupsAsync(
        AppSettings settings,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        (IReadOnlyList<GameEntry> games, IReadOnlyList<GameEntry> apps, IReadOnlyList<GameEntry> tvAndFilms, IReadOnlyList<GameEntry> osImages) =
            await ScanAllLibrariesAsync(settings, progress, cancellationToken).ConfigureAwait(false);

        List<GameEntry> allEntries = [.. games, .. apps, .. tvAndFilms, .. osImages];

        return allEntries
            .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => new DuplicateGroup(
                g.Key,
                g.Select(e => new DuplicateItemEntry(e.Name, e.FolderPath, e.Category, e.TotalBytes, e.DateCreated)).ToList()))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<string> FindDuplicatesReportAsync(
        AppSettings settings,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<DuplicateGroup> duplicates = await GetDuplicateGroupsAsync(settings, progress, cancellationToken).ConfigureAwait(false);

        if (duplicates.Count == 0)
        {
            return "No duplicates found across source libraries.";
        }

        StringBuilder reportBuilder = new();
        _ = reportBuilder.AppendLine(CultureInfo.InvariantCulture, $"Found {duplicates.Count} duplicated items:");
        _ = reportBuilder.AppendLine();

        foreach (DuplicateGroup group in duplicates)
        {
            _ = reportBuilder.AppendLine(CultureInfo.InvariantCulture, $"- {group.ItemName} ({group.Entries.Count} copies):");
            foreach (DuplicateItemEntry entry in group.Entries)
            {
                _ = reportBuilder.AppendLine(CultureInfo.InvariantCulture, $"  \u2022 [{entry.Category}] {entry.FolderPath}");
            }

            _ = reportBuilder.AppendLine();
        }

        _ = reportBuilder.AppendLine("Cleanup Recommendation: Consider deleting the duplicate folders shown above to save disk space.");
        return reportBuilder.ToString().TrimEnd();
    }
}

