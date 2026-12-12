using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Security;
using System.Text.Json;
using System.Text.RegularExpressions;
using EasyCopier.Features.Library.Scanning;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.Library.Metadata;

/// <summary>
/// Service that downloads game system requirements, cover images, and category metadata from various web APIs and web pages.
/// </summary>
public sealed partial class GameInfoDownloadService : IGameInfoDownloadService, IGameMetadataDownloader, IDisposable
{
    private const int MinValidCoverBytes = 1500;
    private const int MaxImageBytes = 15 * 1024 * 1024;
    private const int MaxImageAttempts = 3;
    private const int DefaultMaxDownloadParallelism = 3;
    private const string NegativeCacheFileName = "negative_cache.json";
    private static readonly TimeSpan ApiRequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ImageRequestTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultMinHostInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DefaultNegativeCacheTtl = TimeSpan.FromDays(7);
    private static readonly JsonSerializerOptions NegativeCacheJsonOptions = new() { WriteIndented = false };

    private sealed class HostThrottleState : IDisposable
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public DateTimeOffset NextAllowedUtc { get; set; } = DateTimeOffset.MinValue;

        public void Dispose() => Gate.Dispose();
    }

    private sealed class SteamGameLookupContext : IDisposable
    {
        public bool AppIdResolved { get; set; }

        public string? AppId { get; set; }

        public bool AppIdNetworkFailed { get; set; }

        public bool AppDetailsFetched { get; set; }

        public JsonDocument? AppDetailsDoc { get; set; }

        public bool AppDetailsNetworkFailed { get; set; }

        public void Dispose()
        {
            AppDetailsDoc?.Dispose();
            AppDetailsDoc = null;
        }
    }

    private readonly ILogger<GameInfoDownloadService> _logger;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly string? _customMetadataRootPath;
    private readonly ISettingsService? _settingsService;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _minHostInterval;
    private readonly TimeSpan _negativeCacheTtl;
    private readonly int _maxDownloadParallelism;
    private readonly ConcurrentDictionary<string, HostThrottleState> _hostThrottles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _negativeCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _negativeCacheLock = new();
    private int _negativeCacheLoaded;
    private int _negativeCacheDirty;
    private int _activeBatchDepth;
    private int _negativeCacheWriteCount;
    private int _isDisposed;

    internal int NegativeCacheWriteCount => Volatile.Read(ref _negativeCacheWriteCount);

    /// <summary>
    /// Initializes a new instance of the <see cref="GameInfoDownloadService"/> class.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public GameInfoDownloadService(ILogger<GameInfoDownloadService> logger, ISettingsService settingsService)
        : this(logger, httpClient: null, customMetadataRootPath: null, settingsService: settingsService)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="GameInfoDownloadService"/> class with optional test dependencies and throttling configuration.
    /// </summary>
    public GameInfoDownloadService(
        ILogger<GameInfoDownloadService> logger,
        HttpClient? httpClient = null,
        string? customMetadataRootPath = null,
        ISettingsService? settingsService = null,
        TimeProvider? timeProvider = null,
        TimeSpan? minHostInterval = null,
        TimeSpan? negativeCacheTtl = null,
        int maxParallelism = DefaultMaxDownloadParallelism)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _customMetadataRootPath = customMetadataRootPath;
        _settingsService = settingsService;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _minHostInterval = minHostInterval ?? DefaultMinHostInterval;
        _negativeCacheTtl = negativeCacheTtl ?? DefaultNegativeCacheTtl;
        _maxDownloadParallelism = Math.Clamp(maxParallelism, 1, 6);
        if (httpClient != null)
        {
            _httpClient = httpClient;
            _ownsClient = false;
        }
        else
        {
            SocketsHttpHandler? handler = null;
            try
            {
                handler = new SocketsHttpHandler
                {
                    PooledConnectionLifetime = TimeSpan.FromMinutes(15),
                    AutomaticDecompression = DecompressionMethods.All
                };
                _httpClient = new HttpClient(handler, disposeHandler: true);
                handler = null;
            }
            finally
            {
                handler?.Dispose();
            }

            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            _ownsClient = true;
        }
    }

    /// <inheritdoc cref="IGameInfoDownloadService.DownloadGameInfoAsync" />
    public async Task DownloadGameInfoAsync(
        IEnumerable<string> sourceFolders,
        IProgress<string>? progress = null,
        bool overwriteExistingCovers = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceFolders);

        AppSettings settings = await LoadEffectiveSettingsAsync().ConfigureAwait(false);
        _ = Interlocked.Increment(ref _activeBatchDepth);

        try
        {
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

                    List<string> foldersToProcess = [];
                    foreach (string subdir in initialSubdirectories)
                    {
                        if (GameScannerService.IsExcludedFolder(subdir))
                        {
                            _logger.LogDebug("Excluded folder skipped from metadata lookup: {Path}", subdir);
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
                                    if (!GameScannerService.IsExcludedFolder(collSubdir))
                                    {
                                        foldersToProcess.Add(collSubdir);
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

                    int completedCount = 0;
                    int totalCount = foldersToProcess.Count;
                    ParallelOptions options = new()
                    {
                        MaxDegreeOfParallelism = _maxDownloadParallelism,
                        CancellationToken = cancellationToken
                    };

                    try
                    {
                        await Parallel.ForEachAsync(foldersToProcess, options, async (gameFolder, ct) =>
                        {
                            string gameName = Path.GetFileName(gameFolder);
                            int current = Interlocked.Increment(ref completedCount);
                            progress?.Report($"[{current}/{totalCount}] Processing: {gameName}");

                            await ProcessGameAsync(gameName, gameFolder, settings, overwriteExistingCovers, ct).ConfigureAwait(false);
                        }).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException or HttpRequestException or JsonException
                    || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    _logger.LogError(ex, "Error processing source folder: {Path}", sourceFolder);
                    progress?.Report($"Error processing: {sourceFolder}");
                }
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref _activeBatchDepth) == 0)
            {
                FlushNegativeCacheIfDirty();
            }
        }

        progress?.Report("Download complete");
    }

    /// <inheritdoc />
    public async Task<bool> DownloadCoverForGameAsync(
        string gameFolder,
        bool overwrite = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameFolder) || !Directory.Exists(gameFolder))
        {
            return false;
        }

        AppSettings settings = await LoadEffectiveSettingsAsync().ConfigureAwait(false);
        string gameName = Path.GetFileName(gameFolder);
        return await DownloadCoverAsync(gameName, gameFolder, settings, overwrite, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AppSettings> LoadEffectiveSettingsAsync()
    {
        if (_settingsService is null)
        {
            return new AppSettings();
        }

        try
        {
            return await _settingsService.LoadSettingsAsync().ConfigureAwait(false) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Falling back to default metadata source settings.");
            return new AppSettings();
        }
    }

    private async Task ProcessGameAsync(
        string gameName,
        string gameFolder,
        AppSettings settings,
        bool overwriteExistingCovers,
        CancellationToken cancellationToken)
    {
        using SteamGameLookupContext steamContext = new();
        await DownloadRequirementsAsync(gameName, gameFolder, settings, overwriteExistingCovers, steamContext, cancellationToken).ConfigureAwait(false);
        _ = await DownloadCoverAsync(gameName, gameFolder, settings, overwriteExistingCovers, cancellationToken, steamContext).ConfigureAwait(false);
        await DownloadCategoriesAsync(gameName, gameFolder, settings, overwriteExistingCovers, steamContext, cancellationToken).ConfigureAwait(false);
    }

    private async Task DownloadRequirementsAsync(
        string gameName,
        string gameFolder,
        AppSettings settings,
        bool forceRefresh,
        SteamGameLookupContext? steamContext,
        CancellationToken cancellationToken)
    {
        if (!settings.UseSteamMetadataSource)
        {
            return;
        }

        string reqFile = GameMetadataStorage.GetRequirementsPath(gameFolder, _customMetadataRootPath);
        string? existingReq = GameMetadataStorage.ResolveOrMigrateFile(
            Path.Combine(gameFolder, GameMetadataStorage.RequirementsFileName),
            reqFile,
            _logger);

        if (existingReq is not null)
        {
            string content = await File.ReadAllTextAsync(existingReq, cancellationToken).ConfigureAwait(false);
            if (content.Contains("Steam Web API", StringComparison.Ordinal))
            {
                return;
            }
        }

        string negativeKey = BuildNegativeCacheKey("requirements", gameFolder);
        if (!forceRefresh && IsNegativelyCached(negativeKey))
        {
            return;
        }

        try
        {
            (Dictionary<string, Dictionary<string, string>>? reqs, bool networkFailed) = await FetchSteamRequirementsAsync(gameName, settings, steamContext, cancellationToken).ConfigureAwait(false);
            if (reqs != null)
            {
                string formatted = FormatRequirements(gameName, reqs);
                string? dir = Path.GetDirectoryName(reqFile);
                if (!string.IsNullOrEmpty(dir))
                {
                    _ = Directory.CreateDirectory(dir);
                }

                await File.WriteAllTextAsync(reqFile, formatted, cancellationToken).ConfigureAwait(false);
                ClearNegativeResult(negativeKey);
            }
            else if (!networkFailed && !cancellationToken.IsCancellationRequested)
            {
                RecordNegativeResult(negativeKey);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException or UriFormatException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Failed to download requirements for {GameName}", gameName);
        }
    }

    private async Task<bool> DownloadCoverAsync(
        string gameName,
        string gameFolder,
        AppSettings settings,
        bool overwriteExisting,
        CancellationToken cancellationToken,
        SteamGameLookupContext? steamContext = null)
    {
        string coverPath = GameMetadataStorage.GetCoverPath(gameFolder, _customMetadataRootPath);
        string? existingCover = GameMetadataStorage.ResolveOrMigrateFile(
            Path.Combine(gameFolder, GameMetadataStorage.CoverFileName),
            coverPath,
            _logger);

        bool hasValidCover = false;
        if (existingCover is not null && File.Exists(existingCover))
        {
            hasValidCover = new FileInfo(existingCover).Length >= MinValidCoverBytes;
            if (hasValidCover && !overwriteExisting)
            {
                return true;
            }

            // A valid cover is only replaced once a new image has been downloaded successfully.
            if (!hasValidCover && string.Equals(existingCover, coverPath, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    File.Delete(coverPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogDebug(ex, "Failed to delete corrupted cover at {Path}", coverPath);
                }
            }
        }

        string negativeKey = BuildNegativeCacheKey("cover", gameFolder);
        if (!overwriteExisting && !hasValidCover && IsNegativelyCached(negativeKey))
        {
            return false;
        }

        try
        {
            if (settings.UseSteamMetadataSource)
            {
                string? appId = await GetOrResolveSteamAppIdAsync(gameName, settings, steamContext, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(appId) && await TryFetchSteamCoverAsync(appId, coverPath, cancellationToken).ConfigureAwait(false))
                {
                    ClearNegativeResult(negativeKey);
                    return true;
                }
            }

            IReadOnlyList<string> candidates = GameTitleSanitizer.GenerateSearchCandidates(gameName);

            // Candidates are only used to search; every result is scored against the full cleaned title.
            string scoreTitle = GameTitleSanitizer.CleanTitle(gameName);
            if (string.IsNullOrWhiteSpace(scoreTitle))
            {
                scoreTitle = gameName;
            }

            foreach (string candidate in candidates)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if ((settings.UseCheapSharkMetadataSource && await TryFetchCheapSharkCoverAsync(candidate, scoreTitle, coverPath, settings, cancellationToken).ConfigureAwait(false))
                    || (settings.UseGogMetadataSource && await TryFetchGogCoverAsync(candidate, scoreTitle, coverPath, cancellationToken).ConfigureAwait(false))
                    || (settings.UsePcGamingWikiMetadataSource && await TryFetchPcgwCoverAsync(candidate, scoreTitle, coverPath, cancellationToken).ConfigureAwait(false))
                    || (settings.UseWikipediaMetadataSource && await TryFetchWikipediaCoverAsync(candidate, scoreTitle, coverPath, cancellationToken).ConfigureAwait(false))
                    || (settings.UseOpenCriticMetadataSource && await TryFetchOpenCriticCoverAsync(candidate, scoreTitle, coverPath, cancellationToken).ConfigureAwait(false))
                    || (settings.UseLutrisMetadataSource && await TryFetchLutrisCoverAsync(candidate, scoreTitle, coverPath, cancellationToken).ConfigureAwait(false))
                    || (settings.UseGameSystemRequirementsMetadataSource && await TryFetchGsrCoverAsync(candidate, scoreTitle, coverPath, cancellationToken).ConfigureAwait(false)))
                {
                    ClearNegativeResult(negativeKey);
                    return true;
                }
            }

            bool steamFailedOverNetwork = steamContext is not null && (steamContext.AppIdNetworkFailed || steamContext.AppDetailsNetworkFailed);
            if (!hasValidCover && !steamFailedOverNetwork && !cancellationToken.IsCancellationRequested)
            {
                RecordNegativeResult(negativeKey);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException or UriFormatException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Failed to download cover for {GameName}", gameName);
        }

        // Nothing new was fetched; an existing valid cover (kept during an overwrite attempt) still counts.
        return hasValidCover;
    }

    private async Task<bool> DownloadImageAsync(string url, string outputPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        // Protocol-relative URLs would otherwise be parsed as UNC paths on Windows.
        string normalizedUrl = url.StartsWith("//", StringComparison.Ordinal) ? "https:" + url : url;
        if (!Uri.TryCreate(normalizedUrl, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            _logger.LogDebug("Skipping invalid image URL {Url}", url);
            return false;
        }

        byte[]? bytes = await FetchImageBytesAsync(uri, cancellationToken).ConfigureAwait(false);
        if (bytes == null)
        {
            return false;
        }

        if (!GameTitleSanitizer.IsValidImage(bytes))
        {
            _logger.LogDebug("Image payload from {Url} failed validation (length: {Length})", url, bytes.Length);
            return false;
        }

        // Write to a temp file first so a failed or partial write never destroys an existing cover.
        string tempPath = outputPath + ".tmp";
        try
        {
            string? parentDir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
            {
                _ = Directory.CreateDirectory(parentDir);
            }

            await File.WriteAllBytesAsync(tempPath, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, outputPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogWarning(ex, "Failed to save image from {Url} to {Path}", url, outputPath);
            try
            {
                File.Delete(tempPath);
            }
            catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(cleanupEx, "Failed to delete temp image {Path}", tempPath);
            }

            return false;
        }
    }

    /// <summary>
    /// Downloads image bytes with a per-request timeout, a size cap, and retries for transient failures (network errors, 408, 429, 5xx).
    /// </summary>
    private async Task<byte[]?> FetchImageBytesAsync(Uri uri, CancellationToken cancellationToken)
    {
        for (int attempt = 1; attempt <= MaxImageAttempts; attempt++)
        {
            TimeSpan retryDelay = TimeSpan.FromMilliseconds(500 * Math.Pow(2, attempt - 1));
            try
            {
                using HttpResponseMessage response = await SendThrottledGetAsync(
                    uri,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken,
                    ImageRequestTimeout).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    using CancellationTokenSource readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    readCts.CancelAfter(ImageRequestTimeout);
                    return await ReadLimitedAsync(response, uri, readCts.Token).ConfigureAwait(false);
                }

                if (!IsTransientStatus(response.StatusCode))
                {
                    _logger.LogDebug("Image request to {Url} returned {StatusCode}", uri, (int)response.StatusCode);
                    return null;
                }

                if (response.Headers.RetryAfter?.Delta is TimeSpan serverDelay)
                {
                    retryDelay = serverDelay < MaxRetryDelay ? serverDelay : MaxRetryDelay;
                }

                _logger.LogDebug("Image request to {Url} returned transient {StatusCode} (attempt {Attempt}/{Max})", uri, (int)response.StatusCode, attempt, MaxImageAttempts);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException
                || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                _logger.LogDebug(ex, "Image request to {Url} failed (attempt {Attempt}/{Max})", uri, attempt, MaxImageAttempts);
            }

            if (attempt < MaxImageAttempts)
            {
                await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
            }
        }

        _logger.LogWarning("Image download failed after {Max} attempts: {Url}", MaxImageAttempts, uri);
        return null;
    }

    private async Task<byte[]?> ReadLimitedAsync(HttpResponseMessage response, Uri uri, CancellationToken cancellationToken)
    {
        long? declaredLength = response.Content.Headers.ContentLength;
        if (declaredLength > MaxImageBytes)
        {
            _logger.LogDebug("Image at {Url} exceeds size limit ({Length} bytes)", uri, declaredLength);
            return null;
        }

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using MemoryStream buffer = new(declaredLength is > 0 ? (int)declaredLength.Value : 81920);
        byte[] chunk = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxImageBytes)
                {
                    _logger.LogDebug("Image at {Url} exceeds size limit while streaming", uri);
                    return null;
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        return buffer.ToArray();
    }

    private static bool IsTransientStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)statusCode >= 500;

    private async Task<HttpResponseMessage> SendThrottledGetAsync(
        Uri uri,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken,
        TimeSpan? requestTimeout = null)
    {
        HostThrottleState state = _hostThrottles.GetOrAdd(uri.Host, static _ => new HostThrottleState());
        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (state.NextAllowedUtc > now)
            {
                await Task.Delay(state.NextAllowedUtc - now, _timeProvider, cancellationToken).ConfigureAwait(false);
                now = _timeProvider.GetUtcNow();
            }

            if (_minHostInterval > TimeSpan.Zero)
            {
                state.NextAllowedUtc = now + _minHostInterval;
            }
        }
        finally
        {
            _ = state.Gate.Release();
        }

        using CancellationTokenSource requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        requestCts.CancelAfter(requestTimeout ?? ApiRequestTimeout);

        HttpResponseMessage response = await _httpClient
            .GetAsync(uri, completionOption, requestCts.Token)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.TooManyRequests
            && response.Headers.RetryAfter?.Delta is TimeSpan serverDelay)
        {
            TimeSpan clamped = serverDelay < MaxRetryDelay ? serverDelay : MaxRetryDelay;
            DateTimeOffset backoffUntil = _timeProvider.GetUtcNow() + clamped;
            if (state.Gate.Wait(0))
            {
                try
                {
                    if (backoffUntil > state.NextAllowedUtc)
                    {
                        state.NextAllowedUtc = backoffUntil;
                    }
                }
                finally
                {
                    _ = state.Gate.Release();
                }
            }
        }

        return response;
    }

    private static string BuildNegativeCacheKey(string kind, string gameFolder) =>
        $"{kind}|{GameMetadataStorage.GetFolderHash(gameFolder)}";

    private string GetNegativeCacheFilePath()
    {
        string root = string.IsNullOrWhiteSpace(_customMetadataRootPath)
            ? GameMetadataStorage.DefaultRootPath
            : _customMetadataRootPath;
        _ = Directory.CreateDirectory(root);
        return Path.Combine(root, NegativeCacheFileName);
    }

    private void EnsureNegativeCacheLoaded()
    {
        if (Volatile.Read(ref _negativeCacheLoaded) != 0)
        {
            return;
        }

        lock (_negativeCacheLock)
        {
            if (_negativeCacheLoaded != 0)
            {
                return;
            }

            try
            {
                string path = GetNegativeCacheFilePath();
                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path);
                    Dictionary<string, DateTimeOffset>? persisted = JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(json);
                    if (persisted is not null)
                    {
                        DateTimeOffset now = _timeProvider.GetUtcNow();
                        foreach (KeyValuePair<string, DateTimeOffset> entry in persisted)
                        {
                            if (entry.Value > now)
                            {
                                _ = _negativeCache.TryAdd(entry.Key, entry.Value);
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException or SecurityException)
            {
                _logger.LogDebug(ex, "Could not load metadata negative cache; starting fresh.");
            }
            finally
            {
                Volatile.Write(ref _negativeCacheLoaded, 1);
            }
        }
    }

    private bool IsNegativelyCached(string key)
    {
        EnsureNegativeCacheLoaded();
        if (_negativeCache.TryGetValue(key, out DateTimeOffset expiresAtUtc))
        {
            if (_timeProvider.GetUtcNow() < expiresAtUtc)
            {
                return true;
            }

            _ = _negativeCache.TryRemove(key, out _);
        }

        return false;
    }

    private void RecordNegativeResult(string key)
    {
        if (_negativeCacheTtl <= TimeSpan.Zero)
        {
            return;
        }

        EnsureNegativeCacheLoaded();
        _negativeCache[key] = _timeProvider.GetUtcNow() + _negativeCacheTtl;
        _ = Interlocked.Exchange(ref _negativeCacheDirty, 1);
        if (Volatile.Read(ref _activeBatchDepth) == 0)
        {
            FlushNegativeCacheIfDirty();
        }
    }

    private void ClearNegativeResult(string key)
    {
        EnsureNegativeCacheLoaded();
        if (_negativeCache.TryRemove(key, out _))
        {
            _ = Interlocked.Exchange(ref _negativeCacheDirty, 1);
            if (Volatile.Read(ref _activeBatchDepth) == 0)
            {
                FlushNegativeCacheIfDirty();
            }
        }
    }

    private void FlushNegativeCacheIfDirty()
    {
        if (Interlocked.Exchange(ref _negativeCacheDirty, 0) != 0)
        {
            PersistNegativeCache();
        }
    }

    private void PersistNegativeCache()
    {
        lock (_negativeCacheLock)
        {
            string tempPath = string.Empty;
            try
            {
                string path = GetNegativeCacheFilePath();
                tempPath = path + ".tmp";
                DateTimeOffset now = _timeProvider.GetUtcNow();
                Dictionary<string, DateTimeOffset> active = [];
                foreach (KeyValuePair<string, DateTimeOffset> entry in _negativeCache)
                {
                    if (entry.Value > now)
                    {
                        active[entry.Key] = entry.Value;
                    }
                }

                string json = JsonSerializer.Serialize(active, NegativeCacheJsonOptions);
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, path, overwrite: true);
                _ = Interlocked.Increment(ref _negativeCacheWriteCount);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException or SecurityException)
            {
                _logger.LogDebug(ex, "Could not persist metadata negative cache.");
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
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        FlushNegativeCacheIfDirty();

        foreach (HostThrottleState state in _hostThrottles.Values)
        {
            state.Dispose();
        }

        _hostThrottles.Clear();

        if (_ownsClient)
        {
            _httpClient?.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    [GeneratedRegex("<[^<]+?>")]
    private static partial Regex HtmlTagRegex();
}

