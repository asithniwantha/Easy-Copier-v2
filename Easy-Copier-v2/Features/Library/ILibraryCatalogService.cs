using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyCopier.Features.Library.Models;
using EasyCopier.Features.Shell.Contracts;

namespace EasyCopier.Features.Library;

/// <summary>
/// Manages core library catalog state across Games, Apps, and Films/TV tabs including scanning, caching, filtering, and sorting.
/// </summary>
public interface ILibraryCatalogService : INotifyPropertyChanged, IDisposable
{
    ObservableCollection<GameEntry> Games { get; }
    ObservableCollection<GameEntry> Apps { get; }
    ObservableCollection<GameEntry> TvAndFilms { get; }

    bool IsScanning { get; }
    int ScannedItemsCount { get; }
    string StatusMessage { get; }

    bool HasGameFoldersConfigured { get; }
    bool HasAppFoldersConfigured { get; }
    bool HasTvAndFilmFoldersConfigured { get; }

    GameCategory SelectedCategory { get; set; }
    IReadOnlyList<GameCategory> AvailableCategories { get; }

    RecentlyAddedFilter SelectedRecentlyAddedFilter { get; set; }
    IReadOnlyList<RecentlyAddedFilter> AvailableRecentlyAddedFilters { get; }

    string GamesSearchText { get; set; }
    string AppsSearchText { get; set; }
    string TvAndFilmsSearchText { get; set; }

    TvAndFilmsSortOption SelectedTvAndFilmsSortOption { get; set; }
    bool IsTvAndFilmsSortAscending { get; set; }
    IReadOnlyList<TvAndFilmsSortOption> AvailableTvAndFilmsSortOptions { get; }

    IRelayCommand ToggleTvAndFilmsSortDirectionCommand { get; }

    bool IsGamesEmpty { get; }
    bool IsAppsEmpty { get; }
    bool IsTvAndFilmsEmpty { get; }

    string EmptyGamesMessage { get; }
    string EmptyAppsMessage { get; }
    string EmptyTvAndFilmsMessage { get; }

    /// <summary>
    /// Clears active search and category filters for the specified library category.
    /// </summary>
    void ClearFiltersForCategory(LibraryCategory category);

    /// <summary>
    /// Requests opening Settings to add a source folder for the specified library category.
    /// </summary>
    void RequestAddFolder(LibraryCategory category);

    /// <summary>
    /// Loads persisted library cache (if valid) or triggers an initial scan when configured.
    /// </summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Scans all configured game, app, and film/TV source directories and updates the catalog.
    /// </summary>
    Task ScanLibraryAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a snapshot of the currently loaded core library entries (games, apps, films/TV), or empty when not yet loaded.
    /// </summary>
    IReadOnlyList<GameEntry> GetCachedCoreSnapshot() => [];

    /// <summary>
    /// Updates cover and/or categories for a matching library entry in-memory and persists the updated library cache snapshot.
    /// </summary>
    Task<bool> UpdateEntryMetadataAsync(
        string folderPath,
        string? newCoverImagePath,
        IReadOnlyList<GameCategory>? newCategories,
        CancellationToken cancellationToken = default) => Task.FromResult(false);
}

