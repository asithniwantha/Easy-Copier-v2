using System.Collections.ObjectModel;
using System.Globalization;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Models;
using EasyCopier.Shared.UI.Helpers;

namespace EasyCopier.Features.Settings;

/// <summary>
/// Partial class implementation of <see cref="SettingsViewModel"/> providing settings persistence and change diffing.
/// </summary>
public sealed partial class SettingsViewModel
{
    private bool _isLoadingSettings;

    /// <summary>
    /// Asynchronously loads settings from persistent storage and validates configured source library folders.
    /// </summary>
    public async Task LoadSettingsAsync()
    {
        AppSettings settings = await _settingsService.LoadSettingsAsync();
        LoadSettings(settings);

        string latestRufusPath = _rufusExecutableResolver.ResolveLatestRufusPath(RufusExecutablePath);
        if (!string.Equals(latestRufusPath, RufusExecutablePath, StringComparison.OrdinalIgnoreCase))
        {
            RufusExecutablePath = latestRufusPath;
            _ = await TrySaveSettingsAsync(confirmInaccessibleFolders: false);
        }

        IReadOnlyList<SourceFolder> validatedGameFolders = await _sourceFolderValidator.ValidateSourceFoldersAsync(settings.GameSourceFolders);
        IReadOnlyList<SourceFolder> validatedAppFolders = await _sourceFolderValidator.ValidateSourceFoldersAsync(settings.AppSourceFolders);
        IReadOnlyList<SourceFolder> validatedTvFolders = await _sourceFolderValidator.ValidateSourceFoldersAsync(settings.TvAndFilmSourceFolders ?? []);
        IReadOnlyList<SourceFolder> validatedOsFolders = await _sourceFolderValidator.ValidateSourceFoldersAsync(settings.OsImageSourceFolders ?? []);

        ApplyValidationResults(GameFolderItems, validatedGameFolders);
        ApplyValidationResults(AppFolderItems, validatedAppFolders);
        ApplyValidationResults(TvAndFilmFolderItems, validatedTvFolders);
        ApplyValidationResults(OsImageFolderItems, validatedOsFolders);

        int invalidCount = validatedGameFolders.Count(f => !f.IsValid)
            + validatedAppFolders.Count(f => !f.IsValid)
            + validatedTvFolders.Count(f => !f.IsValid)
            + validatedOsFolders.Count(f => !f.IsValid);

        if (invalidCount > 0)
        {
            StatusMessage = $"Warning: {invalidCount} source folder(s) are not accessible";
        }
    }

    /// <summary>
    /// Populates the view model properties and collections from the provided <see cref="AppSettings"/> instance.
    /// </summary>
    public void LoadSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        _isLoadingSettings = true;
        try
        {
            _lastSavedSettings = settings;

            AutoScanOnStartup = settings.AutoScanOnStartup;
            StartOnLogon = settings.StartOnLogon;
            AutoDownloadUpdates = settings.AutoDownloadUpdates;
            PlayNotificationSounds = settings.PlayNotificationSounds;
            ShowDesktopNotifications = settings.ShowDesktopNotifications;
            MinimizeToTrayOnClose = settings.MinimizeToTrayOnClose;
            VerificationMode = settings.VerificationMode;
            UseSteamMetadataSource = settings.UseSteamMetadataSource;
            UseCheapSharkMetadataSource = settings.UseCheapSharkMetadataSource;
            UseGogMetadataSource = settings.UseGogMetadataSource;
            UsePcGamingWikiMetadataSource = settings.UsePcGamingWikiMetadataSource;
            UseWikipediaMetadataSource = settings.UseWikipediaMetadataSource;
            UseOpenCriticMetadataSource = settings.UseOpenCriticMetadataSource;
            UseLutrisMetadataSource = settings.UseLutrisMetadataSource;
            UseGameSystemRequirementsMetadataSource = settings.UseGameSystemRequirementsMetadataSource;
            RufusExecutablePath = settings.RufusExecutablePath ?? string.Empty;
            VideoFileExtensions = settings.VideoFileExtensions ?? ".mp4,.mkv,.avi";
            AppFileExtensions = settings.AppFileExtensions ?? ".exe,.msi,.rar,.zip";
            EnablePricing = settings.EnablePricing;
            CurrencySymbol = string.IsNullOrWhiteSpace(settings.CurrencySymbol) ? "Rs." : settings.CurrencySymbol;
            PricePerGb = settings.PricePerGb.ToString("0.##", CultureInfo.InvariantCulture);
            PriceTier1 = settings.PriceTier1.ToString(CultureInfo.InvariantCulture);
            PriceTier2 = settings.PriceTier2.ToString(CultureInfo.InvariantCulture);
            PriceTier3 = settings.PriceTier3.ToString(CultureInfo.InvariantCulture);
            PriceTier4 = settings.PriceTier4.ToString(CultureInfo.InvariantCulture);

            GameSourceFolders.UpdateFrom(settings.GameSourceFolders);
            AppSourceFolders.UpdateFrom(settings.AppSourceFolders);
            TvAndFilmSourceFolders.UpdateFrom(settings.TvAndFilmSourceFolders ?? []);
            OsImageSourceFolders.UpdateFrom(settings.OsImageSourceFolders ?? []);

            SyncFolderItemsPreservingValidation(GameSourceFolders, GameFolderItems);
            SyncFolderItemsPreservingValidation(AppSourceFolders, AppFolderItems);
            SyncFolderItemsPreservingValidation(TvAndFilmSourceFolders, TvAndFilmFolderItems);
            SyncFolderItemsPreservingValidation(OsImageSourceFolders, OsImageFolderItems);

            HasUnsavedChanges = false;
        }
        finally
        {
            _isLoadingSettings = false;
        }

        OnPropertyChanged(nameof(HasNoGameSourceFolders));
        OnPropertyChanged(nameof(HasNoAppSourceFolders));
        OnPropertyChanged(nameof(HasNoTvAndFilmSourceFolders));
        OnPropertyChanged(nameof(HasNoOsImageSourceFolders));
    }

    /// <summary>
    /// Constructs a new <see cref="AppSettings"/> snapshot from the current view model state.
    /// </summary>
    public AppSettings GetSettings()
    {
        return new AppSettings
        {
            AutoScanOnStartup = AutoScanOnStartup,
            StartOnLogon = StartOnLogon,
            AutoDownloadUpdates = AutoDownloadUpdates,
            PlayNotificationSounds = PlayNotificationSounds,
            ShowDesktopNotifications = ShowDesktopNotifications,
            MinimizeToTrayOnClose = MinimizeToTrayOnClose,
            LastSelectedDrive = _lastSavedSettings?.LastSelectedDrive ?? string.Empty,
            LastScanTime = _lastSavedSettings?.LastScanTime ?? DateTime.MinValue,
            VerificationMode = VerificationMode,
            ScanParallelism = _lastSavedSettings?.ScanParallelism ?? 0,
            UseSteamMetadataSource = UseSteamMetadataSource,
            UseCheapSharkMetadataSource = UseCheapSharkMetadataSource,
            UseGogMetadataSource = UseGogMetadataSource,
            UsePcGamingWikiMetadataSource = UsePcGamingWikiMetadataSource,
            UseWikipediaMetadataSource = UseWikipediaMetadataSource,
            UseOpenCriticMetadataSource = UseOpenCriticMetadataSource,
            UseLutrisMetadataSource = UseLutrisMetadataSource,
            UseGameSystemRequirementsMetadataSource = UseGameSystemRequirementsMetadataSource,
            RufusExecutablePath = RufusExecutablePath,
            VideoFileExtensions = VideoFileExtensions,
            AppFileExtensions = AppFileExtensions,
            EnablePricing = EnablePricing,
            CurrencySymbol = string.IsNullOrWhiteSpace(CurrencySymbol) ? "Rs." : CurrencySymbol.Trim(),
            PricePerGb = double.TryParse(PricePerGb, NumberStyles.Float, CultureInfo.InvariantCulture, out double ppg) && ppg >= 0 ? ppg : 0,
            PriceTier1 = int.TryParse(PriceTier1, out int p1) ? p1 : 100,
            PriceTier2 = int.TryParse(PriceTier2, out int p2) ? p2 : 200,
            PriceTier3 = int.TryParse(PriceTier3, out int p3) ? p3 : 300,
            PriceTier4 = int.TryParse(PriceTier4, out int p4) ? p4 : 400,
            GameSourceFolders = CleanFolderList(GameSourceFolders),
            AppSourceFolders = CleanFolderList(AppSourceFolders),
            TvAndFilmSourceFolders = CleanFolderList(TvAndFilmSourceFolders),
            OsImageSourceFolders = CleanFolderList(OsImageSourceFolders)
        };
    }

    private static List<string> CleanFolderList(IEnumerable<string> folders)
    {
        return [.. folders
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(f => f.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private static (bool SourcePathsUpdated, bool PriceTiersUpdated) ComputeSettingsChanges(AppSettings? previous, AppSettings current)
    {
        if (previous is null)
        {
            return (true, true);
        }

        bool pathsChanged =
            !PathsEqual(previous.GameSourceFolders, current.GameSourceFolders)
            || !PathsEqual(previous.AppSourceFolders, current.AppSourceFolders)
            || !PathsEqual(previous.TvAndFilmSourceFolders, current.TvAndFilmSourceFolders)
            || !PathsEqual(previous.OsImageSourceFolders, current.OsImageSourceFolders)
            || !string.Equals(previous.VideoFileExtensions, current.VideoFileExtensions, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(previous.AppFileExtensions, current.AppFileExtensions, StringComparison.OrdinalIgnoreCase);

        bool pricesChanged =
            previous.EnablePricing != current.EnablePricing
            || !string.Equals(previous.CurrencySymbol, current.CurrencySymbol, StringComparison.Ordinal)
            || Math.Abs(previous.PricePerGb - current.PricePerGb) > 0.0001
            || previous.PriceTier1 != current.PriceTier1
            || previous.PriceTier2 != current.PriceTier2
            || previous.PriceTier3 != current.PriceTier3
            || previous.PriceTier4 != current.PriceTier4;

        return (pathsChanged, pricesChanged);
    }

    private static bool PathsEqual(IReadOnlyList<string>? left, IReadOnlyList<string>? right)
    {
        IReadOnlyList<string> a = left ?? [];
        IReadOnlyList<string> b = right ?? [];
        return a.Count == b.Count && a.SequenceEqual(b, StringComparer.OrdinalIgnoreCase);
    }

    private static void SyncFolderItemsPreservingValidation(
        ObservableCollection<string> source,
        ObservableCollection<ValidatedSourceFolderItem> target)
    {
        Dictionary<string, ValidatedSourceFolderItem> existingByPath = target
            .GroupBy(i => i.FolderPath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        List<ValidatedSourceFolderItem> updated = new(source.Count);
        foreach (string path in source)
        {
            if (existingByPath.TryGetValue(path, out ValidatedSourceFolderItem? existing))
            {
                updated.Add(existing);
            }
            else
            {
                updated.Add(ValidatedSourceFolderItem.Create(path, isValid: true));
            }
        }

        target.UpdateFrom(updated);
    }

    private static void ApplyValidationResults(
        ObservableCollection<ValidatedSourceFolderItem> target,
        IReadOnlyList<SourceFolder> validated)
    {
        List<ValidatedSourceFolderItem> items = new(validated.Count);
        foreach (SourceFolder folder in validated)
        {
            items.Add(ValidatedSourceFolderItem.Create(folder.FolderPath, folder.IsValid));
        }

        target.UpdateFrom(items);
    }

    private void RefreshDirtyState()
    {
        if (_lastSavedSettings is null)
        {
            HasUnsavedChanges = false;
            return;
        }

        if (GetPriceTierValidationError() is not null)
        {
            HasUnsavedChanges = true;
            return;
        }

        AppSettings current = GetSettings();
        (bool pathsChanged, bool pricesChanged) = ComputeSettingsChanges(_lastSavedSettings, current);
        bool otherChanged =
            _lastSavedSettings.AutoScanOnStartup != current.AutoScanOnStartup
            || _lastSavedSettings.StartOnLogon != current.StartOnLogon
            || _lastSavedSettings.AutoDownloadUpdates != current.AutoDownloadUpdates
            || _lastSavedSettings.PlayNotificationSounds != current.PlayNotificationSounds
            || _lastSavedSettings.ShowDesktopNotifications != current.ShowDesktopNotifications
            || _lastSavedSettings.MinimizeToTrayOnClose != current.MinimizeToTrayOnClose
            || _lastSavedSettings.VerificationMode != current.VerificationMode
            || !string.Equals(_lastSavedSettings.RufusExecutablePath ?? string.Empty, current.RufusExecutablePath ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            || _lastSavedSettings.UseSteamMetadataSource != current.UseSteamMetadataSource
            || _lastSavedSettings.UseCheapSharkMetadataSource != current.UseCheapSharkMetadataSource
            || _lastSavedSettings.UseGogMetadataSource != current.UseGogMetadataSource
            || _lastSavedSettings.UsePcGamingWikiMetadataSource != current.UsePcGamingWikiMetadataSource
            || _lastSavedSettings.UseWikipediaMetadataSource != current.UseWikipediaMetadataSource
            || _lastSavedSettings.UseOpenCriticMetadataSource != current.UseOpenCriticMetadataSource
            || _lastSavedSettings.UseLutrisMetadataSource != current.UseLutrisMetadataSource
            || _lastSavedSettings.UseGameSystemRequirementsMetadataSource != current.UseGameSystemRequirementsMetadataSource;

        HasUnsavedChanges = pathsChanged || pricesChanged || otherChanged;
    }
}

