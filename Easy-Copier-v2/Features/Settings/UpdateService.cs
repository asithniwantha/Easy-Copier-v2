using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Velopack;
using Velopack.Exceptions;
using Velopack.Sources;

namespace EasyCopier.Features.Settings;

/// <summary>
/// Service managing automatic application update checks, package downloads, and restart-apply updates via Velopack.
/// </summary>
public sealed partial class UpdateService : IUpdateService
{
    private readonly ILogger<UpdateService> _logger;
    private readonly UpdateManager? _updateManager;
    private UpdateInfo? _updateInfo;

    /// <summary>
    /// Initializes a new instance of the <see cref="UpdateService"/> class and sets up the Velopack update source.
    /// </summary>
    /// <param name="logger">Logger instance for diagnostic output.</param>
    public UpdateService(ILogger<UpdateService> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;

        try
        {
            GithubSource source = new("https://github.com/asithniwantha/Easy-Copier-v2", null, false);
            _updateManager = new UpdateManager(source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or UriFormatException or NotSupportedException or NotInstalledException or AcquireLockFailedException)
        {
            LogUpdateManagerInitializationFailed(logger, ex);
        }
    }

    private string GetCurrentVersion()
    {
        return _updateManager is not null && _updateManager.IsInstalled && _updateManager.CurrentVersion is not null
            ? _updateManager.CurrentVersion.ToString()
            : Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "Unknown";
    }

    /// <inheritdoc />
    public async Task<bool> CheckForUpdatesAsync()
    {
        if (_updateManager is null || !_updateManager.IsInstalled)
        {
            LogUpdateCheckSkippedNotInstalled(_logger);
            return false;
        }

        string currentVersion = GetCurrentVersion();

        try
        {
            LogCheckingForUpdates(_logger, currentVersion);
            _updateInfo = await _updateManager.CheckForUpdatesAsync();

            if (_updateInfo is not null)
            {
                string targetVersion = _updateInfo.TargetFullRelease.Version.ToString();
                LogUpdateFound(_logger, currentVersion, targetVersion);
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
        if (_updateManager is null || _updateInfo is null)
        {
            LogDownloadSkipped(_logger);
            return UpdateDownloadResult.Failure("No update is available to download.");
        }

        string targetVersion = _updateInfo.TargetFullRelease.Version.ToString();

        try
        {
            LogDownloadStart(_logger, targetVersion);
            await _updateManager.DownloadUpdatesAsync(
                _updateInfo,
                progress is null ? null : progress.Report,
                cancelToken: cancellationToken);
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
        if (_updateManager is null || _updateInfo is null)
        {
            return;
        }

        string targetVersion = _updateInfo.TargetFullRelease.Version.ToString();

        try
        {
            LogApplyUpdateStart(_logger, targetVersion);
            _updateManager.ApplyUpdatesAndRestart(_updateInfo);
        }
        catch (Exception ex) when (ex is NotInstalledException or AcquireLockFailedException or Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            LogApplyUpdateError(_logger, ex, targetVersion);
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

