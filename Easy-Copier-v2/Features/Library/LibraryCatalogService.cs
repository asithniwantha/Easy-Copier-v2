using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Security;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.Library.Models;
using EasyCopier.Features.Library.Scanning;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Platform;
using EasyCopier.Shared.UI.Helpers;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.Library;

/// <summary>
/// Owns scanned core library collections (Games, Apps, Films/TV), persistent cache validation,
/// and filtering/sorting independently of the top-level Shell ViewModel.
/// </summary>
public sealed partial class LibraryCatalogService
    : ObservableRecipient, ILibraryCatalogService, IRecipient<SettingsChangedMessage>
{
    private const long ProgressThrottleMilliseconds = 100;
    private const int StreamFlushIntervalMilliseconds = 250;
    private static readonly TimeSpan LazyDeepValidationInterval = TimeSpan.FromHours(24);

    private readonly ISettingsService _settingsService;
    private readonly ILibraryScannerService _libraryScannerService;
    private readonly ILibraryCacheService _libraryCacheService;
    private readonly ILibraryFilterService _libraryFilterService;
    private readonly IDispatcherService _dispatcherService;
    private readonly ILogger<LibraryCatalogService> _logger;

    private readonly List<GameEntry> _allGames = [];
    private readonly List<GameEntry> _allApps = [];
    private readonly List<GameEntry> _allTvAndFilms = [];

    private CancellationTokenSource? _scanCancellationTokenSource;
    private CancellationTokenSource? _validationCancellationTokenSource;
    private int _isDisposed;

    /// <inheritdoc />
    public ObservableCollection<GameEntry> Games { get; } = new BulkObservableCollection<GameEntry>();

    /// <inheritdoc />
    public ObservableCollection<GameEntry> Apps { get; } = new BulkObservableCollection<GameEntry>();

    /// <inheritdoc />
    public ObservableCollection<GameEntry> TvAndFilms { get; } = new BulkObservableCollection<GameEntry>();

    /// <inheritdoc />
    public IReadOnlyList<GameCategory> AvailableCategories { get; } = Enum.GetValues<GameCategory>();

    /// <inheritdoc />
    public IReadOnlyList<RecentlyAddedFilter> AvailableRecentlyAddedFilters { get; } = Enum.GetValues<RecentlyAddedFilter>();

    /// <inheritdoc />
    public IReadOnlyList<TvAndFilmsSortOption> AvailableTvAndFilmsSortOptions { get; } = Enum.GetValues<TvAndFilmsSortOption>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGamesEmpty))]
    [NotifyPropertyChangedFor(nameof(IsAppsEmpty))]
    [NotifyPropertyChangedFor(nameof(IsTvAndFilmsEmpty))]
    public partial bool IsScanning { get; set; }

    [ObservableProperty]
    public partial int ScannedItemsCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyGamesMessage))]
    public partial bool HasGameFoldersConfigured { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyAppsMessage))]
    public partial bool HasAppFoldersConfigured { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTvAndFilmsMessage))]
    public partial bool HasTvAndFilmFoldersConfigured { get; set; } = true;

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyGamesMessage))]
    public partial GameCategory SelectedCategory { get; set; } = GameCategory.All;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyGamesMessage))]
    public partial RecentlyAddedFilter SelectedRecentlyAddedFilter { get; set; } = RecentlyAddedFilter.All;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyGamesMessage))]
    public partial string GamesSearchText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyAppsMessage))]
    public partial string AppsSearchText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTvAndFilmsMessage))]
    public partial string TvAndFilmsSearchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial TvAndFilmsSortOption SelectedTvAndFilmsSortOption { get; set; } = TvAndFilmsSortOption.DateCreated;

    [ObservableProperty]
    public partial bool IsTvAndFilmsSortAscending { get; set; } = false;

    /// <inheritdoc />
    public bool IsGamesEmpty => !IsScanning && Games.Count == 0;

    /// <inheritdoc />
    public bool IsAppsEmpty => !IsScanning && Apps.Count == 0;

    /// <inheritdoc />
    public bool IsTvAndFilmsEmpty => !IsScanning && TvAndFilms.Count == 0;

    /// <inheritdoc />
    public string EmptyGamesMessage => FormattingHelpers.FormatEmptyLibraryMessage(
        "games",
        "game",
        GamesSearchText,
        HasGameFoldersConfigured,
        SelectedCategory != GameCategory.All);

    /// <inheritdoc />
    public string EmptyAppsMessage => FormattingHelpers.FormatEmptyLibraryMessage(
        "apps",
        "app",
        AppsSearchText,
        HasAppFoldersConfigured,
        hasCategoryFilter: false);

    /// <inheritdoc />
    public string EmptyTvAndFilmsMessage => FormattingHelpers.FormatEmptyLibraryMessage(
        "films/TV series",
        "film/TV",
        TvAndFilmsSearchText,
        HasTvAndFilmFoldersConfigured,
        hasCategoryFilter: false);

    /// <inheritdoc />
    public void ClearFiltersForCategory(LibraryCategory category)
    {
        switch (category)
        {
            case LibraryCategory.Game:
                GamesSearchText = string.Empty;
                SelectedCategory = GameCategory.All;
                SelectedRecentlyAddedFilter = RecentlyAddedFilter.All;
                break;
            case LibraryCategory.App:
                AppsSearchText = string.Empty;
                break;
            case LibraryCategory.TvAndFilm:
                TvAndFilmsSearchText = string.Empty;
                break;
        }
    }

    /// <inheritdoc />
    public void RequestAddFolder(LibraryCategory category)
    {
        string key = category switch
        {
            LibraryCategory.Game => "Game",
            LibraryCategory.App => "App",
            LibraryCategory.TvAndFilm => "TvAndFilm",
            LibraryCategory.OsImage => "OsImage",
            _ => "Game"
        };

        _ = Messenger.Send(new RequestAddSourceFolderMessage(key));
    }

    /// <inheritdoc />
    public IRelayCommand ToggleTvAndFilmsSortDirectionCommand => ToggleTvAndFilmsSortDirectionInternalCommand;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryCatalogService"/> class.
    /// </summary>
    public LibraryCatalogService(
        ISettingsService settingsService,
        ILibraryScannerService libraryScannerService,
        ILibraryCacheService libraryCacheService,
        ILibraryFilterService libraryFilterService,
        IDispatcherService dispatcherService,
        IMessenger messenger,
        ILogger<LibraryCatalogService> logger)
        : base(messenger)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _libraryScannerService = libraryScannerService ?? throw new ArgumentNullException(nameof(libraryScannerService));
        _libraryCacheService = libraryCacheService ?? throw new ArgumentNullException(nameof(libraryCacheService));
        _libraryFilterService = libraryFilterService ?? throw new ArgumentNullException(nameof(libraryFilterService));
        _dispatcherService = dispatcherService ?? throw new ArgumentNullException(nameof(dispatcherService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        IsActive = true;
    }

    protected override void OnActivated()
    {
        Messenger.Register<SettingsChangedMessage>(this);
    }

    protected override void OnDeactivated()
    {
        Messenger.UnregisterAll(this);
    }

    partial void OnGamesSearchTextChanged(string value) => ApplyGamesFilter();

    partial void OnAppsSearchTextChanged(string value) => ApplyAppsFilter();

    partial void OnTvAndFilmsSearchTextChanged(string value) => ApplyTvAndFilmsFilter();

    partial void OnSelectedCategoryChanged(GameCategory value)
    {
        ApplyGamesFilter();
    }

    partial void OnSelectedRecentlyAddedFilterChanged(RecentlyAddedFilter value)
    {
        ApplyGamesFilter();
    }

    partial void OnSelectedTvAndFilmsSortOptionChanged(TvAndFilmsSortOption value)
    {
        IsTvAndFilmsSortAscending = value switch
        {
            TvAndFilmsSortOption.Name => true,
            TvAndFilmsSortOption.DateCreated => false,
            _ => true
        };
        ApplyTvAndFilmsFilter();
    }

    partial void OnIsTvAndFilmsSortAscendingChanged(bool value) => ApplyTvAndFilmsFilter();

    [RelayCommand]
    private void ToggleTvAndFilmsSortDirectionInternal()
    {
        IsTvAndFilmsSortAscending = !IsTvAndFilmsSortAscending;
    }

    /// <inheritdoc />
    public IReadOnlyList<GameEntry> GetCachedCoreSnapshot() =>
        _allGames.Count + _allApps.Count + _allTvAndFilms.Count > 0
            ? (GameEntry[])[.. _allGames, .. _allApps, .. _allTvAndFilms]
            : Array.Empty<GameEntry>();

    /// <inheritdoc />
    public async Task<bool> UpdateEntryMetadataAsync(
        string folderPath,
        string? newCoverImagePath,
        IReadOnlyList<GameCategory>? newCategories,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || Volatile.Read(ref _isDisposed) != 0)
        {
            return false;
        }

        string targetNormalized = NormalizePath(folderPath);
        List<GameEntry>? snapshotEntries = null;

        bool updated = false;
        void ApplyInPlace()
        {
            if (TryUpdateEntryInList(_allGames, targetNormalized, newCoverImagePath, newCategories))
            {
                ApplyGamesFilter();
                updated = true;
            }
            else if (TryUpdateEntryInList(_allApps, targetNormalized, newCoverImagePath, newCategories))
            {
                ApplyAppsFilter();
                updated = true;
            }
            else if (TryUpdateEntryInList(_allTvAndFilms, targetNormalized, newCoverImagePath, newCategories))
            {
                ApplyTvAndFilmsFilter();
                updated = true;
            }

            if (updated)
            {
                snapshotEntries = [.. _allGames, .. _allApps, .. _allTvAndFilms];
            }
        }

        if (_dispatcherService.HasThreadAccess)
        {
            ApplyInPlace();
        }
        else
        {
            TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = _dispatcherService.TryEnqueue(() =>
            {
                ApplyInPlace();
                _ = tcs.TrySetResult();
            });
            await tcs.Task.ConfigureAwait(false);
        }

        if (!updated || snapshotEntries is null)
        {
            return false;
        }

        try
        {
            AppSettings settings = await _settingsService.LoadSettingsAsync().ConfigureAwait(false);
            _ = await _libraryCacheService.CreateAndSaveSnapshotAsync(snapshotEntries, settings).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or SecurityException)
        {
            _logger.LogWarning(ex, "Could not persist library cache after manual metadata edit for {Path}.", folderPath);
        }

        return true;
    }

    private static bool TryUpdateEntryInList(
        List<GameEntry> list,
        string normalizedFolderPath,
        string? newCoverImagePath,
        IReadOnlyList<GameCategory>? newCategories)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(NormalizePath(list[i].FolderPath), normalizedFolderPath, StringComparison.OrdinalIgnoreCase))
            {
                GameEntry existing = list[i];
                list[i] = existing with
                {
                    CoverImagePath = string.IsNullOrWhiteSpace(newCoverImagePath) ? existing.CoverImagePath : newCoverImagePath,
                    Categories = newCategories is { Count: > 0 } ? newCategories : existing.Categories
                };
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            AppSettings settings = await _settingsService.LoadSettingsAsync().ConfigureAwait(false);
            _ = _dispatcherService.TryEnqueue(() => UpdateConfiguredFolderFlags(settings));
            LibraryCacheSnapshot? cache = await _libraryCacheService.LoadCacheAsync().ConfigureAwait(false);

            if (cache != null)
            {
                _ = _dispatcherService.TryEnqueue(() =>
                {
                    _allGames.Clear();
                    _allGames.AddRange(cache.Games ?? []);
                    _allApps.Clear();
                    _allApps.AddRange(cache.Apps ?? []);
                    _allTvAndFilms.Clear();
                    _allTvAndFilms.AddRange(cache.TvAndFilms ?? []);
                    ApplyAllFilters();
                    StatusMessage = $"Loaded cached library: {_allGames.Count} game(s), {_allApps.Count} app(s), {_allTvAndFilms.Count} film/TV(s)";
                });

                await ValidateAndRefreshCacheAsync(cache, settings, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (settings.AutoScanOnStartup && HasCoreSourceFolders(settings))
            {
                await ScanLibraryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Library initialization was cancelled.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or SecurityException)
        {
            _logger.LogError(ex, "Error during library initialization.");
            _ = _dispatcherService.TryEnqueue(() => StatusMessage = $"Library load error: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public async Task ScanLibraryAsync(CancellationToken cancellationToken = default)
    {
        CancelAndReplaceTokenSource(ref _validationCancellationTokenSource, null);

        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancelAndReplaceTokenSource(ref _scanCancellationTokenSource, linkedCts);

        try
        {
            CancellationToken token = linkedCts.Token;

            _ = _dispatcherService.TryEnqueue(() =>
            {
                IsScanning = true;
                ScannedItemsCount = 0;
                _allGames.Clear();
                _allApps.Clear();
                _allTvAndFilms.Clear();
                Games.Clear();
                Apps.Clear();
                TvAndFilms.Clear();
                OnPropertyChanged(nameof(IsGamesEmpty));
                OnPropertyChanged(nameof(IsAppsEmpty));
                OnPropertyChanged(nameof(IsTvAndFilmsEmpty));
            });

            AppSettings settings = await _settingsService.LoadSettingsAsync().ConfigureAwait(false);
            _ = _dispatcherService.TryEnqueue(() => UpdateConfiguredFolderFlags(settings));
            if (!HasCoreSourceFolders(settings))
            {
                await _libraryCacheService.InvalidateCacheAsync().ConfigureAwait(false);
                _ = _dispatcherService.TryEnqueue(() =>
                {
                    StatusMessage = "No source folders configured. Please add folders in Settings.";
                });
                return;
            }

            Progress<string> progress = CreateThrottledProgress();

            ScanStream stream = new();

            _libraryScannerService.InvalidateStatsCache(null);
            (IReadOnlyList<GameEntry> games, IReadOnlyList<GameEntry> apps, IReadOnlyList<GameEntry> tvAndFilms) =
                await _libraryScannerService.ScanCoreLibrariesAsync(
                    settings,
                    progress,
                    entry => QueueScannedEntry(stream, entry, token),
                    token).ConfigureAwait(false);

            // A newer scan owns the lists now; publishing this scan's results would overwrite them.
            token.ThrowIfCancellationRequested();

            _ = _dispatcherService.TryEnqueue(() =>
            {
                stream.IsCompleted = true;
                stream.Pending.Clear();

                _allGames.Clear();
                _allGames.AddRange(games);
                _allApps.Clear();
                _allApps.AddRange(apps);
                _allTvAndFilms.Clear();
                _allTvAndFilms.AddRange(tvAndFilms);

                ScannedItemsCount = _allGames.Count + _allApps.Count + _allTvAndFilms.Count;
                ApplyAllFilters();

                StatusMessage = _allGames.Count == 0 && _allApps.Count == 0 && _allTvAndFilms.Count == 0
                    ? "No items found in configured folders"
                    : $"Found {_allGames.Count} game(s), {_allApps.Count} app(s), {_allTvAndFilms.Count} film/TV(s)";
            });

            AppSettings latestSettings = await _settingsService.LoadSettingsAsync().ConfigureAwait(false);
            latestSettings.LastScanTime = DateTime.Now;
            await _settingsService.SaveSettingsAsync(latestSettings).ConfigureAwait(false);

            List<GameEntry> allEntries = [.. games, .. apps, .. tvAndFilms];
            string? snapshotWarning = await _libraryCacheService.CreateAndSaveSnapshotAsync(allEntries, latestSettings).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(snapshotWarning))
            {
                _ = _dispatcherService.TryEnqueue(() => StatusMessage = snapshotWarning);
            }
        }
        catch (OperationCanceledException)
        {
            _ = _dispatcherService.TryEnqueue(() => StatusMessage = "Scan cancelled");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or SecurityException)
        {
            _logger.LogError(ex, "Error during library scan.");
            _ = _dispatcherService.TryEnqueue(() => StatusMessage = $"Scan error: {ex.Message}");
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref _scanCancellationTokenSource, null, linkedCts);
            _ = _dispatcherService.TryEnqueue(() =>
            {
                IsScanning = false;
                OnPropertyChanged(nameof(IsGamesEmpty));
                OnPropertyChanged(nameof(IsAppsEmpty));
                OnPropertyChanged(nameof(IsTvAndFilmsEmpty));
            });
        }
    }

    /// <inheritdoc />
    public void Receive(SettingsChangedMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (message.SourcePathsUpdated && Volatile.Read(ref _isDisposed) == 0)
        {
            _ = _dispatcherService.TryEnqueue(() => ScanLibraryAsync());
        }
    }

    private Progress<string> CreateThrottledProgress()
    {
        long lastProgressTicks = 0;
        return new Progress<string>(message =>
        {
            // Scanning reports per item from several threads; coalesce to avoid flooding the UI dispatcher.
            long now = Environment.TickCount64;
            long previous = Interlocked.Read(ref lastProgressTicks);
            if (now - previous < ProgressThrottleMilliseconds
                || Interlocked.CompareExchange(ref lastProgressTicks, now, previous) != previous)
            {
                return;
            }

            _ = _dispatcherService.TryEnqueue(() => StatusMessage = message);
        });
    }

    private async Task ValidateAndRefreshCacheAsync(
        LibraryCacheSnapshot cache,
        AppSettings settings,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancelAndReplaceTokenSource(ref _validationCancellationTokenSource, linkedCts);

        try
        {
            CacheValidationOutcome validationResult = await _libraryCacheService
                .ValidateCacheAsync(cache, settings, linkedCts.Token)
                .ConfigureAwait(false);

            if (Volatile.Read(ref _isDisposed) != 0)
            {
                return;
            }

            if (validationResult.Result == CacheValidationResult.Valid)
            {
                if (DateTime.Now - cache.CachedAt >= LazyDeepValidationInterval)
                {
                    CacheValidationOutcome deepResult = await _libraryCacheService
                        .ValidateCacheDeepAsync(cache, settings, linkedCts.Token)
                        .ConfigureAwait(false);

                    if (Volatile.Read(ref _isDisposed) != 0)
                    {
                        return;
                    }

                    if (deepResult.Result == CacheValidationResult.ItemsChanged && deepResult.ChangedItems.Count > 0)
                    {
                        await RefreshChangedItemsAsync(cache, settings, deepResult.ChangedItems, linkedCts.Token).ConfigureAwait(false);
                        return;
                    }
                }

                _ = _dispatcherService.TryEnqueue(() =>
                {
                    StatusMessage = $"Library is up to date: {_allGames.Count} game(s), {_allApps.Count} app(s), {_allTvAndFilms.Count} film/TV(s)";
                });
                return;
            }

            if (validationResult.Result == CacheValidationResult.ItemsChanged && validationResult.ChangedItems.Count > 0)
            {
                await RefreshChangedItemsAsync(cache, settings, validationResult.ChangedItems, linkedCts.Token).ConfigureAwait(false);
                return;
            }

            _ = _dispatcherService.TryEnqueue(() =>
            {
                StatusMessage = "Changes detected - Rescanning library...";
            });

            await ScanLibraryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Library cache validation was cancelled.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or SecurityException)
        {
            _logger.LogWarning(ex, "Error validating library cache.");
            _ = _dispatcherService.TryEnqueue(() => StatusMessage = $"Validation error: {ex.Message}");
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref _validationCancellationTokenSource, null, linkedCts);
        }
    }

    private async Task RefreshChangedItemsAsync(
        LibraryCacheSnapshot cache,
        AppSettings settings,
        IReadOnlyList<string> changedItems,
        CancellationToken cancellationToken)
    {
        HashSet<string> normalizedChanged = new(changedItems.Select(NormalizePath), StringComparer.OrdinalIgnoreCase);

        _ = _dispatcherService.TryEnqueue(() =>
        {
            IsScanning = true;
            StatusMessage = $"Updating {normalizedChanged.Count} changed library item(s)...";
        });

        try
        {
            Dictionary<string, LibraryCategory> cachedCategories = new(StringComparer.OrdinalIgnoreCase);
            foreach (GameEntry cached in (cache.Games ?? []).Concat(cache.Apps ?? []).Concat(cache.TvAndFilms ?? []))
            {
                cachedCategories.TryAdd(NormalizePath(cached.FolderPath), cached.Category);
            }

            List<string> gamePaths = [];
            List<string> appPaths = [];
            List<string> tvPaths = [];

            foreach (string normalizedPath in normalizedChanged)
            {
                if (!Directory.Exists(normalizedPath) && !File.Exists(normalizedPath))
                {
                    continue;
                }

                LibraryCategory? category = cachedCategories.TryGetValue(normalizedPath, out LibraryCategory existingCat)
                    ? existingCat
                    : DetermineCategoryForPath(normalizedPath, settings);

                switch (category)
                {
                    case LibraryCategory.Game:
                        gamePaths.Add(normalizedPath);
                        break;
                    case LibraryCategory.App:
                        appPaths.Add(normalizedPath);
                        break;
                    case LibraryCategory.TvAndFilm:
                        tvPaths.Add(normalizedPath);
                        break;
                    default:
                        break;
                }
            }

            Progress<string> progress = CreateThrottledProgress();

            _libraryScannerService.InvalidateStatsCache(normalizedChanged);

            Task<IReadOnlyList<GameEntry>> gamesTask = gamePaths.Count > 0
                ? _libraryScannerService.ScanItemsAsync(gamePaths, LibraryCategory.Game, settings, progress, cancellationToken)
                : Task.FromResult<IReadOnlyList<GameEntry>>([]);
            Task<IReadOnlyList<GameEntry>> appsTask = appPaths.Count > 0
                ? _libraryScannerService.ScanItemsAsync(appPaths, LibraryCategory.App, settings, progress, cancellationToken)
                : Task.FromResult<IReadOnlyList<GameEntry>>([]);
            Task<IReadOnlyList<GameEntry>> tvTask = tvPaths.Count > 0
                ? _libraryScannerService.ScanItemsAsync(tvPaths, LibraryCategory.TvAndFilm, settings, progress, cancellationToken)
                : Task.FromResult<IReadOnlyList<GameEntry>>([]);

            IReadOnlyList<GameEntry>[] rescanned = await Task.WhenAll(gamesTask, appsTask, tvTask).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            List<GameEntry> updatedGames = MergeIncrementalEntries(cache.Games, rescanned[0], normalizedChanged);
            List<GameEntry> updatedApps = MergeIncrementalEntries(cache.Apps, rescanned[1], normalizedChanged);
            List<GameEntry> updatedTv = MergeIncrementalEntries(cache.TvAndFilms, rescanned[2], normalizedChanged);

            _ = _dispatcherService.TryEnqueue(() =>
            {
                _allGames.Clear();
                _allGames.AddRange(updatedGames);
                _allApps.Clear();
                _allApps.AddRange(updatedApps);
                _allTvAndFilms.Clear();
                _allTvAndFilms.AddRange(updatedTv);

                ApplyAllFilters();

                StatusMessage = $"Updated {_allGames.Count} game(s), {_allApps.Count} app(s), {_allTvAndFilms.Count} film/TV(s)";
            });

            AppSettings latestSettings = await _settingsService.LoadSettingsAsync().ConfigureAwait(false);
            latestSettings.LastScanTime = DateTime.Now;
            await _settingsService.SaveSettingsAsync(latestSettings).ConfigureAwait(false);

            List<GameEntry> allEntries = [.. updatedGames, .. updatedApps, .. updatedTv];
            string? snapshotWarning = await _libraryCacheService
                .CreateAndSaveSnapshotAsync(allEntries, latestSettings, cache.ItemFingerprints, changedItems)
                .ConfigureAwait(false);
            if (!string.IsNullOrEmpty(snapshotWarning))
            {
                _ = _dispatcherService.TryEnqueue(() => StatusMessage = snapshotWarning);
            }
        }
        finally
        {
            _ = _dispatcherService.TryEnqueue(() =>
            {
                IsScanning = false;
                OnPropertyChanged(nameof(IsGamesEmpty));
                OnPropertyChanged(nameof(IsAppsEmpty));
                OnPropertyChanged(nameof(IsTvAndFilmsEmpty));
            });
        }
    }

    private static List<GameEntry> MergeIncrementalEntries(
        List<GameEntry>? existing,
        IReadOnlyList<GameEntry> rescanned,
        HashSet<string> normalizedChanged)
    {
        List<GameEntry> merged = [];
        if (existing is not null)
        {
            foreach (GameEntry entry in existing)
            {
                if (!normalizedChanged.Contains(NormalizePath(entry.FolderPath)))
                {
                    merged.Add(entry);
                }
            }
        }

        merged.AddRange(rescanned);
        return merged;
    }

    private static LibraryCategory? DetermineCategoryForPath(string normalizedPath, AppSettings settings)
    {
        if (IsUnderAnyRoot(normalizedPath, settings.GameSourceFolders))
        {
            return LibraryCategory.Game;
        }

        if (IsUnderAnyRoot(normalizedPath, settings.AppSourceFolders))
        {
            return LibraryCategory.App;
        }

        if (IsUnderAnyRoot(normalizedPath, settings.TvAndFilmSourceFolders))
        {
            return LibraryCategory.TvAndFilm;
        }

        return null;
    }

    private static bool IsUnderAnyRoot(string normalizedPath, IReadOnlyList<string>? roots)
    {
        if (roots is null)
        {
            return false;
        }

        foreach (string root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            string normalizedRoot = NormalizePath(root);
            if (string.Equals(normalizedPath, normalizedRoot, StringComparison.OrdinalIgnoreCase)
                || normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizePath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool HasCoreSourceFolders(AppSettings settings)
        => settings.GameSourceFolders.Count > 0
           || settings.AppSourceFolders.Count > 0
           || (settings.TvAndFilmSourceFolders?.Count ?? 0) > 0;

    private void QueueScannedEntry(ScanStream stream, GameEntry entry, CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            return;
        }

        stream.Pending.Enqueue(entry);
        if (!stream.TryScheduleFlush())
        {
            return;
        }

        // Batch entries found within a short window into a single UI update.
        _ = Task.Delay(StreamFlushIntervalMilliseconds, CancellationToken.None).ContinueWith(
            completedDelay =>
            {
                stream.ResetFlush();
                _ = _dispatcherService.TryEnqueue(() => FlushScannedEntries(stream, token));
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void FlushScannedEntries(ScanStream stream, CancellationToken token)
    {
        if (stream.IsCompleted || token.IsCancellationRequested)
        {
            return;
        }

        bool gamesAdded = false;
        bool appsAdded = false;
        bool tvAndFilmsAdded = false;

        while (stream.Pending.TryDequeue(out GameEntry? entry))
        {
            switch (entry.Category)
            {
                case LibraryCategory.Game:
                    _allGames.Add(entry);
                    gamesAdded = true;
                    break;
                case LibraryCategory.App:
                    _allApps.Add(entry);
                    appsAdded = true;
                    break;
                case LibraryCategory.TvAndFilm:
                    _allTvAndFilms.Add(entry);
                    tvAndFilmsAdded = true;
                    break;
                default:
                    break;
            }
        }

        if (gamesAdded)
        {
            ApplyGamesFilter();
        }

        if (appsAdded)
        {
            ApplyAppsFilter();
        }

        if (tvAndFilmsAdded)
        {
            ApplyTvAndFilmsFilter();
        }

        if (gamesAdded || appsAdded || tvAndFilmsAdded)
        {
            ScannedItemsCount = _allGames.Count + _allApps.Count + _allTvAndFilms.Count;
        }
    }

    private void UpdateConfiguredFolderFlags(AppSettings settings)
    {
        HasGameFoldersConfigured = settings.GameSourceFolders.Count > 0;
        HasAppFoldersConfigured = settings.AppSourceFolders.Count > 0;
        HasTvAndFilmFoldersConfigured = (settings.TvAndFilmSourceFolders?.Count ?? 0) > 0;
    }

    /// <summary>Holds entries discovered during a scan until the next batched UI update.</summary>
    private sealed class ScanStream
    {
        private int _flushScheduled;
        private int _completed;

        public ConcurrentQueue<GameEntry> Pending { get; } = new();

        public bool IsCompleted
        {
            get => Volatile.Read(ref _completed) != 0;
            set => Volatile.Write(ref _completed, value ? 1 : 0);
        }

        public bool TryScheduleFlush() => Interlocked.CompareExchange(ref _flushScheduled, 1, 0) == 0;

        public void ResetFlush() => Volatile.Write(ref _flushScheduled, 0);
    }

    private void ApplyAllFilters()
    {
        ApplyGamesFilter();
        ApplyAppsFilter();
        ApplyTvAndFilmsFilter();
    }

    private void ApplyGamesFilter()
    {
        IEnumerable<GameEntry> filtered = _libraryFilterService.FilterEntries(_allGames, GamesSearchText, SelectedCategory);
        filtered = _libraryFilterService.FilterByRecentlyAdded(filtered, SelectedRecentlyAddedFilter);
        Games.UpdateFrom(filtered);
        OnPropertyChanged(nameof(IsGamesEmpty));
        OnPropertyChanged(nameof(EmptyGamesMessage));
    }

    private void ApplyAppsFilter()
    {
        Apps.UpdateFrom(_libraryFilterService.FilterEntries(_allApps, AppsSearchText, GameCategory.All));
        OnPropertyChanged(nameof(IsAppsEmpty));
        OnPropertyChanged(nameof(EmptyAppsMessage));
    }

    private void ApplyTvAndFilmsFilter()
    {
        TvAndFilms.UpdateFrom(_libraryFilterService.SortTvAndFilms(
            _libraryFilterService.FilterEntries(_allTvAndFilms, TvAndFilmsSearchText, GameCategory.All),
            SelectedTvAndFilmsSortOption,
            IsTvAndFilmsSortAscending));
        OnPropertyChanged(nameof(IsTvAndFilmsEmpty));
        OnPropertyChanged(nameof(EmptyTvAndFilmsMessage));
    }

    private static void CancelAndReplaceTokenSource(ref CancellationTokenSource? field, CancellationTokenSource? next)
    {
        CancellationTokenSource? previous = Interlocked.Exchange(ref field, next);
        if (previous != null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Linked token source owner already disposed after finishing work.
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

        IsActive = false;
        CancelAndReplaceTokenSource(ref _scanCancellationTokenSource, null);
        CancelAndReplaceTokenSource(ref _validationCancellationTokenSource, null);
        GC.SuppressFinalize(this);
    }
}
