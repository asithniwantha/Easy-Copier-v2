using System.Buffers;
using System.Net;
using System.Security;
using System.Text.Json;
using System.Text.RegularExpressions;
using EasyCopier.Features.Library.Scanning;
using EasyCopier.Features.Shell.Contracts;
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
    private static readonly TimeSpan ImageRequestTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);

    private readonly ILogger<GameInfoDownloadService> _logger;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly string? _customMetadataRootPath;

    /// <summary>
    /// Initializes a new instance of the <see cref="GameInfoDownloadService"/> class.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public GameInfoDownloadService(ILogger<GameInfoDownloadService> logger)
        : this(logger, null, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="GameInfoDownloadService"/> class with optional test HTTP client and metadata cache root.
    /// </summary>
    public GameInfoDownloadService(
        ILogger<GameInfoDownloadService> logger,
        HttpClient? httpClient = null,
        string? customMetadataRootPath = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _customMetadataRootPath = customMetadataRootPath;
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
                    string folderName = Path.GetFileName(subdir).TrimEnd();
                    if (folderName.EndsWith("collection", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            string[] collectionSubdirectories = await Task.Run(
                                () => Directory.GetDirectories(subdir, "*", SearchOption.TopDirectoryOnly),
                                cancellationToken).ConfigureAwait(false);
                            foldersToProcess.AddRange(collectionSubdirectories);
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

                int idx = 1;
                foreach (string gameFolder in foldersToProcess)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    string gameName = Path.GetFileName(gameFolder);
                    progress?.Report($"[{idx}/{foldersToProcess.Count}] Processing: {gameName}");

                    await ProcessGameAsync(gameName, gameFolder, overwriteExistingCovers, cancellationToken).ConfigureAwait(false);
                    idx++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException or HttpRequestException or JsonException
                || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                _logger.LogError(ex, "Error processing source folder: {Path}", sourceFolder);
                progress?.Report($"Error processing: {sourceFolder}");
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

        string gameName = Path.GetFileName(gameFolder);
        return await DownloadCoverAsync(gameName, gameFolder, overwrite, cancellationToken).ConfigureAwait(false);
    }

    private async Task ProcessGameAsync(string gameName, string gameFolder, bool overwriteExistingCovers, CancellationToken cancellationToken)
    {
        await DownloadRequirementsAsync(gameName, gameFolder, cancellationToken).ConfigureAwait(false);
        await DownloadCoverAsync(gameName, gameFolder, overwriteExistingCovers, cancellationToken).ConfigureAwait(false);
        await DownloadCategoriesAsync(gameName, gameFolder, overwriteExistingCovers, cancellationToken).ConfigureAwait(false);
    }

    private async Task DownloadRequirementsAsync(string gameName, string gameFolder, CancellationToken cancellationToken)
    {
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

        try
        {
            Dictionary<string, Dictionary<string, string>>? reqs = await FetchSteamRequirementsAsync(gameName, cancellationToken).ConfigureAwait(false);
            if (reqs != null)
            {
                string formatted = FormatRequirements(gameName, reqs);
                string? dir = Path.GetDirectoryName(reqFile);
                if (!string.IsNullOrEmpty(dir))
                {
                    _ = Directory.CreateDirectory(dir);
                }

                await File.WriteAllTextAsync(reqFile, formatted, cancellationToken).ConfigureAwait(false);
                await Task.Delay(300, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException or UriFormatException
            || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Failed to download requirements for {GameName}", gameName);
        }
    }

    private async Task<bool> DownloadCoverAsync(string gameName, string gameFolder, bool overwriteExisting, CancellationToken cancellationToken)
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

        try
        {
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

                string? appId = await FetchSteamAppIdAsync(candidate, cancellationToken, scoreTitle).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(appId) && await TryFetchSteamCoverAsync(appId, coverPath, cancellationToken).ConfigureAwait(false))
                {
                    await Task.Delay(150, cancellationToken).ConfigureAwait(false);
                    return true;
                }

                if (await TryFetchCheapSharkCoverAsync(candidate, scoreTitle, coverPath, cancellationToken).ConfigureAwait(false)
                    || await TryFetchGogCoverAsync(candidate, scoreTitle, coverPath, cancellationToken).ConfigureAwait(false)
                    || await TryFetchPcgwCoverAsync(candidate, scoreTitle, coverPath, cancellationToken).ConfigureAwait(false)
                    || await TryFetchWikipediaCoverAsync(candidate, scoreTitle, coverPath, cancellationToken).ConfigureAwait(false)
                    || await TryFetchOpenCriticCoverAsync(candidate, scoreTitle, coverPath, cancellationToken).ConfigureAwait(false)
                    || await TryFetchLutrisCoverAsync(candidate, scoreTitle, coverPath, cancellationToken).ConfigureAwait(false)
                    || await TryFetchGsrCoverAsync(candidate, scoreTitle, coverPath, cancellationToken).ConfigureAwait(false))
                {
                    await Task.Delay(150, cancellationToken).ConfigureAwait(false);
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException or UriFormatException
            || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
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
                using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(ImageRequestTimeout);

                using HttpResponseMessage response = await _httpClient
                    .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                    .ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    return await ReadLimitedAsync(response, uri, timeoutCts.Token).ConfigureAwait(false);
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

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient?.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    [GeneratedRegex("<[^<]+?>")]
    private static partial Regex HtmlTagRegex();
}

