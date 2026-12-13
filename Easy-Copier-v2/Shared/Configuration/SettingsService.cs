using System.Security;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Shared.Configuration;

/// <summary>
/// Service for reading and atomically persisting application configuration settings to <c>appsettings.json</c>
/// with <c>.bak</c> backup/recovery and isolated per-call snapshots.
/// </summary>
public sealed class SettingsService : ISettingsService, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private const string SettingsFileName = "appsettings.json";

    private readonly ILogger<SettingsService> _logger;
    private readonly string? _customSettingsFilePath;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private AppSettings? _cachedSettings;
    private int _isDisposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="SettingsService"/> class.
    /// </summary>
    /// <param name="logger">The logger instance for logging configuration operations.</param>
    [ActivatorUtilitiesConstructor]
    public SettingsService(ILogger<SettingsService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SettingsService"/> class with a custom settings file path (for tests).
    /// </summary>
    /// <param name="logger">The logger instance for logging configuration operations.</param>
    /// <param name="settingsFilePath">Custom full path to the settings JSON file.</param>
    public SettingsService(ILogger<SettingsService> logger, string settingsFilePath)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsFilePath);
        _customSettingsFilePath = settingsFilePath;
    }

    /// <summary>
    /// Gets the absolute file path to the local <c>appsettings.json</c> file in AppData.
    /// </summary>
    /// <returns>The full file path string.</returns>
    public string GetSettingsFilePath()
    {
        if (!string.IsNullOrEmpty(_customSettingsFilePath))
        {
            string? customDirectory = Path.GetDirectoryName(_customSettingsFilePath);
            if (!string.IsNullOrEmpty(customDirectory))
            {
                _ = Directory.CreateDirectory(customDirectory);
            }

            return _customSettingsFilePath;
        }

        string appDataFolder = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string appFolder = Path.Combine(appDataFolder, "EasyCopier");
        _ = Directory.CreateDirectory(appFolder);
        return Path.Combine(appFolder, SettingsFileName);
    }

    /// <summary>
    /// Asynchronously loads settings from disk, restoring from <c>.bak</c> on corrupt files without overwriting the bad file.
    /// </summary>
    /// <returns>A task returning an isolated copy of the active <see cref="AppSettings"/>.</returns>
    public async Task<AppSettings> LoadSettingsAsync()
    {
        AppSettings? cached = Volatile.Read(ref _cachedSettings);
        if (cached is not null)
        {
            return cached.Clone();
        }

        await _ioLock.WaitAsync().ConfigureAwait(false);
        try
        {
            cached = Volatile.Read(ref _cachedSettings);
            if (cached is not null)
            {
                return cached.Clone();
            }

            string settingsPath = GetSettingsFilePath();
            string backupPath = GetBackupFilePath(settingsPath);

            if (!File.Exists(settingsPath))
            {
                if (File.Exists(backupPath) && TryReadSettingsFile(backupPath, out AppSettings? recovered))
                {
                    _logger.LogWarning("Settings file missing at {Path}; restored settings from backup {BackupPath}", settingsPath, backupPath);
                    AppSettings backupSnapshot = recovered.Clone();
                    Volatile.Write(ref _cachedSettings, backupSnapshot);
                    return backupSnapshot.Clone();
                }

                _logger.LogInformation("Settings file not found, creating default settings");
                AppSettings defaultSettings = new();
                await SaveSettingsCoreAsync(defaultSettings.Clone(), settingsPath).ConfigureAwait(false);
                return defaultSettings.Clone();
            }

            AppSettings loaded = await LoadOrRestoreFromBackupAsync(settingsPath, backupPath).ConfigureAwait(false);
            AppSettings snapshot = loaded.Clone();
            Volatile.Write(ref _cachedSettings, snapshot);
            return snapshot.Clone();
        }
        finally
        {
            _ = _ioLock.Release();
        }
    }

    /// <summary>
    /// Synchronously loads settings from disk, restoring from <c>.bak</c> on corrupt files without overwriting the bad file.
    /// </summary>
    /// <returns>An isolated copy of the active <see cref="AppSettings"/>.</returns>
    public AppSettings LoadSettingsSync()
    {
        AppSettings? cached = Volatile.Read(ref _cachedSettings);
        if (cached is not null)
        {
            return cached.Clone();
        }

        _ioLock.Wait();
        try
        {
            cached = Volatile.Read(ref _cachedSettings);
            if (cached is not null)
            {
                return cached.Clone();
            }

            string settingsPath = GetSettingsFilePath();
            string backupPath = GetBackupFilePath(settingsPath);

            if (!File.Exists(settingsPath))
            {
                if (File.Exists(backupPath) && TryReadSettingsFile(backupPath, out AppSettings? recovered))
                {
                    _logger.LogWarning("Settings file missing at {Path}; restored settings from backup {BackupPath}", settingsPath, backupPath);
                    AppSettings backupSnapshot = recovered.Clone();
                    Volatile.Write(ref _cachedSettings, backupSnapshot);
                    return backupSnapshot.Clone();
                }

                AppSettings defaults = new();
                Volatile.Write(ref _cachedSettings, defaults);
                return defaults.Clone();
            }

            AppSettings loaded = LoadOrRestoreFromBackupSync(settingsPath, backupPath);
            AppSettings snapshot = loaded.Clone();
            Volatile.Write(ref _cachedSettings, snapshot);
            return snapshot.Clone();
        }
        finally
        {
            _ = _ioLock.Release();
        }
    }

    /// <summary>
    /// Asynchronously writes settings atomically via a temporary file, updates the <c>.bak</c> backup, and updates the memory cache.
    /// </summary>
    /// <param name="settings">The application settings to serialize and save.</param>
    /// <returns>A task representing the save operation.</returns>
    public async Task SaveSettingsAsync(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        AppSettings snapshot = settings.Clone();

        await _ioLock.WaitAsync().ConfigureAwait(false);
        try
        {
            string settingsPath = GetSettingsFilePath();
            await SaveSettingsCoreAsync(snapshot, settingsPath).ConfigureAwait(false);
        }
        finally
        {
            _ = _ioLock.Release();
        }
    }

    private async Task<AppSettings> LoadOrRestoreFromBackupAsync(string settingsPath, string backupPath)
    {
        try
        {
            string json = await File.ReadAllTextAsync(settingsPath).ConfigureAwait(false);
            AppSettings? settings = JsonSerializer.Deserialize<AppSettings>(json);
            if (settings is not null)
            {
                _logger.LogInformation("Settings loaded successfully from {Path}", settingsPath);
                return settings;
            }

            _logger.LogWarning("Settings file {Path} deserialized to null; leaving file untouched and checking backup.", settingsPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException or SecurityException)
        {
            _logger.LogError(ex, "Error loading settings from {Path}; leaving file untouched and checking backup.", settingsPath);
        }

        if (File.Exists(backupPath) && TryReadSettingsFile(backupPath, out AppSettings? restored))
        {
            _logger.LogWarning("Restored settings from backup file {BackupPath}", backupPath);
            return restored;
        }

        return new AppSettings();
    }

    private AppSettings LoadOrRestoreFromBackupSync(string settingsPath, string backupPath)
    {
        try
        {
            string json = File.ReadAllText(settingsPath);
            AppSettings? settings = JsonSerializer.Deserialize<AppSettings>(json);
            if (settings is not null)
            {
                return settings;
            }

            _logger.LogWarning("Settings file {Path} deserialized to null; leaving file untouched and checking backup.", settingsPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException or SecurityException)
        {
            _logger.LogError(ex, "Error loading settings from {Path}; leaving file untouched and checking backup.", settingsPath);
        }

        if (File.Exists(backupPath) && TryReadSettingsFile(backupPath, out AppSettings? restored))
        {
            _logger.LogWarning("Restored settings from backup file {BackupPath}", backupPath);
            return restored;
        }

        return new AppSettings();
    }

    private async Task SaveSettingsCoreAsync(AppSettings snapshot, string settingsPath)
    {
        string directory = Path.GetDirectoryName(settingsPath)
            ?? throw new InvalidOperationException($"Unable to determine directory for settings path '{settingsPath}'.");
        _ = Directory.CreateDirectory(directory);

        string fileName = Path.GetFileName(settingsPath);
        string tempPath = Path.Combine(directory, $"{fileName}.{Guid.NewGuid():N}.tmp");
        string tempBackupPath = Path.Combine(directory, $"{fileName}.{Guid.NewGuid():N}.bak.tmp");
        string backupPath = GetBackupFilePath(settingsPath);

        try
        {
            string json = JsonSerializer.Serialize(snapshot, JsonOptions);

            await using (FileStream stream = new(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                options: FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await using StreamWriter writer = new(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                await writer.WriteAsync(json).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
            }

            // Preserve the last known-good configuration in .bak; never overwrite a good .bak with a corrupt primary file.
            if (File.Exists(settingsPath) && TryReadSettingsFile(settingsPath, out _))
            {
                File.Copy(settingsPath, tempBackupPath, overwrite: true);
                await MoveWithRetryAsync(tempBackupPath, backupPath).ConfigureAwait(false);
            }

            await MoveWithRetryAsync(tempPath, settingsPath).ConfigureAwait(false);
            Volatile.Write(ref _cachedSettings, snapshot);
            _logger.LogInformation("Settings saved successfully to {Path}", settingsPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving settings to {Path}", settingsPath);
            throw;
        }
        finally
        {
            TryDeleteTempFile(tempPath);
            TryDeleteTempFile(tempBackupPath);
        }
    }

    private static async Task MoveWithRetryAsync(string sourcePath, string destinationPath)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is UnauthorizedAccessException or IOException) && attempt < 4)
            {
                await Task.Delay(10 * (attempt + 1)).ConfigureAwait(false);
            }
        }
    }

    private bool TryReadSettingsFile(string filePath, out AppSettings settings)
    {
        try
        {
            string json = File.ReadAllText(filePath);
            AppSettings? parsed = JsonSerializer.Deserialize<AppSettings>(json);
            if (parsed is not null)
            {
                settings = parsed;
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException or SecurityException)
        {
            _logger.LogWarning(ex, "Could not parse settings file {Path}", filePath);
        }

        settings = null!;
        return false;
    }

    private static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Failed to clean up temporary settings file '{0}': {1}", tempPath, ex.Message);
        }
    }

    private static string GetBackupFilePath(string settingsPath) => settingsPath + ".bak";

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        _ioLock.Dispose();
    }
}
