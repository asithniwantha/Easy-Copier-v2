using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Velopack;
using Velopack.Exceptions;
using Velopack.Sources;

namespace EasyCopier.Features.Settings;

/// <summary>
/// Abstraction over Velopack update operations to enable headless unit testing of <see cref="UpdateService"/>.
/// </summary>
internal interface IUpdateClient
{
    bool IsInstalled { get; }

    string? CurrentVersion { get; }

    Task<UpdateCheckMatch?> CheckForUpdatesAsync();

    Task DownloadUpdatesAsync(UpdateCheckMatch update, Action<int>? progress, CancellationToken cancellationToken);

    void ApplyUpdatesAndRestart(UpdateCheckMatch update);
}

internal sealed record UpdateCheckMatch(string TargetVersion, UpdateInfo? RawInfo = null);

/// <summary>
/// Service managing automatic application update checks, package downloads, and restart-apply updates via Velopack.
/// </summary>
public sealed partial class UpdateService : IUpdateService
{
    private static readonly Uri DefaultReleaseNotesUri = new("https://github.com/asithniwantha/Easy-Copier-v2/releases");

    private readonly ILogger<UpdateService> _logger;
    private readonly IUpdateClient? _updateClient;
    private UpdateCheckMatch? _pendingUpdate;

    /// <inheritdoc />
    public Uri ReleaseNotesUri => _pendingUpdate is { TargetVersion: { Length: > 0 } version }
        ? new Uri($"{DefaultReleaseNotesUri}/tag/v{version.TrimStart('v', 'V')}")
        : DefaultReleaseNotesUri;

    /// <summary>
    /// Initializes a new instance of the <see cref="UpdateService"/> class and sets up the Velopack update source.
    /// </summary>
    /// <param name="logger">Logger instance for diagnostic output.</param>
    [ActivatorUtilitiesConstructor]
    public UpdateService(ILogger<UpdateService> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;

        try
        {
            GithubSource source = new("https://github.com/asithniwantha/Easy-Copier-v2", null, false);
            _updateClient = new VelopackUpdateClient(new UpdateManager(source));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or UriFormatException or NotSupportedException or NotInstalledException or AcquireLockFailedException)
        {
            LogUpdateManagerInitializationFailed(logger, ex);
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="UpdateService"/> class with an injectable update client for unit testing.
    /// </summary>
    internal UpdateService(ILogger<UpdateService> logger, IUpdateClient? updateClient)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _updateClient = updateClient;
    }

    private string GetCurrentVersion()
    {
        return _updateClient is not null && _updateClient.IsInstalled && !string.IsNullOrEmpty(_updateClient.CurrentVersion)
            ? _updateClient.CurrentVersion
            : Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "Unknown";
    }

    /// <inheritdoc />
    public async Task<bool> CheckForUpdatesAsync()
    {
        if (_updateClient is null || !_updateClient.IsInstalled)
        {
            LogUpdateCheckSkippedNotInstalled(_logger);
            return false;
        }

        string currentVersion = GetCurrentVersion();

        try
        {
            LogCheckingForUpdates(_logger, currentVersion);
            _pendingUpdate = await _updateClient.CheckForUpdatesAsync();

            if (_pendingUpdate is not null)
            {
                LogUpdateFound(_logger, currentVersion, _pendingUpdate.TargetVersion);
                return true;
            }

            LogNoUpdateAvailable(_logger, currentVersion);
            return false;
        }
        catch (Exception ex) when (ex is NotInstalledException or AcquireLockFailedException or HttpRequestException or TaskCanceledException or JsonException or IOException or InvalidOperationException)
        {
            LogCheckForUpdatesError(_logger, ex);
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<UpdateDownloadResult> DownloadUpdateAsync(IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        if (_updateClient is null || _pendingUpdate is null)
        {
            LogDownloadSkipped(_logger);
            return UpdateDownloadResult.Failure("No update is available to download.");
        }

        string targetVersion = _pendingUpdate.TargetVersion;

        try
        {
            LogDownloadStart(_logger, targetVersion);
            await _updateClient.DownloadUpdatesAsync(
                _pendingUpdate,
                progress is null ? null : progress.Report,
                cancellationToken);
            LogDownloadSuccess(_logger, targetVersion);
            return UpdateDownloadResult.Success;
        }
        catch (ChecksumFailedException ex)
        {
            LogDownloadError(_logger, ex, targetVersion);
            return UpdateDownloadResult.Failure("The downloaded update failed its integrity check. Please try again.");
        }
        catch (Exception ex) when (ex is NotInstalledException or AcquireLockFailedException or HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            LogDownloadError(_logger, ex, targetVersion);
            return UpdateDownloadResult.Failure("Failed to download the update. Check your connection and try again.");
        }
    }

    /// <inheritdoc />
    public void RestartAndApplyUpdate()
    {
        if (_updateClient is null || _pendingUpdate is null)
        {
            return;
        }

        string targetVersion = _pendingUpdate.TargetVersion;

        try
        {
            LogApplyUpdateStart(_logger, targetVersion);
            _updateClient.ApplyUpdatesAndRestart(_pendingUpdate);
        }
        catch (Exception ex) when (ex is NotInstalledException or AcquireLockFailedException or Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            LogApplyUpdateError(_logger, ex, targetVersion);
        }
    }

    private sealed class VelopackUpdateClient(UpdateManager manager) : IUpdateClient
    {
        public bool IsInstalled => manager.IsInstalled;

        public string? CurrentVersion => manager.CurrentVersion?.ToString();

        public async Task<UpdateCheckMatch?> CheckForUpdatesAsync()
        {
            UpdateInfo? info = await manager.CheckForUpdatesAsync().ConfigureAwait(false);
            return info is null
                ? null
                : new UpdateCheckMatch(info.TargetFullRelease.Version.ToString(), info);
        }

        public Task DownloadUpdatesAsync(UpdateCheckMatch update, Action<int>? progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(update.RawInfo);
            return manager.DownloadUpdatesAsync(update.RawInfo, progress, cancelToken: cancellationToken);
        }

        public void ApplyUpdatesAndRestart(UpdateCheckMatch update)
        {
            ArgumentNullException.ThrowIfNull(update.RawInfo);
            manager.ApplyUpdatesAndRestart(update.RawInfo);
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "Failed to initialize Velopack UpdateManager.")]
    private static partial void LogUpdateManagerInitializationFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Update check skipped: Application is not installed via Velopack.")]
    private static partial void LogUpdateCheckSkippedNotInstalled(ILogger logger);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "Checking for updates via Velopack... Local version: {LocalVersion}")]
    private static partial void LogCheckingForUpdates(ILogger logger, string localVersion);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "Update found. Local version: {LocalVersion}, Remote version: {RemoteVersion}")]
    private static partial void LogUpdateFound(ILogger logger, string localVersion, string remoteVersion);

    [LoggerMessage(EventId = 5, Level = LogLevel.Information, Message = "No update available. Current local version ({LocalVersion}) is up to date with remote.")]
    private static partial void LogNoUpdateAvailable(ILogger logger, string localVersion);

    [LoggerMessage(EventId = 6, Level = LogLevel.Error, Message = "Error while checking for updates.")]
    private static partial void LogCheckForUpdatesError(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 7, Level = LogLevel.Warning, Message = "Download skipped: UpdateManager not initialized or no update available.")]
    private static partial void LogDownloadSkipped(ILogger logger);

    [LoggerMessage(EventId = 8, Level = LogLevel.Information, Message = "Starting download for update version {TargetVersion}.")]
    private static partial void LogDownloadStart(ILogger logger, string targetVersion);

    [LoggerMessage(EventId = 9, Level = LogLevel.Information, Message = "Update version {TargetVersion} downloaded successfully.")]
    private static partial void LogDownloadSuccess(ILogger logger, string targetVersion);

    [LoggerMessage(EventId = 10, Level = LogLevel.Error, Message = "Error while downloading update version {TargetVersion}.")]
    private static partial void LogDownloadError(ILogger logger, Exception ex, string targetVersion);

    [LoggerMessage(EventId = 11, Level = LogLevel.Information, Message = "Applying update version {TargetVersion} and restarting.")]
    private static partial void LogApplyUpdateStart(ILogger logger, string targetVersion);

    [LoggerMessage(EventId = 12, Level = LogLevel.Error, Message = "Error while applying update version {TargetVersion} and restarting.")]
    private static partial void LogApplyUpdateError(ILogger logger, Exception ex, string targetVersion);
}
