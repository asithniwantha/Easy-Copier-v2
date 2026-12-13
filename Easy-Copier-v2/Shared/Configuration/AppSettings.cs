namespace EasyCopier.Shared.Configuration;

/// <summary>
/// Holds application configuration and user preference settings.
/// </summary>
public class AppSettings
{
    /// <summary>Gets or sets the list of source directory paths for game libraries.</summary>
    public List<string> GameSourceFolders { get; set; } = [];

    /// <summary>Gets or sets the list of source directory paths for app libraries.</summary>
    public List<string> AppSourceFolders { get; set; } = [];

    /// <summary>Gets or sets the list of source directory paths for TV and film libraries.</summary>
    public List<string> TvAndFilmSourceFolders { get; set; } = [];

    /// <summary>Gets or sets the list of source directory paths for OS image libraries.</summary>
    public List<string> OsImageSourceFolders { get; set; } = [];

    /// <summary>Gets or sets the file path to the Rufus executable for bootable USB creation (empty triggers PATH/WinGet auto-discovery).</summary>
    public string RufusExecutablePath { get; set; } = string.Empty;

    /// <summary>Gets or sets comma-separated video file extension filters.</summary>
    public string VideoFileExtensions { get; set; } = ".mp4,.mkv,.avi";

    /// <summary>Gets or sets comma-separated app file extension filters.</summary>
    public string AppFileExtensions { get; set; } = ".exe,.msi,.rar,.zip";

    /// <summary>Gets or sets a value indicating whether to auto-scan library folders at application startup.</summary>
    public bool AutoScanOnStartup { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether the application should launch automatically at Windows logon.</summary>
    public bool StartOnLogon { get; set; }

    /// <summary>Gets or sets a value indicating whether updates should be downloaded automatically when available.</summary>
    public bool AutoDownloadUpdates { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether sound effects play on completion/failure events.</summary>
    public bool PlayNotificationSounds { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether Windows toast notifications are enabled.</summary>
    public bool ShowDesktopNotifications { get; set; } = true;

    /// <summary>Gets or sets the drive letter of the last selected destination drive.</summary>
    public string LastSelectedDrive { get; set; } = string.Empty;

    /// <summary>Gets or sets the timestamp of the last library scan.</summary>
    public DateTime LastScanTime { get; set; } = DateTime.MinValue;

    /// <summary>Gets or sets a value indicating whether item copy pricing is enabled and displayed.</summary>
    public bool EnablePricing { get; set; } = true;

    /// <summary>Gets or sets the currency symbol or prefix displayed alongside prices (e.g., "Rs.", "$").</summary>
    public string CurrencySymbol { get; set; } = "Rs.";

    /// <summary>Gets or sets the per-GB copy price when greater than zero; zero uses size bracket tiers.</summary>
    public double PricePerGb { get; set; }

    /// <summary>Gets or sets the base price for tier 1 content (e.g., &lt; 5 GB).</summary>
    public int PriceTier1 { get; set; } = 100;

    /// <summary>Gets or sets the price for tier 2 content (e.g., 5-10 GB).</summary>
    public int PriceTier2 { get; set; } = 200;

    /// <summary>Gets or sets the price for tier 3 content (e.g., 10-16 GB).</summary>
    public int PriceTier3 { get; set; } = 300;

    /// <summary>Gets or sets the price for tier 4 content (e.g., &gt; 16 GB).</summary>
    public int PriceTier4 { get; set; } = 400;

    /// <summary>Gets or sets the post-copy data verification strategy.</summary>
    public CopyVerificationMode VerificationMode { get; set; } = CopyVerificationMode.QuickSizeAndCount;

    /// <summary>Gets or sets whether transfers use the managed pooled-buffer copy engine (enabling per-file failure isolation and fast cancellation) instead of SHFileOperation.</summary>
    public bool UseManagedCopyEngine { get; set; } = true;

    /// <summary>Gets or sets the maximum number of active copy jobs permitted to read from the same source drive concurrently.</summary>
    public int MaxConcurrentReadsPerSourceDrive { get; set; } = 1;

    /// <summary>Gets or sets a value indicating whether closing the main window minimizes to the system tray when transfers are active.</summary>
    public bool MinimizeToTrayOnClose { get; set; } = true;

    /// <summary>Gets or sets the maximum concurrent folder scan workers (<c>0</c> selects automatic CPU-scaled parallelism).</summary>
    public int ScanParallelism { get; set; }

    /// <summary>Gets or sets whether Steam is enabled for game metadata and cover downloads.</summary>
    public bool UseSteamMetadataSource { get; set; } = true;

    /// <summary>Gets or sets whether CheapShark is enabled for game metadata and cover downloads.</summary>
    public bool UseCheapSharkMetadataSource { get; set; } = true;

    /// <summary>Gets or sets whether GOG is enabled for cover downloads.</summary>
    public bool UseGogMetadataSource { get; set; } = true;

    /// <summary>Gets or sets whether PCGamingWiki is enabled for cover downloads.</summary>
    public bool UsePcGamingWikiMetadataSource { get; set; } = true;

    /// <summary>Gets or sets whether Wikipedia is enabled for cover downloads.</summary>
    public bool UseWikipediaMetadataSource { get; set; } = true;

    /// <summary>Gets or sets whether OpenCritic is enabled for cover downloads.</summary>
    public bool UseOpenCriticMetadataSource { get; set; } = true;

    /// <summary>Gets or sets whether Lutris is enabled for cover downloads.</summary>
    public bool UseLutrisMetadataSource { get; set; } = true;

    /// <summary>Gets or sets whether GameSystemRequirements is enabled for cover downloads.</summary>
    public bool UseGameSystemRequirementsMetadataSource { get; set; } = true;

    /// <summary>Gets or sets saved customer order presets (named bundles of item paths).</summary>
    public List<OrderPreset> OrderPresets { get; set; } = [];

    /// <summary>
    /// Creates a deep copy of this <see cref="AppSettings"/> instance so callers cannot mutate shared cached state.
    /// </summary>
    public AppSettings Clone() => new()
    {
        GameSourceFolders = [.. GameSourceFolders ?? []],
        AppSourceFolders = [.. AppSourceFolders ?? []],
        TvAndFilmSourceFolders = [.. TvAndFilmSourceFolders ?? []],
        OsImageSourceFolders = [.. OsImageSourceFolders ?? []],
        OrderPresets = [.. (OrderPresets ?? []).Select(p => p with { ItemPaths = p.ItemPaths.ToArray() })],
        RufusExecutablePath = RufusExecutablePath,
        VideoFileExtensions = VideoFileExtensions,
        AppFileExtensions = AppFileExtensions,
        AutoScanOnStartup = AutoScanOnStartup,
        StartOnLogon = StartOnLogon,
        AutoDownloadUpdates = AutoDownloadUpdates,
        PlayNotificationSounds = PlayNotificationSounds,
        ShowDesktopNotifications = ShowDesktopNotifications,
        LastSelectedDrive = LastSelectedDrive,
        LastScanTime = LastScanTime,
        EnablePricing = EnablePricing,
        CurrencySymbol = CurrencySymbol,
        PricePerGb = PricePerGb,
        PriceTier1 = PriceTier1,
        PriceTier2 = PriceTier2,
        PriceTier3 = PriceTier3,
        PriceTier4 = PriceTier4,
        VerificationMode = VerificationMode,
        UseManagedCopyEngine = UseManagedCopyEngine,
        MaxConcurrentReadsPerSourceDrive = MaxConcurrentReadsPerSourceDrive,
        MinimizeToTrayOnClose = MinimizeToTrayOnClose,
        ScanParallelism = ScanParallelism,
        UseSteamMetadataSource = UseSteamMetadataSource,
        UseCheapSharkMetadataSource = UseCheapSharkMetadataSource,
        UseGogMetadataSource = UseGogMetadataSource,
        UsePcGamingWikiMetadataSource = UsePcGamingWikiMetadataSource,
        UseWikipediaMetadataSource = UseWikipediaMetadataSource,
        UseOpenCriticMetadataSource = UseOpenCriticMetadataSource,
        UseLutrisMetadataSource = UseLutrisMetadataSource,
        UseGameSystemRequirementsMetadataSource = UseGameSystemRequirementsMetadataSource
    };
}

