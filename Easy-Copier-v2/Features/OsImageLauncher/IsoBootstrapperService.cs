using System.ComponentModel;
using System.Text.Json;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.OsImageLauncher;

/// <summary>
/// Discovers the latest Rufus executable binary and launches ISO image files in Rufus.
/// </summary>
public sealed class IsoBootstrapperService : IIsoBootstrapperService
{
    private readonly ISettingsService _settingsService;
    private readonly IFileSystemService _fileSystemService;
    private readonly IProcessService _processService;
    private readonly IRufusExecutableResolver _rufusResolver;
    private readonly ILogger<IsoBootstrapperService> _logger;
    private readonly IFilePickerService? _filePickerService;

    /// <summary>
    /// Initializes a new instance of the <see cref="IsoBootstrapperService"/> class.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public IsoBootstrapperService(
        ISettingsService settingsService,
        IFileSystemService fileSystemService,
        IProcessService processService,
        IRufusExecutableResolver rufusResolver,
        ILogger<IsoBootstrapperService> logger,
        IFilePickerService? filePickerService = null)
    {
        ArgumentNullException.ThrowIfNull(settingsService);
        ArgumentNullException.ThrowIfNull(fileSystemService);
        ArgumentNullException.ThrowIfNull(processService);
        ArgumentNullException.ThrowIfNull(rufusResolver);
        ArgumentNullException.ThrowIfNull(logger);

        _settingsService = settingsService;
        _fileSystemService = fileSystemService;
        _processService = processService;
        _rufusResolver = rufusResolver;
        _logger = logger;
        _filePickerService = filePickerService;
    }

    /// <inheritdoc />
    public async Task<(bool Success, string Message)> LaunchWithIsoAsync(string isoPath)
    {
        if (string.IsNullOrWhiteSpace(isoPath))
        {
            return (false, "No ISO file specified.");
        }

        if (!_fileSystemService.FileExists(isoPath))
        {
            return (false, $"ISO file not found: {isoPath}");
        }

        try
        {
            AppSettings settings = await _settingsService.LoadSettingsAsync();
            string latestRufusPath = _rufusResolver.ResolveLatestRufusPath(settings.RufusExecutablePath);

            if (string.IsNullOrWhiteSpace(latestRufusPath) || !_fileSystemService.FileExists(latestRufusPath))
            {
                if (_filePickerService is not null)
                {
                    string? pickedPath = await _filePickerService.PickOpenFileAsync((string[])[".exe"]);
                    if (!string.IsNullOrWhiteSpace(pickedPath))
                    {
                        latestRufusPath = _rufusResolver.ResolveLatestRufusPath(pickedPath);
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(latestRufusPath) || !_fileSystemService.FileExists(latestRufusPath))
            {
                _logger.LogWarning("Rufus executable not found at resolved path: {RufusPath}", latestRufusPath);
                return (false, "Rufus executable not found. Install Rufus (e.g. 'winget install Rufus.Rufus') or select rufus.exe in Settings.");
            }

            if (!string.Equals(latestRufusPath, settings.RufusExecutablePath, StringComparison.OrdinalIgnoreCase))
            {
                settings.RufusExecutablePath = latestRufusPath;
                await _settingsService.SaveSettingsAsync(settings);
            }

            _processService.LaunchExecutable(latestRufusPath, $"-i \"{isoPath}\"");
            _logger.LogInformation("Successfully launched Rufus ({RufusPath}) with ISO: {IsoPath}", latestRufusPath, isoPath);
            return (true, $"Opened {Path.GetFileName(isoPath)} in Rufus.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or Win32Exception or InvalidOperationException or ArgumentException)
        {
            _logger.LogError(ex, "Failed to launch Rufus for ISO path: {IsoPath}", isoPath);
            return (false, $"Error opening Rufus: {ex.Message}");
        }
    }
}

