using System.Collections.Concurrent;
using System.Security;
using System.Text.Json;
using EasyCopier.Features.Library.Models;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.Library.Scanning;

/// <summary>
/// Service for serializing, deserializing, and validating library scan results stored in <c>library_cache.json</c>.
/// </summary>
public class LibraryCacheService : ILibraryCacheService
{
    private const string CacheFileName = "library_cache.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly ILogger<LibraryCacheService> _logger;
    private readonly string? _customCacheFilePath;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryCacheService"/> class.
    /// </summary>
    public LibraryCacheService(ILogger<LibraryCacheService> logger)
        : this(logger, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryCacheService"/> class with a custom cache path (primarily for testing).
    /// </summary>
    public LibraryCacheService(ILogger<LibraryCacheService> logger, string? customCacheFilePath)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _customCacheFilePath = customCacheFilePath;
    }

    private string GetCacheFilePath()
    {
        if (!string.IsNullOrWhiteSpace(_customCacheFilePath))
        {
            string? dir = Path.GetDirectoryName(_customCacheFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                _ = Directory.CreateDirectory(dir);
            }

            return _customCacheFilePath;
        }

        string appDataFolder = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string appFolder = Path.Combine(appDataFolder, "EasyCopier");
        _ = Directory.CreateDirectory(appFolder);
        return Path.Combine(appFolder, CacheFileName);
    }

    /// <inheritdoc />
    public async Task<LibraryCacheSnapshot?> LoadCacheAsync()
    {
        string cachePath = GetCacheFilePath();

        try
        {
            if (!File.Exists(cachePath))
            {
                _logger.LogInformation("Cache file not found at {Path}", cachePath);
                return null;
            }

            string json = await File.ReadAllTextAsync(cachePath).ConfigureAwait(false);
            LibraryCacheSnapshot? cache = JsonSerializer.Deserialize<LibraryCacheSnapshot>(json);

            if (cache == null)
            {
                _logger.LogWarning("Failed to deserialize cache from {Path}", cachePath);
                return null;
            }

            if (cache.SchemaVersion != LibraryCacheSnapshot.CurrentSchemaVersion)
            {
                _logger.LogInformation(
                    "Cache schema version {CacheVersion} does not match current version {CurrentVersion}. Invalidating cache.",
                    cache.SchemaVersion,
                    LibraryCacheSnapshot.CurrentSchemaVersion);
                return null;
            }

            _logger.LogInformation(
                "Cache loaded successfully: {GameCount} games, {AppCount} apps, {VideoCount} films/TV from {CachedAt}",
                cache.Games.Count,
                cache.Apps.Count,
                cache.TvAndFilms.Count,
                cache.CachedAt);

            return cache;
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Cache file is corrupt or malformed at {Path}", cachePath);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or SecurityException)
        {
            _logger.LogError(ex, "Error loading cache from {Path}", cachePath);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task SaveCacheAsync(LibraryCacheSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        string cachePath = GetCacheFilePath();
        string tempPath = cachePath + ".tmp";

        try
        {
            string json = JsonSerializer.Serialize(snapshot, JsonOptions);
            await File.WriteAllTextAsync(tempPath, json).ConfigureAwait(false);

            File.Move(tempPath, cachePath, overwrite: true);

            _logger.LogInformation(
                "Cache saved successfully: {GameCount} games, {AppCount} apps, {FingerprintCount} fingerprints",
                snapshot.Games.Count,
                snapshot.Apps.Count,
                snapshot.ItemFingerprints.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving cache to {Path}", cachePath);

            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
                {
                    // Ignore cleanup errors
                }
            }

            throw;
        }
    }

    /// <inheritdoc />
    public async Task InvalidateCacheAsync()
    {
        string cachePath = GetCacheFilePath();

        try
        {
            if (File.Exists(cachePath))
            {
                await Task.Run(() => File.Delete(cachePath)).ConfigureAwait(false);
                _logger.LogInformation("Cache invalidated at {Path}", cachePath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogWarning(ex, "Error invalidating cache at {Path}", cachePath);
        }
    }

    /// <inheritdoc />
    public async Task<CacheValidationOutcome> ValidateCacheAsync(
        LibraryCacheSnapshot cache,
        AppSettings currentSettings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(currentSettings);

        try
        {
            CacheValidationOutcome? configFailure = ValidateConfigAndSources(cache, currentSettings);
            if (configFailure is not null)
            {
                return configFailure;
            }

            ConcurrentQueue<string> changedQueue = new();
            List<GameEntry> allCachedItems = [.. cache.Games, .. cache.Apps, .. cache.TvAndFilms ?? []];
            int parallelism = GameScannerService.ResolveParallelism(currentSettings.ScanParallelism);

            ParallelOptions validationOptions = new()
            {
                MaxDegreeOfParallelism = parallelism,
                CancellationToken = cancellationToken
            };

            try
            {
                await Parallel.ForEachAsync(allCachedItems, validationOptions, async (item, ct) =>
                {
                    string normalizedPath = NormalizePath(item.FolderPath);

                    if (!cache.ItemFingerprints.TryGetValue(normalizedPath, out ItemFingerprint? cachedFingerprint))
                    {
                        _logger.LogDebug("Item missing fingerprint: {Path}", item.FolderPath);
                        changedQueue.Enqueue(normalizedPath);
                        return;
                    }

                    if (!Directory.Exists(item.FolderPath) && !File.Exists(item.FolderPath))
                    {
                        _logger.LogDebug("Item removed: {Path}", item.FolderPath);
                        changedQueue.Enqueue(normalizedPath);
                        return;
                    }

                    try
                    {
                        ItemFingerprint currentFingerprint = await ComputeItemFingerprintAsync(item.FolderPath, ct).ConfigureAwait(false);
                        if (!QuickFingerprintsMatch(cachedFingerprint, currentFingerprint))
                        {
                            _logger.LogDebug("Item top-level fingerprint changed: {Path}", item.FolderPath);
                            changedQueue.Enqueue(normalizedPath);
                        }
                    }
                    catch (UnauthorizedAccessException)
                    {
                        _logger.LogDebug("Item inaccessible (treating as changed): {Path}", item.FolderPath);
                        changedQueue.Enqueue(normalizedPath);
                    }
                    catch (Exception ex) when (ex is IOException or ArgumentException or SecurityException)
                    {
                        _logger.LogWarning(ex, "Error validating item (treating as changed): {Path}", item.FolderPath);
                        changedQueue.Enqueue(normalizedPath);
                    }
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Cancellation is reported below.
            }

            HashSet<string> changedSet = new(changedQueue, StringComparer.OrdinalIgnoreCase);

            HashSet<string>? currentTopLevelItems = await CollectCurrentSourceItemPathsAsync(currentSettings, cancellationToken).ConfigureAwait(false);
            if (currentTopLevelItems is null)
            {
                return new CacheValidationOutcome(CacheValidationResult.ItemsChanged, []);
            }

            HashSet<string> cachedTopLevelItems = allCachedItems
                .Select(item => NormalizePath(item.FolderPath))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (string added in currentTopLevelItems.Except(cachedTopLevelItems, StringComparer.OrdinalIgnoreCase))
            {
                _ = changedSet.Add(added);
            }

            foreach (string removed in cachedTopLevelItems.Except(currentTopLevelItems, StringComparer.OrdinalIgnoreCase))
            {
                _ = changedSet.Add(removed);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation("Cache validation cancelled");
                return new CacheValidationOutcome(CacheValidationResult.Valid, []);
            }

            List<string> changedItems = [.. changedSet];
            if (changedItems.Count > 0)
            {
                _logger.LogInformation("Cache validation: {Count} item(s) changed", changedItems.Count);
                return new CacheValidationOutcome(CacheValidationResult.ItemsChanged, changedItems);
            }

            _logger.LogInformation("Cache validation successful: no changes detected");
            return new CacheValidationOutcome(CacheValidationResult.Valid, []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            _logger.LogError(ex, "Error during cache validation");
            return new CacheValidationOutcome(CacheValidationResult.CorruptOrInvalid, []);
        }
    }

    /// <inheritdoc />
    public async Task<CacheValidationOutcome> ValidateCacheDeepAsync(
        LibraryCacheSnapshot cache,
        AppSettings currentSettings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(currentSettings);

        try
        {
            CacheValidationOutcome? configFailure = ValidateConfigAndSources(cache, currentSettings);
            if (configFailure is not null)
            {
                return configFailure;
            }

            ConcurrentQueue<string> changedQueue = new();
            List<GameEntry> allCachedItems = [.. cache.Games, .. cache.Apps, .. cache.TvAndFilms ?? []];
            int parallelism = GameScannerService.ResolveParallelism(currentSettings.ScanParallelism);
            bool fingerprintsEnriched = false;
            object enrichLock = new();

            ParallelOptions validationOptions = new()
            {
                MaxDegreeOfParallelism = parallelism,
                CancellationToken = cancellationToken
            };

            try
            {
                await Parallel.ForEachAsync(allCachedItems, validationOptions, async (item, ct) =>
                {
                    if (!Directory.Exists(item.FolderPath))
                    {
                        return;
                    }

                    string normalizedPath = NormalizePath(item.FolderPath);
                    if (!cache.ItemFingerprints.TryGetValue(normalizedPath, out ItemFingerprint? cached))
                    {
                        changedQueue.Enqueue(normalizedPath);
                        return;
                    }

                    try
                    {
                        ItemFingerprint deep = await ComputeFingerprintCoreAsync(item.FolderPath, deep: true, knownTotalBytes: null, ct).ConfigureAwait(false);
                        if (!cached.IsDeepValidated)
                        {
                            if (deep.TotalBytes != cached.TotalBytes)
                            {
                                _logger.LogDebug("Lazy deep validation detected size change for: {Path}", item.FolderPath);
                                changedQueue.Enqueue(normalizedPath);
                            }
                            else
                            {
                                lock (enrichLock)
                                {
                                    cache.ItemFingerprints[normalizedPath] = deep;
                                    fingerprintsEnriched = true;
                                }
                            }
                        }
                        else if (deep.TotalBytes != cached.TotalBytes || deep.LastWriteTimeUtc != cached.LastWriteTimeUtc)
                        {
                            _logger.LogDebug("Lazy deep validation detected nested change for: {Path}", item.FolderPath);
                            changedQueue.Enqueue(normalizedPath);
                        }
                    }
                    catch (UnauthorizedAccessException)
                    {
                        changedQueue.Enqueue(normalizedPath);
                    }
                    catch (Exception ex) when (ex is IOException or ArgumentException or SecurityException)
                    {
                        _logger.LogWarning(ex, "Error during deep validation for {Path}", item.FolderPath);
                        changedQueue.Enqueue(normalizedPath);
                    }
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new CacheValidationOutcome(CacheValidationResult.Valid, []);
            }

            List<string> changedItems = [.. changedQueue.Distinct(StringComparer.OrdinalIgnoreCase)];
            if (changedItems.Count > 0)
            {
                return new CacheValidationOutcome(CacheValidationResult.ItemsChanged, changedItems);
            }

            if (fingerprintsEnriched)
            {
                await SaveCacheAsync(cache).ConfigureAwait(false);
            }

            return new CacheValidationOutcome(CacheValidationResult.Valid, []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            _logger.LogWarning(ex, "Error during lazy deep validation");
            return new CacheValidationOutcome(CacheValidationResult.Valid, []);
        }
    }

    /// <inheritdoc />
    public async Task<string?> CreateAndSaveSnapshotAsync(
        IEnumerable<GameEntry> allEntries,
        AppSettings settings,
        IReadOnlyDictionary<string, ItemFingerprint>? existingFingerprints = null,
        IReadOnlyCollection<string>? dirtyPaths = null)
    {
        ArgumentNullException.ThrowIfNull(allEntries);
        ArgumentNullException.ThrowIfNull(settings);

        try
        {
            Dictionary<string, ItemFingerprint> fingerprints = new(StringComparer.OrdinalIgnoreCase);
            List<GameEntry> entriesList = allEntries.ToList();
            HashSet<string>? dirtySet = dirtyPaths is not null
                ? new HashSet<string>(dirtyPaths.Select(NormalizePath), StringComparer.OrdinalIgnoreCase)
                : null;
            string? warningMessage = null;
            object resultLock = new();
            int parallelism = GameScannerService.ResolveParallelism(settings.ScanParallelism);

            await Parallel.ForEachAsync(
                entriesList,
                new ParallelOptions { MaxDegreeOfParallelism = parallelism },
                async (entry, ct) =>
                {
                    try
                    {
                        string normalizedPath = NormalizePath(entry.FolderPath);
                        if (existingFingerprints is not null
                            && (dirtySet is null || !dirtySet.Contains(normalizedPath))
                            && existingFingerprints.TryGetValue(normalizedPath, out ItemFingerprint? cached)
                            && cached.TopLevelLastWriteTimeUtc != default)
                        {
                            lock (resultLock)
                            {
                                fingerprints[normalizedPath] = cached;
                            }

                            return;
                        }

                        ItemFingerprint fingerprint = await ComputeFingerprintCoreAsync(
                            entry.FolderPath,
                            deep: false,
                            knownTotalBytes: entry.TotalBytes,
                            ct).ConfigureAwait(false);

                        lock (resultLock)
                        {
                            fingerprints[normalizedPath] = fingerprint;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
                    {
                        lock (resultLock)
                        {
                            warningMessage = $"Warning: Could not compute fingerprint for {entry.Name}: {ex.Message}";
                        }

                        _logger.LogWarning(ex, "Could not compute fingerprint for {Name}", entry.Name);
                    }
                }).ConfigureAwait(false);

            List<GameEntry> games = entriesList.Where(e => e.Category == LibraryCategory.Game).ToList();
            List<GameEntry> apps = entriesList.Where(e => e.Category == LibraryCategory.App).ToList();
            List<GameEntry> tvAndFilms = entriesList.Where(e => e.Category == LibraryCategory.TvAndFilm).ToList();

            LibraryCacheSnapshot snapshot = new(
                LibraryCacheSnapshot.CurrentSchemaVersion,
                games,
                apps,
                tvAndFilms,
                [],
                [.. settings.GameSourceFolders],
                [.. settings.AppSourceFolders],
                [.. settings.TvAndFilmSourceFolders ?? []],
                [],
                DateTime.Now,
                fingerprints);

            await SaveCacheAsync(snapshot).ConfigureAwait(false);
            return warningMessage;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException or SecurityException)
        {
            _logger.LogError(ex, "Failed to save cache snapshot");
            return $"Failed to save cache: {ex.Message}";
        }
    }

    /// <inheritdoc />
    public Task<ItemFingerprint> ComputeItemFingerprintAsync(
        string folderPath,
        CancellationToken cancellationToken = default) =>
        ComputeFingerprintCoreAsync(folderPath, deep: false, knownTotalBytes: null, cancellationToken);

    private static Task<ItemFingerprint> ComputeFingerprintCoreAsync(
        string folderPath,
        bool deep,
        long? knownTotalBytes,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            if (File.Exists(folderPath))
            {
                FileInfo fileInfo = new(folderPath);
                long length = fileInfo.Length;
                DateTime writeUtc = fileInfo.LastWriteTimeUtc;
                return new ItemFingerprint(
                    NormalizePath(folderPath),
                    TotalBytes: length,
                    LastWriteTimeUtc: writeUtc,
                    TopLevelEntryCount: 1,
                    TopLevelLastWriteTimeUtc: writeUtc,
                    TopLevelBytes: length,
                    IsDeepValidated: true);
            }

            if (!Directory.Exists(folderPath))
            {
                return new ItemFingerprint(NormalizePath(folderPath), 0, DateTime.MinValue);
            }

            DirectoryInfo dirInfo = new(folderPath);
            DateTime topLatest = dirInfo.LastWriteTimeUtc;
            int topEntryCount = 0;
            long topFileBytes = 0;

            foreach (FileSystemInfo entry in dirInfo.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                topEntryCount++;
                if (entry.LastWriteTimeUtc > topLatest)
                {
                    topLatest = entry.LastWriteTimeUtc;
                }

                if (entry is FileInfo fi)
                {
                    topFileBytes += fi.Length;
                }
            }

            if (!deep)
            {
                return new ItemFingerprint(
                    NormalizePath(folderPath),
                    TotalBytes: knownTotalBytes ?? topFileBytes,
                    LastWriteTimeUtc: knownTotalBytes.HasValue ? DateTime.MinValue : topLatest,
                    TopLevelEntryCount: topEntryCount,
                    TopLevelLastWriteTimeUtc: topLatest,
                    TopLevelBytes: topFileBytes,
                    IsDeepValidated: false);
            }

            long deepTotalBytes = 0;
            DateTime deepLatestWrite = dirInfo.LastWriteTimeUtc;

            foreach (FileInfo file in dirInfo.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                deepTotalBytes += file.Length;
                if (file.LastWriteTimeUtc > deepLatestWrite)
                {
                    deepLatestWrite = file.LastWriteTimeUtc;
                }
            }

            return new ItemFingerprint(
                NormalizePath(folderPath),
                TotalBytes: deepTotalBytes,
                LastWriteTimeUtc: deepLatestWrite,
                TopLevelEntryCount: topEntryCount,
                TopLevelLastWriteTimeUtc: topLatest,
                TopLevelBytes: topFileBytes,
                IsDeepValidated: true);
        }, cancellationToken);
    }

    private CacheValidationOutcome? ValidateConfigAndSources(LibraryCacheSnapshot cache, AppSettings currentSettings)
    {
        List<string> normalizedCacheGameFolders = [.. (cache.GameSourceFolders ?? []).Select(NormalizePath).OrderBy(p => p)];
        List<string> normalizedCacheAppFolders = [.. (cache.AppSourceFolders ?? []).Select(NormalizePath).OrderBy(p => p)];
        List<string> normalizedCacheTvAndFilmFolders = [.. (cache.TvAndFilmSourceFolders ?? []).Select(NormalizePath).OrderBy(p => p)];

        List<string> normalizedCurrentGameFolders = [.. (currentSettings.GameSourceFolders ?? []).Select(NormalizePath).OrderBy(p => p)];
        List<string> normalizedCurrentAppFolders = [.. (currentSettings.AppSourceFolders ?? []).Select(NormalizePath).OrderBy(p => p)];
        List<string> normalizedCurrentTvAndFilmFolders = [.. (currentSettings.TvAndFilmSourceFolders ?? []).Select(NormalizePath).OrderBy(p => p)];

        if (!normalizedCacheGameFolders.SequenceEqual(normalizedCurrentGameFolders)
            || !normalizedCacheAppFolders.SequenceEqual(normalizedCurrentAppFolders)
            || !normalizedCacheTvAndFilmFolders.SequenceEqual(normalizedCurrentTvAndFilmFolders))
        {
            _logger.LogInformation("Cache configuration mismatch: source folders have changed");
            return new CacheValidationOutcome(CacheValidationResult.ConfigurationMismatch, []);
        }

        foreach (string sourceFolder in normalizedCurrentGameFolders
            .Concat(normalizedCurrentAppFolders)
            .Concat(normalizedCurrentTvAndFilmFolders)
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(sourceFolder))
            {
                _logger.LogInformation("Cache invalid: source folder no longer exists: {Path}", sourceFolder);
                return new CacheValidationOutcome(CacheValidationResult.SourcesUnavailable, []);
            }
        }

        return null;
    }

    private async Task<HashSet<string>?> CollectCurrentSourceItemPathsAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        HashSet<string> discovered = new(StringComparer.OrdinalIgnoreCase);

        if (!await CollectCategorySourceItemsAsync(settings.GameSourceFolders, extensions: null, discovered, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        if (!await CollectCategorySourceItemsAsync(settings.AppSourceFolders, GameScannerService.ParseExtensionList(settings.AppFileExtensions), discovered, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        if (!await CollectCategorySourceItemsAsync(settings.TvAndFilmSourceFolders, GameScannerService.ParseExtensionList(settings.VideoFileExtensions), discovered, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return discovered;
    }

    private async Task<bool> CollectCategorySourceItemsAsync(
        List<string>? folders,
        List<string>? extensions,
        HashSet<string> discovered,
        CancellationToken cancellationToken)
    {
        if (folders is null || folders.Count == 0)
        {
            return true;
        }

        foreach (string sourceFolder in folders)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return true;
            }

            try
            {
                List<string> items = await Task.Run(() =>
                {
                    List<string> found = [];

                    if (extensions is { Count: > 0 })
                    {
                        foreach (string file in Directory.GetFiles(sourceFolder, "*.*", SearchOption.TopDirectoryOnly))
                        {
                            if (extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                            {
                                found.Add(NormalizePath(file));
                            }
                        }
                    }

                    foreach (string subdir in Directory.GetDirectories(sourceFolder, "*", SearchOption.TopDirectoryOnly))
                    {
                        if (GameScannerService.IsExcludedFolder(subdir))
                        {
                            continue;
                        }

                        string folderName = Path.GetFileName(subdir).TrimEnd();
                        if (folderName.EndsWith("collection", StringComparison.OrdinalIgnoreCase))
                        {
                            foreach (string nested in Directory.GetDirectories(subdir, "*", SearchOption.TopDirectoryOnly))
                            {
                                if (!GameScannerService.IsExcludedFolder(nested))
                                {
                                    found.Add(NormalizePath(nested));
                                }
                            }
                        }
                        else
                        {
                            found.Add(NormalizePath(subdir));
                        }
                    }

                    return found;
                }, cancellationToken).ConfigureAwait(false);

                foreach (string item in items)
                {
                    _ = discovered.Add(item);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
            {
                _logger.LogWarning(ex, "Error enumerating source folder (invalidating cache): {Path}", sourceFolder);
                return false;
            }
        }

        return true;
    }

    private static bool QuickFingerprintsMatch(ItemFingerprint cached, ItemFingerprint current) =>
        cached.TopLevelLastWriteTimeUtc != default
        && cached.TopLevelEntryCount == current.TopLevelEntryCount
        && cached.TopLevelLastWriteTimeUtc == current.TopLevelLastWriteTimeUtc
        && cached.TopLevelBytes == current.TopLevelBytes;

    private static string NormalizePath(string path)
        => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}

