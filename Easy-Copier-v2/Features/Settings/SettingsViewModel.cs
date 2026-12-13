using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Models;
using EasyCopier.Shared.Platform;
using Microsoft.Extensions.Logging;
using Velopack.Exceptions;

namespace EasyCopier.Features.Settings;

/// <summary>
/// ViewModel managing application settings, source folder configurations, price tiers, and updates.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject, ICloseableViewModel, IDisposable
{
    private readonly ISettingsService _settingsService;
    private readonly IFolderPickerService _folderPickerService;
    private readonly IFilePickerService _filePickerService;
    private readonly ISourceFolderValidator _sourceFolderValidator;
    private readonly IGameMetadataDownloader _gameMetadataDownloader;
    private readonly IRufusExecutableResolver _rufusExecutableResolver;
    private readonly IStartupService _startupService;
    private readonly IDispatcherService _dispatcherService;
    private readonly ILogger<SettingsViewModel> _logger;
    private readonly IUpdateService _updateService;
    private readonly IDialogService _dialogService;
    private readonly IWindowService _windowService;
    private readonly IProcessService _processService;
    private readonly IMessenger _messenger;
    private readonly IDiagnosticLoggingService? _diagnosticLoggingService;
    private readonly ILibraryMaintenanceService? _libraryMaintenanceService;
    private readonly ObservableCollection<string>[] _allFolderCollections;

    private AppSettings? _lastSavedSettings;
    private CancellationTokenSource? _downloadGameInfoCts;
    private bool _isUpdatingStartOnLogon;

    [ObservableProperty]
    public partial bool AutoScanOnStartup { get; set; } = true;

    [ObservableProperty]
    public partial bool StartOnLogon { get; set; } = false;

    [ObservableProperty]
    public partial bool AutoDownloadUpdates { get; set; } = true;

    [ObservableProperty]
    public partial bool PlayNotificationSounds { get; set; } = true;

    [ObservableProperty]
    public partial bool ShowDesktopNotifications { get; set; } = true;

    [ObservableProperty]
    public partial bool MinimizeToTrayOnClose { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VerificationModeIndex))]
    public partial CopyVerificationMode VerificationMode { get; set; } = CopyVerificationMode.QuickSizeAndCount;

    /// <summary>
    /// Gets or sets the zero-based index representing <see cref="VerificationMode"/> for XAML ComboBox selection.
    /// </summary>
    public int VerificationModeIndex
    {
        get => (int)VerificationMode;
        set
        {
            if (value >= 0 && value <= 3 && (CopyVerificationMode)value != VerificationMode)
            {
                VerificationMode = (CopyVerificationMode)value;
                OnPropertyChanged();
            }
        }
    }

    [ObservableProperty]
    public partial bool EnablePricing { get; set; } = true;

    [ObservableProperty]
    public partial string CurrencySymbol { get; set; } = "Rs.";

    [ObservableProperty]
    public partial string PricePerGb { get; set; } = "0";

    [ObservableProperty]
    public partial string PriceTier1 { get; set; } = "100";

    [ObservableProperty]
    public partial string PriceTier2 { get; set; } = "200";

    [ObservableProperty]
    public partial string PriceTier3 { get; set; } = "300";

    [ObservableProperty]
    public partial string PriceTier4 { get; set; } = "400";

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LogTailText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DiagnosticsStatusMessage { get; set; } = string.Empty;

    /// <summary>Gets or sets whether runtime verbose debug logging is enabled.</summary>
    public bool IsDebugLoggingEnabled
    {
        get => _diagnosticLoggingService?.IsDebugLoggingEnabled ?? false;
        set
        {
            if (_diagnosticLoggingService is not null && _diagnosticLoggingService.IsDebugLoggingEnabled != value)
            {
                _diagnosticLoggingService.IsDebugLoggingEnabled = value;
                OnPropertyChanged();
                DiagnosticsStatusMessage = value ? "Runtime debug logging enabled." : "Runtime debug logging disabled (Info level).";
            }
        }
    }

    [ObservableProperty]
    public partial bool OverwriteExistingCovers { get; set; } = false;

    [ObservableProperty]
    public partial bool UseSteamMetadataSource { get; set; } = true;

    [ObservableProperty]
    public partial bool UseCheapSharkMetadataSource { get; set; } = true;

    [ObservableProperty]
    public partial bool UseGogMetadataSource { get; set; } = true;

    [ObservableProperty]
    public partial bool UsePcGamingWikiMetadataSource { get; set; } = true;

    [ObservableProperty]
    public partial bool UseWikipediaMetadataSource { get; set; } = true;

    [ObservableProperty]
    public partial bool UseOpenCriticMetadataSource { get; set; } = true;

    [ObservableProperty]
    public partial bool UseLutrisMetadataSource { get; set; } = true;

    [ObservableProperty]
    public partial bool UseGameSystemRequirementsMetadataSource { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDownloadCovers))]
    public partial bool IsDownloadingCovers { get; set; } = false;

    /// <summary>Gets a value indicating whether cover downloading can currently be initiated.</summary>
    public bool CanDownloadCovers => !IsDownloadingCovers;

    public ObservableCollection<string> GameSourceFolders { get; } = [];
    public ObservableCollection<ValidatedSourceFolderItem> GameFolderItems { get; } = [];
    public bool HasNoGameSourceFolders => GameSourceFolders.Count == 0;

    public ObservableCollection<string> AppSourceFolders { get; } = [];
    public ObservableCollection<ValidatedSourceFolderItem> AppFolderItems { get; } = [];
    public bool HasNoAppSourceFolders => AppSourceFolders.Count == 0;

    public ObservableCollection<string> TvAndFilmSourceFolders { get; } = [];
    public ObservableCollection<ValidatedSourceFolderItem> TvAndFilmFolderItems { get; } = [];
    public bool HasNoTvAndFilmSourceFolders => TvAndFilmSourceFolders.Count == 0;

    public ObservableCollection<string> OsImageSourceFolders { get; } = [];
    public ObservableCollection<ValidatedSourceFolderItem> OsImageFolderItems { get; } = [];
    public bool HasNoOsImageSourceFolders => OsImageSourceFolders.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SaveStateLabel))]
    [NotifyPropertyChangedFor(nameof(AllChangesSaved))]
    public partial bool HasUnsavedChanges { get; set; }

    /// <summary>Gets a value indicating whether all settings changes have been saved.</summary>
    public bool AllChangesSaved => !HasUnsavedChanges;

    /// <summary>Gets a human-readable indicator of whether settings have unsaved changes.</summary>
    public string SaveStateLabel => HasUnsavedChanges ? "Unsaved changes" : "All changes saved";

    [ObservableProperty]
    public partial string RufusExecutablePath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string VideoFileExtensions { get; set; } = ".mp4,.mkv,.avi";

    [ObservableProperty]
    public partial string AppFileExtensions { get; set; } = ".exe,.msi,.rar,.zip";

    [ObservableProperty]
    public partial string SelectedNavTag { get; set; } = "General";

    /// <inheritdoc />
    public event EventHandler? CloseRequested;

    /// <inheritdoc />
    public void RequestClose() => CloseRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Initializes a new instance of the <see cref="SettingsViewModel"/> class with required dependencies.
    /// </summary>
    public SettingsViewModel(
        ILogger<SettingsViewModel> logger,
        ISettingsService settingsService,
        IFolderPickerService folderPickerService,
        IFilePickerService filePickerService,
        ISourceFolderValidator sourceFolderValidator,
        IProcessService processService,
        IGameMetadataDownloader gameMetadataDownloader,
        IRufusExecutableResolver rufusExecutableResolver,
        IStartupService startupService,
        IDispatcherService dispatcherService,
        IUpdateService updateService,
        IDialogService dialogService,
        IWindowService windowService,
        IMessenger messenger,
        IDiagnosticLoggingService? diagnosticLoggingService = null,
        ILibraryMaintenanceService? libraryMaintenanceService = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(settingsService);
        ArgumentNullException.ThrowIfNull(folderPickerService);
        ArgumentNullException.ThrowIfNull(filePickerService);
        ArgumentNullException.ThrowIfNull(sourceFolderValidator);
        ArgumentNullException.ThrowIfNull(processService);
        ArgumentNullException.ThrowIfNull(gameMetadataDownloader);
        ArgumentNullException.ThrowIfNull(rufusExecutableResolver);
        ArgumentNullException.ThrowIfNull(startupService);
        ArgumentNullException.ThrowIfNull(dispatcherService);
        ArgumentNullException.ThrowIfNull(updateService);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(windowService);
        ArgumentNullException.ThrowIfNull(messenger);

        _logger = logger;
        _settingsService = settingsService;
        _folderPickerService = folderPickerService;
        _filePickerService = filePickerService;
        _sourceFolderValidator = sourceFolderValidator;
        _processService = processService;
        _gameMetadataDownloader = gameMetadataDownloader;
        _rufusExecutableResolver = rufusExecutableResolver;
        _startupService = startupService;
        _dispatcherService = dispatcherService;
        _updateService = updateService;
        _dialogService = dialogService;
        _windowService = windowService;
        _messenger = messenger;
        _diagnosticLoggingService = diagnosticLoggingService;
        _libraryMaintenanceService = libraryMaintenanceService;

        _allFolderCollections = [GameSourceFolders, AppSourceFolders, TvAndFilmSourceFolders, OsImageSourceFolders];

        GameSourceFolders.CollectionChanged += (_, _) => OnFolderCollectionChanged(GameSourceFolders, GameFolderItems, nameof(HasNoGameSourceFolders));
        AppSourceFolders.CollectionChanged += (_, _) => OnFolderCollectionChanged(AppSourceFolders, AppFolderItems, nameof(HasNoAppSourceFolders));
        TvAndFilmSourceFolders.CollectionChanged += (_, _) => OnFolderCollectionChanged(TvAndFilmSourceFolders, TvAndFilmFolderItems, nameof(HasNoTvAndFilmSourceFolders));
        OsImageSourceFolders.CollectionChanged += (_, _) => OnFolderCollectionChanged(OsImageSourceFolders, OsImageFolderItems, nameof(HasNoOsImageSourceFolders));
    }

    private void OnFolderCollectionChanged(
        ObservableCollection<string> source,
        ObservableCollection<ValidatedSourceFolderItem> items,
        string emptyFlagPropertyName)
    {
        OnPropertyChanged(emptyFlagPropertyName);
        if (!_isLoadingSettings)
        {
            SyncFolderItemsPreservingValidation(source, items);
            RefreshDirtyState();
        }
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnPropertyChanged(e);

        if (_isLoadingSettings || _lastSavedSettings is null)
        {
            return;
        }

        if (e.PropertyName is nameof(StatusMessage)
            or nameof(LogTailText)
            or nameof(DiagnosticsStatusMessage)
            or nameof(IsDebugLoggingEnabled)
            or nameof(HasUnsavedChanges)
            or nameof(AllChangesSaved)
            or nameof(SaveStateLabel)
            or nameof(SelectedNavTag)
            or nameof(IsDownloadingCovers)
            or nameof(CanDownloadCovers)
            or nameof(OverwriteExistingCovers)
            or nameof(VerificationModeIndex)
            or nameof(HasNoGameSourceFolders)
            or nameof(HasNoAppSourceFolders)
            or nameof(HasNoTvAndFilmSourceFolders)
            or nameof(HasNoOsImageSourceFolders))
        {
            return;
        }

        RefreshDirtyState();
    }

    [RelayCommand]
    private void OpenLogsFolder()
    {
        try
        {
            string logFolder = _diagnosticLoggingService?.LogsDirectoryPath ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "EasyCopier",
                "Logs");
            if (Directory.Exists(logFolder))
            {
                _processService.OpenInExplorer(logFolder);
                _logger.LogInformation("Logs folder opened successfully.");
            }
            else
            {
                _logger.LogWarning("Logs folder not found.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or ArgumentException)
        {
            _logger.LogError(ex, "Failed to open logs folder.");
        }
    }

    [RelayCommand]
    private async Task RefreshLogTailAsync()
    {
        if (_diagnosticLoggingService is null)
        {
            return;
        }

        try
        {
            string tail = await _diagnosticLoggingService.ReadLogTailAsync(120);
            LogTailText = string.IsNullOrEmpty(tail) ? "No log entries found yet." : tail;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            DiagnosticsStatusMessage = $"Could not read logs: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ExportDiagnosticZipAsync()
    {
        if (_diagnosticLoggingService is null)
        {
            return;
        }

        Dictionary<string, IList<string>> choices = new() { ["ZIP Archive"] = [".zip"] };
        string? destination = await _filePickerService.PickSaveFileAsync($"EasyCopier-Diagnostics-{DateTime.Now:yyyyMMdd-HHmm}.zip", choices);
        if (string.IsNullOrWhiteSpace(destination))
        {
            return;
        }

        try
        {
            await _diagnosticLoggingService.ExportDiagnosticZipAsync(destination);
            DiagnosticsStatusMessage = $"Exported diagnostics to {Path.GetFileName(destination)}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            DiagnosticsStatusMessage = $"Diagnostic export failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task CleanOrphanedCachesAsync()
    {
        if (_libraryMaintenanceService is null)
        {
            return;
        }

        try
        {
            LibraryCacheCleanupResult result = await _libraryMaintenanceService.CleanOrphanedCachesAsync();
            DiagnosticsStatusMessage = result.DeletedMetadataFolders == 0 && result.DeletedThumbnailFiles == 0
                ? "No orphaned metadata or thumbnail files found."
                : $"Cleaned {result.DeletedMetadataFolders} metadata folder(s) and {result.DeletedThumbnailFiles} thumbnail(s).";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or OperationCanceledException)
        {
            DiagnosticsStatusMessage = $"Cleanup failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task BrowseRufusExecutableAsync()
    {
        StatusMessage = "Opening file picker...";

        string? selectedFile = await _filePickerService.PickOpenFileAsync([".exe"]);

        if (!string.IsNullOrEmpty(selectedFile))
        {
            string resolvedPath = _rufusExecutableResolver.ResolveLatestRufusPath(selectedFile);
            RufusExecutablePath = resolvedPath;
            StatusMessage = $"Selected Rufus executable: {Path.GetFileName(resolvedPath)}";
            _ = await TrySaveSettingsAsync(confirmInaccessibleFolders: false);
        }
        else
        {
            StatusMessage = "No file selected";
        }
    }

    [RelayCommand]
    private void FindDuplicates()
    {
        _windowService.ShowWindow(AppWindowKind.DuplicateManager);
    }

    [RelayCommand]
    private async Task CheckForUpdatesNowAsync()
    {
        StatusMessage = "Checking for updates...";
        _logger.LogInformation("Manual update check triggered from Settings.");

        try
        {
            bool hasUpdate = await _updateService.CheckForUpdatesAsync();

            if (hasUpdate)
            {
                _logger.LogInformation("Manual update check found an update. Starting download...");
                StatusMessage = "Downloading update...";

                UpdateDownloadResult? download = await _updateService.DownloadUpdateAsync();
                if (download is not { Succeeded: true })
                {
                    string failure = download?.ErrorMessage ?? "Failed to download the update.";
                    _logger.LogWarning("Manual update download failed: {Reason}", failure);
                    StatusMessage = failure;
                    await _dialogService.ShowMessageDialogAsync("Update Failed", failure, "OK");
                    return;
                }

                _logger.LogInformation("Manual update download completed.");
                StatusMessage = "Update ready! Please restart the app to apply.";

                await _dialogService.ShowMessageDialogAsync(
                    "Update Ready",
                    "The update has been downloaded successfully. Please close and restart the application to apply the update.",
                    "OK");
            }
            else
            {
                _logger.LogInformation("Manual update check found no updates.");
                StatusMessage = "App is up to date.";

                await _dialogService.ShowMessageDialogAsync(
                    "No Updates",
                    "The application is up to date.",
                    "OK");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException or COMException or NotInstalledException or ChecksumFailedException)
        {
            _logger.LogError(ex, "Error during manual update check");
            StatusMessage = "Failed to check for updates.";

            await _dialogService.ShowMessageDialogAsync(
                "Error",
                "Failed to check for updates. Please try again later.",
                "OK");
        }
    }

    [RelayCommand]
    private async Task DownloadGameInfoAsync()
    {
        if (GameSourceFolders.Count == 0)
        {
            StatusMessage = "No game folders configured";
            return;
        }

        if (_downloadGameInfoCts is not null)
        {
            await _downloadGameInfoCts.CancelAsync();
            _downloadGameInfoCts.Dispose();
        }

        _downloadGameInfoCts = new CancellationTokenSource();
        CancellationToken token = _downloadGameInfoCts.Token;

        IsDownloadingCovers = true;
        StatusMessage = "Downloading game covers and requirements...";

        try
        {
            Progress<string> progress = new(msg => _ = _dispatcherService.TryEnqueue(() => StatusMessage = msg));
            await _gameMetadataDownloader.DownloadGameInfoAsync(GameSourceFolders, progress, OverwriteExistingCovers, token);
            StatusMessage = "Game info download complete";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Game info download canceled.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            StatusMessage = $"Error downloading game info: {ex.Message}";
        }
        finally
        {
            IsDownloadingCovers = false;
            _downloadGameInfoCts?.Dispose();
            _downloadGameInfoCts = null;
        }
    }

    [RelayCommand]
    private async Task CancelDownloadGameInfoAsync()
    {
        if (_downloadGameInfoCts is not null && !_downloadGameInfoCts.IsCancellationRequested)
        {
            StatusMessage = "Canceling download...";
            await _downloadGameInfoCts.CancelAsync();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _downloadGameInfoCts?.Dispose();
        _downloadGameInfoCts = null;
    }

    /// <summary>
    /// Prompts the user to select and append a new source folder for the specified library category type.
    /// </summary>
    public async Task AddNewSourceFolderAsync(SourceFolderCategory category)
    {
        (ObservableCollection<string>? targetFolders, string categoryLabel) = category switch
        {
            SourceFolderCategory.Game => (GameSourceFolders, "game"),
            SourceFolderCategory.App => (AppSourceFolders, "app"),
            SourceFolderCategory.TvAndFilm => (TvAndFilmSourceFolders, "film/tv"),
            SourceFolderCategory.OsImage => (OsImageSourceFolders, "OS image"),
            _ => (null, string.Empty)
        };

        if (targetFolders is not null)
        {
            await AddSourceFolderAsync(targetFolders, categoryLabel);
        }
    }

    [RelayCommand]
    private async Task AddNewSourceFolderAsync(string folderType)
    {
        if (Enum.TryParse(folderType, true, out SourceFolderCategory category))
        {
            await AddNewSourceFolderAsync(category);
        }
    }

    private async Task AddSourceFolderAsync(ObservableCollection<string> targetFolders, string categoryLabel)
    {
        StatusMessage = "Opening folder picker...";

        string? pickedPath = await _folderPickerService.PickFolderAsync();

        if (string.IsNullOrWhiteSpace(pickedPath))
        {
            StatusMessage = "No folder selected";
            return;
        }

        string folderPath = NormalizeFolderPath(pickedPath);

        if (!await _sourceFolderValidator.FolderExistsAsync(folderPath))
        {
            StatusMessage = $"Selected folder does not exist or is not accessible: {folderPath}";
            await _dialogService.ShowMessageDialogAsync("Folder Inaccessible", $"The selected directory '{folderPath}' cannot be accessed or does not exist.");
            return;
        }

        if (targetFolders.Any(existing => string.Equals(NormalizeFolderPath(existing), folderPath, StringComparison.OrdinalIgnoreCase)))
        {
            StatusMessage = "Folder already exists in the list";
            return;
        }

        targetFolders.Add(folderPath);
        StatusMessage = $"Added {categoryLabel} folder: {folderPath}";

        if (!await TrySaveSettingsAsync(confirmInaccessibleFolders: false))
        {
            _ = targetFolders.Remove(folderPath);
        }
    }

    /// <summary>
    /// Trims, resolves to a full path, and removes trailing separators (except for drive roots) so equivalent paths compare equal.
    /// </summary>
    internal static string NormalizeFolderPath(string path)
    {
        string trimmed = path.Trim();

        try
        {
            string fullPath = Path.GetFullPath(trimmed);
            string root = Path.GetPathRoot(fullPath) ?? string.Empty;
            return fullPath.Length > root.Length ? fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : fullPath;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            return trimmed;
        }
    }

    [RelayCommand]
    private async Task RemoveSourceFolderByPathAsync(string folderPath)
    {
        foreach (ObservableCollection<string> collection in _allFolderCollections)
        {
            if (collection.Remove(folderPath))
            {
                StatusMessage = $"Removed: {folderPath}";
                _ = await TrySaveSettingsAsync(confirmInaccessibleFolders: false);
                return;
            }
        }
    }

    [RelayCommand]
    private void OpenDataFolder()
    {
        string? folderPath = Path.GetDirectoryName(_settingsService.GetSettingsFilePath());

        if (string.IsNullOrWhiteSpace(folderPath))
        {
            StatusMessage = "Unable to resolve the data folder";
            return;
        }

        try
        {
            _processService.OpenInExplorer(folderPath);
            StatusMessage = $"Opened data folder: {folderPath}";
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            StatusMessage = $"Unable to open data folder: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        _ = await TrySaveSettingsAsync(confirmInaccessibleFolders: true);
    }

    /// <summary>
    /// Validates and persists the current settings, returning whether they were saved.
    /// </summary>
    /// <param name="confirmInaccessibleFolders">When true, asks the user before saving with missing or inaccessible source folders.</param>
    private async Task<bool> TrySaveSettingsAsync(bool confirmInaccessibleFolders)
    {
        string? priceTierError = GetPriceTierValidationError();
        if (priceTierError is not null)
        {
            StatusMessage = priceTierError;
            await _dialogService.ShowMessageDialogAsync("Invalid Price Tier", priceTierError);
            return false;
        }

        AppSettings settings = GetSettings();

        if (confirmInaccessibleFolders)
        {
            StatusMessage = "Validating folders...";

            IReadOnlyList<SourceFolder> validatedGame = await _sourceFolderValidator.ValidateSourceFoldersAsync(settings.GameSourceFolders);
            IReadOnlyList<SourceFolder> validatedApp = await _sourceFolderValidator.ValidateSourceFoldersAsync(settings.AppSourceFolders);
            IReadOnlyList<SourceFolder> validatedTv = await _sourceFolderValidator.ValidateSourceFoldersAsync(settings.TvAndFilmSourceFolders ?? []);
            IReadOnlyList<SourceFolder> validatedOs = await _sourceFolderValidator.ValidateSourceFoldersAsync(settings.OsImageSourceFolders ?? []);

            List<string> inaccessibleFolders = validatedGame
                .Concat(validatedApp)
                .Concat(validatedTv)
                .Concat(validatedOs)
                .Where(f => !f.IsValid)
                .Select(f => f.FolderPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (inaccessibleFolders.Count > 0)
            {
                string folderList = string.Join("\n", inaccessibleFolders.Select(p => $"• {p}"));
                string prompt = $"The following {inaccessibleFolders.Count} configured source folder(s) are currently inaccessible or do not exist:\n\n{folderList}\n\nDo you want to save anyway?";
                bool proceed = await _dialogService.ShowConfirmationDialogAsync("Inaccessible Source Folders", prompt, "Save Anyway", "Cancel");
                if (!proceed)
                {
                    StatusMessage = "Save cancelled: resolve inaccessible source folders.";
                    return false;
                }
            }
        }

        StatusMessage = "Saving settings...";

        try
        {
            await _settingsService.SaveSettingsAsync(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or SecurityException)
        {
            _logger.LogError(ex, "Failed to save settings.");
            StatusMessage = $"Failed to save settings: {ex.Message}";
            await _dialogService.ShowMessageDialogAsync("Save Failed", $"Settings could not be saved.\n\n{ex.Message}");
            return false;
        }

        _startupService.UpdateStartOnLogon(settings.StartOnLogon);

        (bool sourcePathsUpdated, bool priceTiersUpdated) = ComputeSettingsChanges(_lastSavedSettings, settings);
        _lastSavedSettings = settings;
        HasUnsavedChanges = false;
        _messenger.Send(new SettingsChangedMessage(sourcePathsUpdated, priceTiersUpdated));

        StatusMessage = "Settings saved";
        return true;
    }

    [RelayCommand]
    private void RestorePageDefaults(string pageTag)
    {
        AppSettings defaults = new();

        switch (pageTag)
        {
            case "General":
                AutoScanOnStartup = defaults.AutoScanOnStartup;
                StartOnLogon = defaults.StartOnLogon;
                AutoDownloadUpdates = defaults.AutoDownloadUpdates;
                PlayNotificationSounds = defaults.PlayNotificationSounds;
                ShowDesktopNotifications = defaults.ShowDesktopNotifications;
                MinimizeToTrayOnClose = defaults.MinimizeToTrayOnClose;
                VerificationMode = defaults.VerificationMode;
                StatusMessage = "Restored General settings to defaults (click Apply or Save to keep).";
                break;

            case "Games":
                EnablePricing = defaults.EnablePricing;
                CurrencySymbol = defaults.CurrencySymbol;
                PricePerGb = defaults.PricePerGb.ToString("0.##", CultureInfo.InvariantCulture);
                PriceTier1 = defaults.PriceTier1.ToString(CultureInfo.InvariantCulture);
                PriceTier2 = defaults.PriceTier2.ToString(CultureInfo.InvariantCulture);
                PriceTier3 = defaults.PriceTier3.ToString(CultureInfo.InvariantCulture);
                PriceTier4 = defaults.PriceTier4.ToString(CultureInfo.InvariantCulture);
                OverwriteExistingCovers = false;
                UseSteamMetadataSource = defaults.UseSteamMetadataSource;
                UseCheapSharkMetadataSource = defaults.UseCheapSharkMetadataSource;
                UseGogMetadataSource = defaults.UseGogMetadataSource;
                UsePcGamingWikiMetadataSource = defaults.UsePcGamingWikiMetadataSource;
                UseWikipediaMetadataSource = defaults.UseWikipediaMetadataSource;
                UseOpenCriticMetadataSource = defaults.UseOpenCriticMetadataSource;
                UseLutrisMetadataSource = defaults.UseLutrisMetadataSource;
                UseGameSystemRequirementsMetadataSource = defaults.UseGameSystemRequirementsMetadataSource;
                StatusMessage = "Restored Games pricing and metadata sources to defaults.";
                break;

            case "Apps":
                AppFileExtensions = defaults.AppFileExtensions;
                StatusMessage = "Restored Apps file recognition extensions to defaults.";
                break;

            case "FilmAndTv":
                VideoFileExtensions = defaults.VideoFileExtensions;
                StatusMessage = "Restored Films & TV video file extensions to defaults.";
                break;

            case "OsImages":
                RufusExecutablePath = _rufusExecutableResolver.ResolveLatestRufusPath(string.Empty);
                StatusMessage = "Restored OS Images Rufus path to auto-detected default.";
                break;
        }

        RefreshDirtyState();
    }

    private string? GetPriceTierValidationError()
    {
        (string Label, string Value)[] tiers =
        [
            ("Tier 1", PriceTier1),
            ("Tier 2", PriceTier2),
            ("Tier 3", PriceTier3),
            ("Tier 4", PriceTier4)
        ];

        foreach ((string label, string value) in tiers)
        {
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed < 0)
            {
                return $"Price {label} must be a whole number of zero or more.";
            }
        }

        return null;
    }

    [RelayCommand]
    private async Task SaveAndCloseAsync()
    {
        if (await TrySaveSettingsAsync(confirmInaccessibleFolders: true))
        {
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    partial void OnSelectedNavTagChanged(string value)
    {
    }

    partial void OnStartOnLogonChanged(bool value)
    {
        if (_isUpdatingStartOnLogon)
        {
            return;
        }

        if (value)
        {
            string? executablePath = Environment.ProcessPath;
            string expectedFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "EasyCopier");

            if (string.IsNullOrEmpty(executablePath) || !executablePath.StartsWith(expectedFolder, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "Cannot enable start on logon: Application is not running from {ExpectedFolder}. Current path: {ExecutablePath}",
                    expectedFolder,
                    executablePath);

                _isUpdatingStartOnLogon = true;
                try
                {
                    StartOnLogon = false;
                }
                finally
                {
                    _isUpdatingStartOnLogon = false;
                }

                StatusMessage = "Cannot enable startup. App is not in AppData\\Local\\EasyCopier.";
            }
        }
    }
}

