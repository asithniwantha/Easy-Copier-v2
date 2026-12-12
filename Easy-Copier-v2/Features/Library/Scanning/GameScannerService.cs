using System.Collections.Concurrent;
using System.Security;
using System.Text.Json;
using EasyCopier.Features.Shell.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.Library.Scanning;

/// <summary>
/// Service that scans local drives and network shares for games, media files, and application directories.
/// </summary>
public class GameScannerService : IGameScannerService
{
    private const long Fat32MaxFileSizeBytes = 4_294_967_295L;
    private const string StatsCacheFileName = "folder_stats_cache.json";

    private static readonly string[] CoverImageFileNames = ["cover.jpg", "cover.png", "cover.jpeg", "folder.jpg", "folder.png"];
    private static readonly char[] ExtensionSeparators = [',', ';', ' '];
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private sealed record CachedFolderStats(
        DateTime LastModifiedUtc,
        long TotalSize,
        long MaxFileSizeBytes,
        int TopLevelEntryCount = -1,
        DateTime TopLevelLatestWriteUtc = default,
        long TopLevelBytes = -1);

    private readonly ILogger<GameScannerService> _logger;
    private readonly IThumbnailService _thumbnailService;
    private readonly string? _customStatsCacheFilePath;
    private readonly string? _customMetadataRootPath;
    private readonly ConcurrentDictionary<string, CachedFolderStats> _folderStatsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _statsIoLock = new();
    private int _statsLoaded;
    private int _statsDirty;
    private int _activeScanDepth;

    /// <summary>
    /// Initializes a new instance of the <see cref="GameScannerService"/> class.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public GameScannerService(ILogger<GameScannerService> logger, IThumbnailService thumbnailService)
        : this(logger, thumbnailService, null, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="GameScannerService"/> class with custom cache root paths (used in tests).
    /// </summary>
    public GameScannerService(
        ILogger<GameScannerService> logger,
        IThumbnailService thumbnailService,
        string? customStatsCacheFilePath,
        string? customMetadataRootPath = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _thumbnailService = thumbnailService ?? throw new ArgumentNullException(nameof(thumbnailService));
        _customStatsCacheFilePath = customStatsCacheFilePath;
        _customMetadataRootPath = customMetadataRootPath;
    }

    /// <summary>
    /// Resolves the concurrency limit for library scans from configured settings or hardware defaults.
    /// </summary>
    public static int ResolveParallelism(int? configuredParallelism) =>
        configuredParallelism is > 0
            ? Math.Clamp(configuredParallelism.Value, 1, 32)
            : Math.Clamp(Environment.ProcessorCount, 2, 6);

    private static string GetCategoryLabel(LibraryCategory category) => category switch
    {
        LibraryCategory.App => "app",
        LibraryCategory.TvAndFilm => "film/tv",
        LibraryCategory.OsImage => "OS image",
        _ => "game"
    };

    internal static bool IsExcludedFolder(string folderPath)
    {
        try
        {
            string folderName = Path.GetFileName(folderPath).TrimEnd();

            if ((folderName.Length > 0 && folderName[0] == '$')
                || string.Equals(folderName, "recyclebin", StringComparison.OrdinalIgnoreCase)
                || string.Equals(folderName, "System Volume Information", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            DirectoryInfo dirInfo = new(folderPath);
            return dirInfo.Exists && (dirInfo.Attributes & FileAttributes.System) == FileAttributes.System;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException or NotSupportedException)
        {
            return true;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GameEntry>> ScanLibraryAsync(
        IEnumerable<string> sourceFolders,
        LibraryCategory category,
        IProgress<string>? progress = null,
        string? videoExtensions = null,
        string? appFileExtensions = null,
        Action<GameEntry>? onEntryScanned = null,
        int? maxDegreeOfParallelism = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceFolders);

        EnsureStatsCacheLoaded();
        _ = Interlocked.Increment(ref _activeScanDepth);
        try
        {
            List<GameEntry> entries = [];
            HashSet<string> processedPaths = new(StringComparer.OrdinalIgnoreCase);
            string categoryLabel = GetCategoryLabel(category);
            int parallelism = ResolveParallelism(maxDegreeOfParallelism);

            foreach (string sourceFolder in sourceFolders)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (!Directory.Exists(sourceFolder))
                {
                    _logger.LogWarning("Source folder does not exist: {Path}", sourceFolder);
                    progress?.Report($"Skipping inaccessible: {sourceFolder}");
                    continue;
                }

                try
                {
                    progress?.Report($"Scanning: {sourceFolder}");

                    string[] initialSubdirectories = await Task.Run(
                        () => Directory.GetDirectories(sourceFolder, "*", SearchOption.TopDirectoryOnly),
                        cancellationToken).ConfigureAwait(false);

                    if ((category == LibraryCategory.TvAndFilm && !string.IsNullOrWhiteSpace(videoExtensions)) ||
                        (category == LibraryCategory.App && !string.IsNullOrWhiteSpace(appFileExtensions)) ||
                        category == LibraryCategory.OsImage)
                    {
                        List<string> extList = category switch
                        {
                            LibraryCategory.TvAndFilm => ParseExtensionList(videoExtensions),
                            LibraryCategory.App => ParseExtensionList(appFileExtensions),
                            _ => [".iso", ".img"]
                        };

                        try
                        {
                            string[] files = await Task.Run(
                                () => Directory.GetFiles(sourceFolder, "*.*", SearchOption.TopDirectoryOnly),
                                cancellationToken).ConfigureAwait(false);

                            List<string> uniqueFiles = [];
                            foreach (string file in files)
                            {
                                if (extList.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)
                                    && processedPaths.Add(file))
                                {
                                    uniqueFiles.Add(file);
                                }
                            }

                            if (uniqueFiles.Count > 0)
                            {
                                IReadOnlyList<GameEntry> fileEntries = await ScanRootFilesInParallelAsync(
                                    uniqueFiles,
                                    category,
                                    progress,
                                    onEntryScanned,
                                    parallelism,
                                    cancellationToken).ConfigureAwait(false);
                                entries.AddRange(fileEntries);
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
                        {
                            _logger.LogWarning(ex, "Error scanning root files in {Path}", sourceFolder);
                        }
                    }

                    if (category != LibraryCategory.OsImage)
                    {
                        List<string> foldersToProcess = await ExpandCollectionFoldersAsync(initialSubdirectories, cancellationToken).ConfigureAwait(false);

                        List<string> uniqueFolders = [];
                        foreach (string itemFolder in foldersToProcess)
                        {
                            if (processedPaths.Add(itemFolder))
                            {
                                uniqueFolders.Add(itemFolder);
                            }
                            else
                            {
                                _logger.LogDebug("Duplicate {Category} folder ignored: {Path}", categoryLabel, itemFolder);
                            }
                        }

                        IReadOnlyList<GameEntry> folderEntries = await ScanFoldersInParallelAsync(
                            uniqueFolders,
                            category,
                            categoryLabel,
                            videoExtensions,
                            progress,
                            onEntryScanned,
                            parallelism,
                            bypassStatsCache: false,
                            cancellationToken).ConfigureAwait(false);
                        entries.AddRange(folderEntries);
                    }
                }
                catch (UnauthorizedAccessException ex)
                {
                    _logger.LogWarning(ex, "Access denied to source folder: {Path}", sourceFolder);
                    progress?.Report($"Access denied: {sourceFolder}");
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or SecurityException)
                {
                    _logger.LogError(ex, "Error scanning source folder: {Path}", sourceFolder);
                    progress?.Report($"Error scanning: {sourceFolder}");
                }
            }

            progress?.Report($"Scan complete: {entries.Count} {categoryLabel}(s) found");
            return entries;
        }
        finally
        {
            if (Interlocked.Decrement(ref _activeScanDepth) == 0)
            {
                PersistStatsCacheIfDirty();
            }
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GameEntry>> ScanItemsAsync(
        IEnumerable<string> itemPaths,
        LibraryCategory category,
        IProgress<string>? progress = null,
        string? videoExtensions = null,
        string? appFileExtensions = null,
        int? maxDegreeOfParallelism = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(itemPaths);

        EnsureStatsCacheLoaded();
        _ = Interlocked.Increment(ref _activeScanDepth);
        try
        {
            List<GameEntry> entries = [];
            List<string> singleFiles = [];
            List<string> directories = [];
            HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
            string categoryLabel = GetCategoryLabel(category);
            int parallelism = ResolveParallelism(maxDegreeOfParallelism);

            List<string> allowedExtensions = category switch
            {
                LibraryCategory.TvAndFilm when !string.IsNullOrWhiteSpace(videoExtensions) => ParseExtensionList(videoExtensions),
                LibraryCategory.App when !string.IsNullOrWhiteSpace(appFileExtensions) => ParseExtensionList(appFileExtensions),
                LibraryCategory.OsImage => [".iso", ".img"],
                _ => []
            };

            foreach (string rawPath in itemPaths)
            {
                if (cancellationToken.IsCancellationRequested || string.IsNullOrWhiteSpace(rawPath) || !seen.Add(rawPath))
                {
                    continue;
                }

                if (File.Exists(rawPath))
                {
                    if (allowedExtensions.Count == 0 || allowedExtensions.Contains(Path.GetExtension(rawPath), StringComparer.OrdinalIgnoreCase))
                    {
                        singleFiles.Add(rawPath);
                    }
                }
                else if (Directory.Exists(rawPath) && category != LibraryCategory.OsImage && !IsExcludedFolder(rawPath))
                {
                    directories.Add(rawPath);
                }
            }

            if (singleFiles.Count > 0)
            {
                IReadOnlyList<GameEntry> fileEntries = await ScanRootFilesInParallelAsync(
                    singleFiles,
                    category,
                    progress,
                    onEntryScanned: null,
                    parallelism,
                    cancellationToken).ConfigureAwait(false);
                entries.AddRange(fileEntries);
            }

            if (directories.Count > 0)
            {
                IReadOnlyList<GameEntry> scannedFolders = await ScanFoldersInParallelAsync(
                    directories,
                    category,
                    categoryLabel,
                    videoExtensions,
                    progress,
                    onEntryScanned: null,
                    parallelism,
                    bypassStatsCache: true,
                    cancellationToken).ConfigureAwait(false);
                entries.AddRange(scannedFolders);
            }

            return entries;
        }
        finally
        {
            if (Interlocked.Decrement(ref _activeScanDepth) == 0)
            {
                PersistStatsCacheIfDirty();
            }
        }
    }

    private async Task<IReadOnlyList<GameEntry>> ScanRootFilesInParallelAsync(
        List<string> uniqueFiles,
        LibraryCategory category,
        IProgress<string>? progress,
        Action<GameEntry>? onEntryScanned,
        int maxDegreeOfParallelism,
        CancellationToken cancellationToken)
    {
        // Results are stored by index so the original discovery order is preserved.
        GameEntry?[] fileResults = new GameEntry?[uniqueFiles.Count];
        ParallelOptions parallelOptions = new()
        {
            MaxDegreeOfParallelism = maxDegreeOfParallelism,
            CancellationToken = cancellationToken
        };

        try
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, uniqueFiles.Count),
                parallelOptions,
                async (index, ct) =>
                {
                    GameEntry? scanned = await ScanSingleFileEntryAsync(uniqueFiles[index], category, progress, ct).ConfigureAwait(false);
                    fileResults[index] = scanned;
                    if (scanned is not null)
                    {
                        onEntryScanned?.Invoke(scanned);
                    }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Keep whatever was scanned before cancellation.
        }

        return fileResults.OfType<GameEntry>().ToArray();
    }

    private async Task<GameEntry?> ScanSingleFileEntryAsync(
        string filePath,
        LibraryCategory category,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            string fileName = Path.GetFileName(filePath);
            progress?.Report($"Processing file: {fileName}");
            FileInfo fi = new(filePath);
            long totalSize = fi.Length;
            bool hasLargeFiles = totalSize > Fat32MaxFileSizeBytes;

            string? coverImage = null;
            if (category == LibraryCategory.TvAndFilm)
            {
                string cacheDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "EasyCopier",
                    "Thumbnails");
                coverImage = await _thumbnailService.ExtractThumbnailAsync(filePath, cacheDir, cancellationToken).ConfigureAwait(false);
            }

            DateTime dateCreated = fi.LastWriteTime < fi.CreationTime && fi.LastWriteTime != DateTime.MinValue
                ? fi.LastWriteTime
                : fi.CreationTime;

            return new GameEntry(
                Path.GetFileNameWithoutExtension(fileName),
                filePath,
                totalSize,
                coverImage,
                dateCreated,
                hasLargeFiles,
                category);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
        {
            _logger.LogWarning(ex, "Error scanning file item: {Path}", filePath);
            return null;
        }
    }

    private async Task<IReadOnlyList<GameEntry>> ScanFoldersInParallelAsync(
        List<string> uniqueFolders,
        LibraryCategory category,
        string categoryLabel,
        string? videoExtensions,
        IProgress<string>? progress,
        Action<GameEntry>? onEntryScanned,
        int maxDegreeOfParallelism,
        bool bypassStatsCache,
        CancellationToken cancellationToken)
    {
        // Results are stored by index so the original folder order is preserved.
        GameEntry?[] folderResults = new GameEntry?[uniqueFolders.Count];
        ParallelOptions parallelOptions = new()
        {
            MaxDegreeOfParallelism = maxDegreeOfParallelism,
            CancellationToken = cancellationToken
        };

        try
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, uniqueFolders.Count),
                parallelOptions,
                async (index, ct) =>
                {
                    GameEntry? scanned = await ScanItemFolderAsync(
                        uniqueFolders[index],
                        category,
                        categoryLabel,
                        videoExtensions,
                        progress,
                        bypassStatsCache,
                        ct).ConfigureAwait(false);

                    folderResults[index] = scanned;
                    if (scanned is not null)
                    {
                        onEntryScanned?.Invoke(scanned);
                    }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Keep whatever was scanned before cancellation.
        }

        return folderResults.OfType<GameEntry>().ToArray();
    }

    private async Task<GameEntry?> ScanItemFolderAsync(
        string itemFolder,
        LibraryCategory category,
        string categoryLabel,
        string? videoExtensions,
        IProgress<string>? progress,
        bool bypassStatsCache,
        CancellationToken cancellationToken)
    {
        try
        {
            string itemName = Path.GetFileName(itemFolder);
            progress?.Report($"Processing: {itemName}");

            string? coverImage = FindCoverImage(itemFolder);
            IReadOnlyList<GameCategory> categoriesList = GetCategories(itemFolder);
            _ = GameMetadataStorage.ResolveOrMigrateFile(
                Path.Combine(itemFolder, GameMetadataStorage.RequirementsFileName),
                GameMetadataStorage.GetRequirementsPath(itemFolder, _customMetadataRootPath),
                _logger);

            (long totalSize, bool hasLargeFiles) = await GetFolderStatsAsync(itemFolder, Fat32MaxFileSizeBytes, bypassStatsCache, cancellationToken).ConfigureAwait(false);

            if (category == LibraryCategory.TvAndFilm && coverImage == null && !string.IsNullOrWhiteSpace(videoExtensions))
            {
                coverImage = await TryExtractVideoFolderThumbnailAsync(itemFolder, videoExtensions, cancellationToken).ConfigureAwait(false);
            }

            DirectoryInfo dirInfo = new(itemFolder);
            DateTime dateCreated = dirInfo.LastWriteTime < dirInfo.CreationTime && dirInfo.LastWriteTime != DateTime.MinValue
                ? dirInfo.LastWriteTime
                : dirInfo.CreationTime;

            _logger.LogDebug("Scanned {Category}: {Name}, Size: {Size} bytes", categoryLabel, itemName, totalSize);

            return new GameEntry(
                itemName,
                itemFolder,
                totalSize,
                coverImage,
                dateCreated,
                hasLargeFiles,
                category,
                categoriesList);
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex, "Access denied to {Category} folder: {Path}", categoryLabel, itemFolder);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or SecurityException)
        {
            _logger.LogError(ex, "Error scanning {Category} folder: {Path}", categoryLabel, itemFolder);
        }

        return null;
    }

    private async Task<List<string>> ExpandCollectionFoldersAsync(string[] initialSubdirectories, CancellationToken cancellationToken)
    {
        List<string> foldersToProcess = [];

        foreach (string subdir in initialSubdirectories)
        {
            if (IsExcludedFolder(subdir))
            {
                _logger.LogDebug("Excluded folder: {Path}", subdir);
                continue;
            }

            string folderName = Path.GetFileName(subdir).TrimEnd();
            if (folderName.EndsWith("collection", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    string[] collectionSubdirectories = await Task.Run(
                        () => Directory.GetDirectories(subdir, "*", SearchOption.TopDirectoryOnly),
                        cancellationToken).ConfigureAwait(false);

                    foreach (string collSubdir in collectionSubdirectories)
                    {
                        if (!IsExcludedFolder(collSubdir))
                        {
                            foldersToProcess.Add(collSubdir);
                        }
                        else
                        {
                            _logger.LogDebug("Excluded collection subfolder: {Path}", collSubdir);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
                {
                    _logger.LogWarning(ex, "Error reading collection folder: {Path}", subdir);
                }
            }
            else
            {
                foldersToProcess.Add(subdir);
            }
        }

        return foldersToProcess;
    }

    private async Task<string?> TryExtractVideoFolderThumbnailAsync(string itemFolder, string videoExtensions, CancellationToken cancellationToken)
    {
        try
        {
            List<string> extList = ParseExtensionList(videoExtensions);
            string[] allFiles = Directory.GetFiles(itemFolder, "*.*", SearchOption.TopDirectoryOnly);
            string? videoFile = allFiles.FirstOrDefault(f => extList.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase));

            if (videoFile is null)
            {
                IEnumerable<string> childDirs = Directory.GetDirectories(itemFolder, "*", SearchOption.TopDirectoryOnly)
                    .Where(d => !IsExcludedFolder(d))
                    .OrderByDescending(d =>
                    {
                        string folderName = Path.GetFileName(d);
                        return folderName.StartsWith("Season", StringComparison.OrdinalIgnoreCase)
                            || folderName.StartsWith("Series", StringComparison.OrdinalIgnoreCase);
                    })
                    .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);

                foreach (string childDir in childDirs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        string[] nestedFiles = Directory.GetFiles(childDir, "*.*", SearchOption.TopDirectoryOnly);
                        videoFile = nestedFiles.FirstOrDefault(f => extList.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase));
                        if (videoFile is not null)
                        {
                            break;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
                    {
                        _logger.LogDebug(ex, "Skipping inaccessible video subfolder: {SubFolder}", childDir);
                    }
                }
            }

            if (videoFile != null)
            {
                string cacheDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "EasyCopier",
                    "Thumbnails");
                return await _thumbnailService.ExtractThumbnailAsync(videoFile, cacheDir, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
        {
            _logger.LogWarning(ex, "Failed to extract thumbnail from video in folder: {Folder}", itemFolder);
        }

        return null;
    }

    /// <inheritdoc />
    public void InvalidateStatsCache(IEnumerable<string>? paths = null)
    {
        EnsureStatsCacheLoaded();

        if (paths is null)
        {
            if (!_folderStatsCache.IsEmpty)
            {
                _folderStatsCache.Clear();
                _ = Interlocked.Exchange(ref _statsDirty, 1);
            }

            return;
        }

        bool removedAny = false;
        foreach (string rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            if (_folderStatsCache.TryRemove(NormalizePath(rawPath), out _))
            {
                removedAny = true;
            }
        }

        if (removedAny)
        {
            _ = Interlocked.Exchange(ref _statsDirty, 1);
        }
    }

    /// <inheritdoc />
    public Task<(long TotalSize, bool HasLargeFiles)> GetFolderStatsAsync(
        string folderPath,
        long sizeLimit,
        CancellationToken cancellationToken = default) =>
        GetFolderStatsAsync(folderPath, sizeLimit, bypassStatsCache: false, cancellationToken);

    /// <summary>
    /// Calculates the total byte size and large-file status of <paramref name="folderPath"/>, optionally bypassing the stats cache.
    /// </summary>
    public async Task<(long TotalSize, bool HasLargeFiles)> GetFolderStatsAsync(
        string folderPath,
        long sizeLimit,
        bool bypassStatsCache,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            EnsureStatsCacheLoaded();

            try
            {
                string key = NormalizePath(folderPath);

                if (File.Exists(folderPath))
                {
                    FileInfo fileInfo = new(folderPath);
                    DateTime fileLastWrite = fileInfo.LastWriteTimeUtc;
                    long size = fileInfo.Length;
                    if (!bypassStatsCache
                        && _folderStatsCache.TryGetValue(key, out CachedFolderStats? cachedFile)
                        && cachedFile.LastModifiedUtc == fileLastWrite
                        && cachedFile.TotalSize == size)
                    {
                        return (cachedFile.TotalSize, cachedFile.MaxFileSizeBytes > sizeLimit);
                    }

                    _folderStatsCache[key] = new CachedFolderStats(fileLastWrite, size, size, 1, fileLastWrite, size);
                    _ = Interlocked.Exchange(ref _statsDirty, 1);
                    if (Volatile.Read(ref _activeScanDepth) == 0)
                    {
                        PersistStatsCacheIfDirty();
                    }

                    return (size, size > sizeLimit);
                }

                if (!Directory.Exists(folderPath))
                {
                    return (0L, false);
                }

                DirectoryInfo dirInfo = new(folderPath);
                DateTime dirLastWrite = dirInfo.LastWriteTimeUtc;
                (int topEntryCount, DateTime topLatestWriteUtc, long topLevelBytes) = ComputeTopLevelSignature(dirInfo, dirLastWrite, cancellationToken);

                if (!bypassStatsCache
                    && _folderStatsCache.TryGetValue(key, out CachedFolderStats? cachedDir)
                    && cachedDir.LastModifiedUtc == dirLastWrite
                    && cachedDir.TopLevelEntryCount == topEntryCount
                    && cachedDir.TopLevelLatestWriteUtc == topLatestWriteUtc
                    && cachedDir.TopLevelBytes == topLevelBytes)
                {
                    return (cachedDir.TotalSize, cachedDir.MaxFileSizeBytes > sizeLimit);
                }

                long totalSize = 0;
                long maxFileSize = 0;

                foreach (FileInfo file in dirInfo.EnumerateFiles("*", SearchOption.AllDirectories))
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    long fileLength = file.Length;
                    totalSize += fileLength;
                    if (fileLength > maxFileSize)
                    {
                        maxFileSize = fileLength;
                    }
                }

                if (!cancellationToken.IsCancellationRequested)
                {
                    _folderStatsCache[key] = new CachedFolderStats(
                        dirLastWrite,
                        totalSize,
                        maxFileSize,
                        topEntryCount,
                        topLatestWriteUtc,
                        topLevelBytes);
                    _ = Interlocked.Exchange(ref _statsDirty, 1);
                    if (Volatile.Read(ref _activeScanDepth) == 0)
                    {
                        PersistStatsCacheIfDirty();
                    }
                }

                return (totalSize, maxFileSize > sizeLimit);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
            {
                _logger.LogWarning(ex, "Error getting folder stats: {Path}", folderPath);
                return (0L, false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private static (int EntryCount, DateTime LatestWriteUtc, long TopLevelBytes) ComputeTopLevelSignature(
        DirectoryInfo dirInfo,
        DateTime dirLastWriteUtc,
        CancellationToken cancellationToken)
    {
        int entryCount = 0;
        DateTime latestWrite = dirLastWriteUtc;
        long topBytes = 0;

        foreach (FileSystemInfo entry in dirInfo.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            entryCount++;
            if (entry.LastWriteTimeUtc > latestWrite)
            {
                latestWrite = entry.LastWriteTimeUtc;
            }

            if (entry is FileInfo fi)
            {
                topBytes += fi.Length;
            }
        }

        return (entryCount, latestWrite, topBytes);
    }

    private static string NormalizePath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private string GetStatsCacheFilePath()
    {
        if (!string.IsNullOrWhiteSpace(_customStatsCacheFilePath))
        {
            string? dir = Path.GetDirectoryName(_customStatsCacheFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                _ = Directory.CreateDirectory(dir);
            }

            return _customStatsCacheFilePath;
        }

        string appDataFolder = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string appFolder = Path.Combine(appDataFolder, "EasyCopier");
        _ = Directory.CreateDirectory(appFolder);
        return Path.Combine(appFolder, StatsCacheFileName);
    }

    private void EnsureStatsCacheLoaded()
    {
        if (Volatile.Read(ref _statsLoaded) != 0)
        {
            return;
        }

        lock (_statsIoLock)
        {
            if (_statsLoaded != 0)
            {
                return;
            }

            try
            {
                string cachePath = GetStatsCacheFilePath();
                if (File.Exists(cachePath))
                {
                    string json = File.ReadAllText(cachePath);
                    Dictionary<string, CachedFolderStats>? persisted = JsonSerializer.Deserialize<Dictionary<string, CachedFolderStats>>(json);
                    if (persisted is not null)
                    {
                        foreach (KeyValuePair<string, CachedFolderStats> pair in persisted)
                        {
                            _ = _folderStatsCache.TryAdd(pair.Key, pair.Value);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException or SecurityException)
            {
                _logger.LogWarning(ex, "Failed to load persisted folder stats cache; starting fresh.");
            }
            finally
            {
                Volatile.Write(ref _statsLoaded, 1);
            }
        }
    }

    private void PersistStatsCacheIfDirty()
    {
        if (Interlocked.Exchange(ref _statsDirty, 0) == 0)
        {
            return;
        }

        lock (_statsIoLock)
        {
            string tempPath = string.Empty;
            try
            {
                string cachePath = GetStatsCacheFilePath();
                tempPath = cachePath + ".tmp";
                Dictionary<string, CachedFolderStats> snapshot = new(_folderStatsCache, StringComparer.OrdinalIgnoreCase);
                string json = JsonSerializer.Serialize(snapshot, JsonOptions);
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, cachePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException or SecurityException)
            {
                _logger.LogWarning(ex, "Failed to persist folder stats cache.");
                if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath))
                {
                    try
                    {
                        File.Delete(tempPath);
                    }
                    catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
                    {
                        // Best-effort cleanup of temp file.
                    }
                }
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<GameCategory> GetCategories(string gameFolderPath)
    {
        if (File.Exists(gameFolderPath))
        {
            return [];
        }

        try
        {
            string? catPath = GameMetadataStorage.ResolveOrMigrateFile(
                Path.Combine(gameFolderPath, GameMetadataStorage.CategoriesFileName),
                GameMetadataStorage.GetCategoriesPath(gameFolderPath, _customMetadataRootPath),
                _logger);

            if (catPath is not null && File.Exists(catPath))
            {
                string[] lines = File.ReadAllLines(catPath);
                List<GameCategory> categories = [];
                foreach (string line in lines)
                {
                    if (Enum.TryParse(line.Trim(), true, out GameCategory cat))
                    {
                        categories.Add(cat);
                    }
                }

                if (categories.Count > 0)
                {
                    return categories;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
        {
            _logger.LogWarning(ex, "Error reading categories for: {Path}", gameFolderPath);
        }

        return (GameCategory[])[GameCategory.Uncategorized];
    }

    internal static List<string> ParseExtensionList(string? extensions)
    {
        return string.IsNullOrWhiteSpace(extensions)
            ? []
            : extensions
                .Split(ExtensionSeparators, StringSplitOptions.RemoveEmptyEntries)
                .Select(e => e.Trim())
                .Select(e => e.Length > 0 && e[0] == '.' ? e : "." + e)
                .ToList();
    }

    /// <inheritdoc />
    public string? FindCoverImage(string gameFolderPath)
    {
        if (File.Exists(gameFolderPath))
        {
            return null;
        }

        try
        {
            string? centralCover = GameMetadataStorage.ResolveOrMigrateFile(
                Path.Combine(gameFolderPath, GameMetadataStorage.CoverFileName),
                GameMetadataStorage.GetCoverPath(gameFolderPath, _customMetadataRootPath),
                _logger);
            if (centralCover is not null && File.Exists(centralCover))
            {
                _logger.LogDebug("Found cover image: {Path}", centralCover);
                return centralCover;
            }

            foreach (string fileName in CoverImageFileNames)
            {
                if (string.Equals(fileName, GameMetadataStorage.CoverFileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string fullPath = Path.Combine(gameFolderPath, fileName);
                if (File.Exists(fullPath))
                {
                    _logger.LogDebug("Found cover image: {Path}", fullPath);
                    return fullPath;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogWarning(ex, "Error searching for cover image in: {Path}", gameFolderPath);
        }

        return null;
    }
}

