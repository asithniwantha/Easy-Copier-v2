using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyCopier.Features.Library.Models;
using EasyCopier.Features.Library.Scanning;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Platform;
using EasyCopier.Shared.UI.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.Library.Duplicates;

/// <summary>
/// Represents an observable view model for a single duplicate file or folder candidate.
/// </summary>
public sealed partial class DuplicateItemEntryViewModel : ObservableObject
{
    private readonly Action _onSelectionChanged;

    public string Name { get; }
    public string FolderPath { get; }
    public LibraryCategory Category { get; }
    public long TotalBytes { get; }
    public DateTime DateCreated { get; }
    public bool IsPermanentDeletion { get; }

    public string FormattedSize => FormattingHelpers.FormatBytes(TotalBytes);
    public string FormattedDate => DateCreated.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>Gets the action label for this entry ("Keep", "Recycle", or "Permanent delete").</summary>
    public string DispositionLabel => !IsMarkedForDeletion
        ? "Keep"
        : IsPermanentDeletion
            ? "Permanent delete"
            : "Recycle";

    public string CategoryGlyph => Category switch
    {
        LibraryCategory.Game => "\uE7FC",
        LibraryCategory.App => "\uE71D",
        LibraryCategory.TvAndFilm => "\uE714",
        LibraryCategory.OsImage => "\uE7C5",
        _ => "\uE8B7"
    };

    [ObservableProperty]
    public partial bool IsMarkedForDeletion { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="DuplicateItemEntryViewModel"/> class.
    /// </summary>
    public DuplicateItemEntryViewModel(DuplicateItemEntry entry, Action onSelectionChanged, bool isPermanentDeletion = false)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _onSelectionChanged = onSelectionChanged ?? throw new ArgumentNullException(nameof(onSelectionChanged));

        Name = entry.Name;
        FolderPath = entry.FolderPath;
        Category = entry.Category;
        TotalBytes = entry.TotalBytes;
        DateCreated = entry.DateCreated;
        IsPermanentDeletion = isPermanentDeletion;
    }

    partial void OnIsMarkedForDeletionChanged(bool value)
    {
        OnPropertyChanged(nameof(DispositionLabel));
        _onSelectionChanged();
    }
}

/// <summary>
/// Represents an observable grouping of duplicate item entries sharing the same name.
/// </summary>
public sealed partial class DuplicateGroupViewModel : ObservableObject
{
    public string ItemName { get; }
    public ObservableCollection<DuplicateItemEntryViewModel> Entries { get; }

    public long TotalBytes => Entries.Sum(e => e.TotalBytes);
    public string FormattedTotalBytes => FormattingHelpers.FormatBytes(TotalBytes);
    public int CopiesCount => Entries.Count;
    public string CopiesCountText => $"{CopiesCount} copies";
    public int MarkedDeleteCount => Entries.Count(e => e.IsMarkedForDeletion);
    public int KeptCount => Math.Max(0, Entries.Count - MarkedDeleteCount);
    public long GroupRecoverableBytes => Entries.Where(e => e.IsMarkedForDeletion).Sum(e => e.TotalBytes);
    public bool IsDeletingAllCopiesWarning => MarkedDeleteCount >= Entries.Count && Entries.Count > 0;

    /// <summary>Gets a per-group keep/delete preview summary for the header badge.</summary>
    public string GroupSelectionSummary => MarkedDeleteCount == 0
        ? $"Keeping all {Entries.Count} copies"
        : IsDeletingAllCopiesWarning
            ? $"All {Entries.Count} copies selected (0 kept)"
            : $"Keep {KeptCount} \u2022 Delete {MarkedDeleteCount} ({FormattingHelpers.FormatBytes(GroupRecoverableBytes)})";

    /// <summary>Notifies bindings that selection-derived metrics in this group changed.</summary>
    public void NotifySelectionChanged()
    {
        OnPropertyChanged(nameof(MarkedDeleteCount));
        OnPropertyChanged(nameof(KeptCount));
        OnPropertyChanged(nameof(GroupRecoverableBytes));
        OnPropertyChanged(nameof(IsDeletingAllCopiesWarning));
        OnPropertyChanged(nameof(GroupSelectionSummary));
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DuplicateGroupViewModel"/> class.
    /// </summary>
    public DuplicateGroupViewModel(string itemName, IEnumerable<DuplicateItemEntryViewModel> entries)
    {
        ItemName = itemName;
        Entries = new ObservableCollection<DuplicateItemEntryViewModel>(entries);
    }

    /// <summary>
    /// Marks all copies in this group for deletion except the newest created one.
    /// </summary>
    public void SelectOlderCopies()
    {
        DuplicateItemEntryViewModel? newest = Entries.OrderByDescending(e => e.DateCreated).FirstOrDefault();
        foreach (DuplicateItemEntryViewModel entry in Entries)
        {
            entry.IsMarkedForDeletion = entry != newest;
        }
    }

    /// <summary>
    /// Marks all copies in this group for deletion except the oldest created one.
    /// </summary>
    public void SelectNewerCopies()
    {
        DuplicateItemEntryViewModel? oldest = Entries.OrderBy(e => e.DateCreated).FirstOrDefault();
        foreach (DuplicateItemEntryViewModel entry in Entries)
        {
            entry.IsMarkedForDeletion = entry != oldest;
        }
    }

    /// <summary>
    /// Unmarks all copies in this group.
    /// </summary>
    public void DeselectAll()
    {
        foreach (DuplicateItemEntryViewModel entry in Entries)
        {
            entry.IsMarkedForDeletion = false;
        }
    }
}

/// <summary>
/// ViewModel driving the interactive duplicate item cleanup dialog.
/// </summary>
public sealed partial class DuplicateManagerViewModel : CloseableViewModelBase, IDisposable
{
    private readonly ILibraryScannerService _libraryScannerService;
    private readonly ISafeDeletionService _safeDeletionService;
    private readonly ISettingsService _settingsService;
    private readonly IDialogService _dialogService;
    private readonly IDispatcherService _dispatcherService;
    private readonly ILogger<DuplicateManagerViewModel> _logger;
    private readonly ILibraryCatalogService? _catalogService;
    private readonly IGameScannerService? _gameScannerService;
    private CancellationTokenSource? _scanCts;

    public ObservableCollection<DuplicateGroupViewModel> DuplicateGroups { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoDuplicates))]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    public partial bool IsScanning { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    public partial bool IsDeleting { get; set; }

    [ObservableProperty]
    public partial double DeletionProgress { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = "Ready to scan for duplicates.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    public partial int MarkedForDeletionCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormattedRecoverableBytes))]
    public partial long TotalRecoverableBytes { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPermanentDeletions))]
    public partial int PermanentDeletionCount { get; set; }

    [ObservableProperty]
    public partial int AffectedGroupsCount { get; set; }

    [ObservableProperty]
    public partial string DeletionPreviewSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PermanentDeletionWarningText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PrimaryDeleteButtonText { get; set; } = "Recycle Selected";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDeletionErrors))]
    public partial string DeletionErrorMessage { get; set; } = string.Empty;

    public string FormattedRecoverableBytes => FormattingHelpers.FormatBytes(TotalRecoverableBytes);
    public bool HasSelection => MarkedForDeletionCount > 0;
    public bool HasPermanentDeletions => PermanentDeletionCount > 0;
    public bool HasDeletionErrors => !string.IsNullOrWhiteSpace(DeletionErrorMessage);
    public bool CanDelete => !IsDeleting && !IsScanning && HasSelection;
    public bool HasDuplicates => DuplicateGroups.Count > 0;
    public bool HasNoDuplicates => !IsScanning && DuplicateGroups.Count == 0;

    /// <summary>
    /// Initializes a new instance of the <see cref="DuplicateManagerViewModel"/> class.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public DuplicateManagerViewModel(
        ILibraryScannerService libraryScannerService,
        ISafeDeletionService safeDeletionService,
        ISettingsService settingsService,
        IDialogService dialogService,
        IDispatcherService dispatcherService,
        ILogger<DuplicateManagerViewModel> logger,
        ILibraryCatalogService? catalogService = null,
        IGameScannerService? gameScannerService = null)
    {
        _libraryScannerService = libraryScannerService ?? throw new ArgumentNullException(nameof(libraryScannerService));
        _safeDeletionService = safeDeletionService ?? throw new ArgumentNullException(nameof(safeDeletionService));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _dispatcherService = dispatcherService ?? throw new ArgumentNullException(nameof(dispatcherService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _catalogService = catalogService;
        _gameScannerService = gameScannerService;
    }

    /// <summary>
    /// Asynchronously initiates a scan across all configured source library directories to locate duplicates.
    /// </summary>
    [RelayCommand]
    public Task ScanDuplicatesAsync() => ScanDuplicatesCoreAsync(useCatalogSnapshot: false);

    /// <summary>
    /// Loads duplicate groups, optionally reusing an already-loaded <see cref="ILibraryCatalogService"/> snapshot.
    /// </summary>
    public Task ScanDuplicatesAsync(bool useCatalogSnapshot) => ScanDuplicatesCoreAsync(useCatalogSnapshot);

    private async Task ScanDuplicatesCoreAsync(bool useCatalogSnapshot)
    {
        if (IsScanning || IsDeleting)
        {
            return;
        }

        if (_scanCts != null)
        {
            await _scanCts.CancelAsync().ConfigureAwait(false);
            _scanCts.Dispose();
        }

        _scanCts = new CancellationTokenSource();
        CancellationToken token = _scanCts.Token;

        RunOnUiThread(() =>
        {
            IsScanning = true;
            StatusMessage = "Scanning library folders for duplicate entries...";
            DuplicateGroups.Clear();
            RecalculateSelectionMetrics();
        });

        try
        {
            AppSettings settings = _settingsService.LoadSettingsSync();

            Progress<string> progress = new(msg =>
            {
                _ = _dispatcherService.TryEnqueue(() => StatusMessage = msg);
            });

            IReadOnlyList<DuplicateGroup> duplicateGroups;
            IReadOnlyList<GameEntry>? coreSnapshot = useCatalogSnapshot ? _catalogService?.GetCachedCoreSnapshot() : null;
            bool hasOsFolders = settings.OsImageSourceFolders is { Count: > 0 };

            if (coreSnapshot is { Count: > 0 } && (!hasOsFolders || _gameScannerService is not null))
            {
                List<GameEntry> combined = [.. coreSnapshot];
                if (hasOsFolders && _gameScannerService is not null)
                {
                    int? maxParallelism = settings.ScanParallelism > 0 ? settings.ScanParallelism : null;
                    IReadOnlyList<GameEntry> osImages = await _gameScannerService
                        .ScanLibraryAsync(
                            settings.OsImageSourceFolders!,
                            LibraryCategory.OsImage,
                            progress,
                            maxDegreeOfParallelism: maxParallelism,
                            cancellationToken: token)
                        .ConfigureAwait(false);
                    combined.AddRange(osImages);
                }

                duplicateGroups = LibraryScannerService.GroupDuplicates(combined);
            }
            else
            {
                duplicateGroups = await _libraryScannerService
                    .GetDuplicateGroupsAsync(settings, progress, token)
                    .ConfigureAwait(false);
            }

            IReadOnlyList<string> permanentPaths = _safeDeletionService.GetPathsWithoutRecycleBin(
                duplicateGroups.SelectMany(g => g.Entries).Select(e => e.FolderPath)) ?? [];
            HashSet<string> permanentPathSet = new(permanentPaths, StringComparer.OrdinalIgnoreCase);

            RunOnUiThread(() =>
            {
                foreach (DuplicateGroup group in duplicateGroups)
                {
                    List<DuplicateItemEntryViewModel> entries = group.Entries
                        .Select(e => new DuplicateItemEntryViewModel(
                            e,
                            RecalculateSelectionMetrics,
                            permanentPathSet.Contains(e.FolderPath)))
                        .ToList();

                    DuplicateGroups.Add(new DuplicateGroupViewModel(group.ItemName, entries));
                }

                OnPropertyChanged(nameof(HasDuplicates));
                OnPropertyChanged(nameof(HasNoDuplicates));

                StatusMessage = DuplicateGroups.Count > 0
                    ? $"Found {DuplicateGroups.Count} duplicate items ({DuplicateGroups.Sum(g => g.CopiesCount)} total copies)."
                    : "No duplicate files or folders found across monitored libraries.";

                RecalculateSelectionMetrics();
            });
        }
        catch (OperationCanceledException)
        {
            RunOnUiThread(() => StatusMessage = "Duplicate scan canceled.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or SecurityException)
        {
            _logger.LogError(ex, "Failed to scan for duplicate library entries.");
            RunOnUiThread(() => StatusMessage = "An error occurred during duplicate scanning.");
        }
        finally
        {
            RunOnUiThread(() =>
            {
                IsScanning = false;
                OnPropertyChanged(nameof(HasNoDuplicates));
            });
        }
    }

    [RelayCommand]
    public void SelectOlderCopies()
    {
        foreach (DuplicateGroupViewModel group in DuplicateGroups)
        {
            group.SelectOlderCopies();
        }

        RecalculateSelectionMetrics();
    }

    [RelayCommand]
    public void SelectNewerCopies()
    {
        foreach (DuplicateGroupViewModel group in DuplicateGroups)
        {
            group.SelectNewerCopies();
        }

        RecalculateSelectionMetrics();
    }

    [RelayCommand]
    public void DeselectAll()
    {
        foreach (DuplicateGroupViewModel group in DuplicateGroups)
        {
            group.DeselectAll();
        }

        RecalculateSelectionMetrics();
    }

    [RelayCommand]
    public async Task DeleteSelectedAsync()
    {
        if (!CanDelete)
        {
            return;
        }

        List<DuplicateItemEntryViewModel> itemsToDelete = DuplicateGroups
            .SelectMany(g => g.Entries)
            .Where(e => e.IsMarkedForDeletion)
            .ToList();

        if (itemsToDelete.Count == 0)
        {
            return;
        }

        string formattedBytes = FormattingHelpers.FormatBytes(itemsToDelete.Sum(i => i.TotalBytes));
        IReadOnlyList<string> permanentPaths = _safeDeletionService.GetPathsWithoutRecycleBin(
            itemsToDelete.Select(i => i.FolderPath)) ?? [];
        List<DuplicateGroupViewModel> affectedGroups = DuplicateGroups.Where(g => g.MarkedDeleteCount > 0).ToList();
        int keptCopiesCount = affectedGroups.Sum(g => g.KeptCount);
        int allDeletedGroupsCount = affectedGroups.Count(g => g.IsDeletingAllCopiesWarning);

        (string dialogTitle, string message, string primaryButtonText, string deletingStatus, string completedFormat) =
            BuildDeletionMessaging(
                itemsToDelete.Count,
                formattedBytes,
                permanentPaths.Count,
                affectedGroups.Count,
                keptCopiesCount,
                allDeletedGroupsCount);

        RunOnUiThread(() => DeletionErrorMessage = string.Empty);

        bool confirmed = await _dialogService.ShowConfirmationDialogAsync(
            dialogTitle,
            message,
            primaryButtonText: primaryButtonText,
            closeButtonText: "Cancel").ConfigureAwait(false);

        if (!confirmed)
        {
            return;
        }

        RunOnUiThread(() =>
        {
            IsDeleting = true;
            DeletionProgress = 0;
            StatusMessage = deletingStatus;
        });

        try
        {
            List<(string Path, long Bytes)> targets = itemsToDelete
                .Select(e => (e.FolderPath, e.TotalBytes))
                .ToList();

            Progress<double> progress = new(p =>
            {
                _ = _dispatcherService.TryEnqueue(() => DeletionProgress = p);
            });

            SafeDeletionResult result = await _safeDeletionService
                .BatchDeleteToRecycleBinAsync(targets, progress)
                .ConfigureAwait(false);

            RunOnUiThread(() =>
            {
                HashSet<string>? succeededPaths = result.SucceededPaths is not null
                    ? new HashSet<string>(result.SucceededPaths, StringComparer.OrdinalIgnoreCase)
                    : result.FailedCount == 0
                        ? new HashSet<string>(targets.Select(t => t.Path), StringComparer.OrdinalIgnoreCase)
                        : null;

                HashSet<string> failedTargetPaths = succeededPaths is null
                    ? new HashSet<string>(targets.Select(t => t.Path), StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(targets.Select(t => t.Path).Where(p => !succeededPaths.Contains(p)), StringComparer.OrdinalIgnoreCase);

                List<DuplicateGroupViewModel> groupsToRemove = [];

                foreach (DuplicateGroupViewModel group in DuplicateGroups)
                {
                    if (succeededPaths is not null)
                    {
                        List<DuplicateItemEntryViewModel> entriesToRemove = group.Entries
                            .Where(e => succeededPaths.Contains(e.FolderPath))
                            .ToList();

                        foreach (DuplicateItemEntryViewModel entry in entriesToRemove)
                        {
                            _ = group.Entries.Remove(entry);
                        }
                    }

                    bool hasFailedEntry = group.Entries.Any(e => failedTargetPaths.Contains(e.FolderPath));
                    if (group.Entries.Count == 0 || (group.Entries.Count <= 1 && !hasFailedEntry))
                    {
                        groupsToRemove.Add(group);
                    }
                }

                foreach (DuplicateGroupViewModel emptyGroup in groupsToRemove)
                {
                    _ = DuplicateGroups.Remove(emptyGroup);
                }

                OnPropertyChanged(nameof(HasDuplicates));
                OnPropertyChanged(nameof(HasNoDuplicates));
                RecalculateSelectionMetrics();

                if (result.FailedCount > 0)
                {
                    DeletionErrorMessage = FormatDeletionErrors(result);
                    StatusMessage = string.Format(
                        CultureInfo.InvariantCulture,
                        "{0} {1} item(s) could not be deleted.",
                        string.Format(
                            CultureInfo.InvariantCulture,
                            completedFormat,
                            result.SucceededCount,
                            FormattingHelpers.FormatBytes(result.RecoveredBytes)),
                        result.FailedCount);
                }
                else
                {
                    RunOnUiThread(() => DeletionErrorMessage = string.Empty);
                    StatusMessage = string.Format(
                        CultureInfo.InvariantCulture,
                        completedFormat,
                        result.SucceededCount,
                        FormattingHelpers.FormatBytes(result.RecoveredBytes));
                }
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or InvalidOperationException or OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to complete batch Recycle Bin deletion.");
            RunOnUiThread(() =>
            {
                StatusMessage = "An error occurred during cleanup.";
                DeletionErrorMessage = ex.Message;
            });
        }
        finally
        {
            RunOnUiThread(() =>
            {
                IsDeleting = false;
                DeletionProgress = 0;
            });
        }
    }

    /// <summary>Dismisses the deletion failure banner.</summary>
    [RelayCommand]
    public void DismissDeletionErrors() => DeletionErrorMessage = string.Empty;

    private static string FormatDeletionErrors(SafeDeletionResult result)
    {
        if (result.Errors is not { Count: > 0 })
        {
            return string.Format(CultureInfo.InvariantCulture, "{0} item(s) could not be deleted.", result.FailedCount);
        }

        const int maxLines = 5;
        IEnumerable<string> preview = result.Errors.Take(maxLines);
        int extra = result.Errors.Count - maxLines;
        return extra > 0
            ? string.Join(Environment.NewLine, preview) + string.Format(CultureInfo.InvariantCulture, "{0}(+{1} more)", Environment.NewLine, extra)
            : string.Join(Environment.NewLine, preview);
    }

    private void RunOnUiThread(Action action)
    {
        if (_dispatcherService.HasThreadAccess)
        {
            action();
        }
        else
        {
            _ = _dispatcherService.TryEnqueue(action);
        }
    }

    private static (string DialogTitle, string Message, string PrimaryButtonText, string DeletingStatus, string CompletedFormat) BuildDeletionMessaging(
        int totalCount,
        string formattedBytes,
        int permanentCount,
        int affectedGroupsCount,
        int keptCopiesCount,
        int allDeletedGroupsCount)
    {
        string allDeletedNote = allDeletedGroupsCount > 0
            ? string.Format(
                CultureInfo.InvariantCulture,
                "\nCaution: all copies are selected in {0} duplicate group(s) (0 kept).",
                allDeletedGroupsCount)
            : string.Empty;

        string scopeLine = string.Format(
            CultureInfo.InvariantCulture,
            "Scope: {0} group(s) affected, {1} copy/copies will remain kept.",
            affectedGroupsCount,
            keptCopiesCount);

        if (permanentCount <= 0)
        {
            return (
                "Confirm Recycle Bin Cleanup",
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Are you sure you want to move {0} duplicate item(s) ({1}) to the Windows Recycle Bin?\n\n{2}{3}\n\nYou can restore them from the Recycle Bin if needed.",
                    totalCount,
                    formattedBytes,
                    scopeLine,
                    allDeletedNote),
                "Recycle Items",
                "Moving selected duplicates to the Windows Recycle Bin...",
                "Recycled {0} item(s) successfully ({1} recovered).");
        }

        if (permanentCount >= totalCount)
        {
            return (
                "Confirm Permanent Deletion",
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Warning: {0} selected item(s) ({1}) are on a removable or network drive without a Windows Recycle Bin and will be permanently deleted.\n\n{2}{3}\n\nThis action cannot be undone. Are you sure you want to delete them permanently?",
                    totalCount,
                    formattedBytes,
                    scopeLine,
                    allDeletedNote),
                "Delete Permanently",
                "Deleting selected duplicates permanently...",
                "Deleted {0} item(s) permanently ({1} recovered).");
        }

        int recycleCount = totalCount - permanentCount;
        return (
            "Confirm Cleanup (Some Permanent)",
            string.Format(
                CultureInfo.InvariantCulture,
                "Are you sure you want to delete {0} duplicate item(s) ({1})?\n\nWarning: {2} item(s) are on a removable or network drive without a Windows Recycle Bin and will be permanently deleted (cannot be undone). The remaining {3} item(s) will be moved to the Windows Recycle Bin.\n\n{4}{5}",
                totalCount,
                formattedBytes,
                permanentCount,
                recycleCount,
                scopeLine,
                allDeletedNote),
            "Delete Items",
            "Cleaning up selected duplicates...",
            "Cleaned up {0} item(s) successfully ({1} recovered).");
    }

    private void RecalculateSelectionMetrics()
    {
        foreach (DuplicateGroupViewModel group in DuplicateGroups)
        {
            group.NotifySelectionChanged();
        }

        List<DuplicateItemEntryViewModel> marked = DuplicateGroups
            .SelectMany(g => g.Entries)
            .Where(e => e.IsMarkedForDeletion)
            .ToList();

        List<DuplicateGroupViewModel> affectedGroups = DuplicateGroups
            .Where(g => g.MarkedDeleteCount > 0)
            .ToList();

        MarkedForDeletionCount = marked.Count;
        TotalRecoverableBytes = marked.Sum(e => e.TotalBytes);
        PermanentDeletionCount = marked.Count(e => e.IsPermanentDeletion);
        AffectedGroupsCount = affectedGroups.Count;

        if (MarkedForDeletionCount == 0)
        {
            DeletionPreviewSummary = string.Empty;
            PermanentDeletionWarningText = string.Empty;
            PrimaryDeleteButtonText = "Recycle Selected";
        }
        else
        {
            int keptCount = affectedGroups.Sum(g => g.KeptCount);
            int zeroKeptGroups = affectedGroups.Count(g => g.IsDeletingAllCopiesWarning);
            string zeroKeptNote = zeroKeptGroups > 0
                ? string.Format(
                    CultureInfo.InvariantCulture,
                    " Caution: 0 copies kept in {0} group(s).",
                    zeroKeptGroups)
                : string.Empty;

            DeletionPreviewSummary = string.Format(
                CultureInfo.InvariantCulture,
                "Will remove {0} item(s) across {1} group(s), keep {2} copy/copies, and recover {3}.{4}",
                MarkedForDeletionCount,
                AffectedGroupsCount,
                keptCount,
                FormattedRecoverableBytes,
                zeroKeptNote);

            PermanentDeletionWarningText = PermanentDeletionCount > 0
                ? string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} selected item(s) are on removable or network storage without a Windows Recycle Bin and will be permanently deleted.",
                    PermanentDeletionCount)
                : string.Empty;

            PrimaryDeleteButtonText = PermanentDeletionCount >= MarkedForDeletionCount
                ? string.Format(CultureInfo.InvariantCulture, "Delete {0} Permanently", MarkedForDeletionCount)
                : PermanentDeletionCount > 0
                    ? string.Format(CultureInfo.InvariantCulture, "Delete {0} Selected", MarkedForDeletionCount)
                    : string.Format(CultureInfo.InvariantCulture, "Recycle {0} Selected", MarkedForDeletionCount);
        }

        OnPropertyChanged(nameof(FormattedRecoverableBytes));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasPermanentDeletions));
        OnPropertyChanged(nameof(CanDelete));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_scanCts is not null)
        {
            try
            {
                _scanCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }

            _scanCts.Dispose();
            _scanCts = null;
        }
    }
}

