using System.Collections.ObjectModel;
using System.Security;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.Library.Scanning;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Platform;
using EasyCopier.Shared.UI.Helpers;
using Microsoft.Extensions.DependencyInjection;

namespace EasyCopier.Features.Library.Details;

/// <summary>
/// ViewModel for displaying detailed folder contents and status information of a game entry.
/// </summary>
public partial class GameDetailsViewModel : ObservableObject, IDisposable
{
    private const int MaxFolderSizeParallelism = 4;

    private readonly IDispatcherService _dispatcherService;
    private readonly IFileSystemService _fileSystemService;
    private readonly ISettingsService? _settingsService;
    private readonly IProcessService? _processService;
    private readonly IMessenger? _messenger;
    private readonly IFilePickerService? _filePickerService;
    private readonly ILibraryCatalogService? _libraryCatalogService;
    private readonly IClipboardService? _clipboardService;
    private readonly string? _customMetadataRootPath;
    private GameEntry? _entry;
    private CancellationTokenSource? _loadCts;
    private bool _disposed;

    /// <summary>Gets the collection of file system items contained in the target game folder.</summary>
    public ObservableCollection<FileSystemItem> FolderContents { get; } = [];

    /// <summary>Gets the selectable game categories for inline metadata editing.</summary>
    public IReadOnlyList<GameCategory> EditableCategories { get; } =
        Enum.GetValues<GameCategory>().Where(c => c != GameCategory.All).ToArray();

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CategoryText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FolderPath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? CoverImagePath { get; set; }

    [ObservableProperty]
    public partial bool HasCover { get; set; }

    [ObservableProperty]
    public partial bool HasNoCover { get; set; } = true;

    [ObservableProperty]
    public partial string FallbackGlyph { get; set; } = "\uE7FC";

    [ObservableProperty]
    public partial string FormattedSize { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FormattedPrice { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowPrice { get; set; }

    [ObservableProperty]
    public partial bool HasLargeFiles { get; set; }

    [ObservableProperty]
    public partial string CopyPathButtonText { get; set; } = "Copy path";

    [ObservableProperty]
    public partial string QueueActionMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasQueueActionMessage { get; set; }

    [ObservableProperty]
    public partial string FolderStatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsFolderStatusVisible { get; set; }

    [ObservableProperty]
    public partial GameCategory SelectedEditableCategory { get; set; } = GameCategory.Uncategorized;

    [ObservableProperty]
    public partial string MetadataEditStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasMetadataEditStatus { get; set; }

    [ObservableProperty]
    public partial bool CanEditCategories { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="GameDetailsViewModel"/> class.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public GameDetailsViewModel(
        IDispatcherService dispatcherService,
        IFileSystemService fileSystemService,
        ISettingsService? settingsService = null,
        IProcessService? processService = null,
        IMessenger? messenger = null,
        IFilePickerService? filePickerService = null,
        ILibraryCatalogService? libraryCatalogService = null,
        IClipboardService? clipboardService = null)
        : this(dispatcherService, fileSystemService, settingsService, processService, messenger, filePickerService, libraryCatalogService, null, clipboardService)
    {
    }

    internal GameDetailsViewModel(
        IDispatcherService dispatcherService,
        IFileSystemService fileSystemService,
        ISettingsService? settingsService,
        IProcessService? processService,
        IMessenger? messenger,
        IFilePickerService? filePickerService,
        ILibraryCatalogService? libraryCatalogService,
        string? customMetadataRootPath,
        IClipboardService? clipboardService = null)
    {
        _dispatcherService = dispatcherService ?? throw new ArgumentNullException(nameof(dispatcherService));
        _fileSystemService = fileSystemService ?? throw new ArgumentNullException(nameof(fileSystemService));
        _settingsService = settingsService;
        _processService = processService;
        _messenger = messenger;
        _filePickerService = filePickerService;
        _libraryCatalogService = libraryCatalogService;
        _clipboardService = clipboardService;
        _customMetadataRootPath = customMetadataRootPath;
    }

    /// <summary>Populates item metadata and pricing summary for the details view.</summary>
    public void Initialize(GameEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _entry = entry;

        Title = entry.Name;
        FolderPath = entry.FolderPath;
        CoverImagePath = entry.CoverImagePath;
        HasCover = entry.HasCover;
        HasNoCover = entry.HasNoCover;
        FallbackGlyph = entry.FallbackGlyph;
        FormattedSize = FormattingHelpers.FormatBytes(entry.TotalBytes);
        CategoryText = entry.Categories is { Count: > 0 }
            ? string.Join(", ", entry.Categories)
            : string.Empty;
        CanEditCategories = entry.Category == LibraryCategory.Game;
        SelectedEditableCategory = entry.Categories is { Count: > 0 } ? entry.Categories[0] : GameCategory.Uncategorized;
        HasLargeFiles = entry.HasLargeFiles;
        CopyPathButtonText = "Copy path";
        QueueActionMessage = string.Empty;
        HasQueueActionMessage = false;
        MetadataEditStatus = string.Empty;
        HasMetadataEditStatus = false;

        AppSettings settings = _settingsService?.LoadSettingsSync() ?? new AppSettings();
        ShowPrice = settings.EnablePricing && entry.Category == LibraryCategory.Game;
        FormattedPrice = ShowPrice
            ? FormattingHelpers.FormatPrice(FormattingHelpers.CalculatePrice(entry.TotalBytes, settings), settings)
            : string.Empty;
    }

    /// <summary>Opens a file picker to assign a custom cover image and updates the live library catalog.</summary>
    [RelayCommand]
    private async Task PickCustomCoverAsync()
    {
        if (_filePickerService is null || string.IsNullOrWhiteSpace(FolderPath))
        {
            return;
        }

        string? picked = await _filePickerService.PickOpenFileAsync((string[])[".jpg", ".jpeg", ".png", ".webp"]);
        if (string.IsNullOrWhiteSpace(picked) || !_fileSystemService.FileExists(picked))
        {
            return;
        }

        try
        {
            string targetCoverPath = GameMetadataStorage.GetCoverPath(FolderPath, _customMetadataRootPath);
            string? parentDir = Path.GetDirectoryName(targetCoverPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                _ = Directory.CreateDirectory(parentDir);
            }

            string tempPath = $"{targetCoverPath}.{Guid.NewGuid():N}.tmp";
            File.Copy(picked, tempPath, overwrite: true);
            File.Move(tempPath, targetCoverPath, overwrite: true);

            CoverImagePath = targetCoverPath;
            HasCover = true;
            HasNoCover = false;

            if (_libraryCatalogService is not null)
            {
                _ = await _libraryCatalogService.UpdateEntryMetadataAsync(FolderPath, targetCoverPath, newCategories: null);
            }

            MetadataEditStatus = "Updated cover image.";
            HasMetadataEditStatus = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            MetadataEditStatus = $"Could not update cover: {ex.Message}";
            HasMetadataEditStatus = true;
        }
    }

    /// <summary>Saves the selected category for this game to centralized metadata and updates the live catalog.</summary>
    [RelayCommand]
    private async Task SaveCategoryAsync()
    {
        if (!CanEditCategories || string.IsNullOrWhiteSpace(FolderPath))
        {
            return;
        }

        try
        {
            string catPath = GameMetadataStorage.GetCategoriesPath(FolderPath, _customMetadataRootPath);
            string? parentDir = Path.GetDirectoryName(catPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                _ = Directory.CreateDirectory(parentDir);
            }

            GameCategory chosen = SelectedEditableCategory;
            await File.WriteAllLinesAsync(catPath, (string[])[chosen.ToString()]);
            GameCategory[] updatedCategories = [chosen];
            CategoryText = chosen.ToString();

            if (_libraryCatalogService is not null)
            {
                _ = await _libraryCatalogService.UpdateEntryMetadataAsync(FolderPath, newCoverImagePath: null, updatedCategories);
            }

            MetadataEditStatus = $"Saved category: {chosen}.";
            HasMetadataEditStatus = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            MetadataEditStatus = $"Could not save category: {ex.Message}";
            HasMetadataEditStatus = true;
        }
    }

    [RelayCommand]
    private void CopyPath()
    {
        if (_clipboardService?.TrySetText(FolderPath) == true)
        {
            CopyPathButtonText = "Copied!";
        }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (!string.IsNullOrWhiteSpace(FolderPath))
        {
            _processService?.OpenInExplorer(FolderPath);
        }
    }

    [RelayCommand]
    private void AddToQueue()
    {
        if (_entry is null || _messenger is null)
        {
            return;
        }

        AppSettings settings = _settingsService?.LoadSettingsSync() ?? new AppSettings();
        int price = FormattingHelpers.CalculatePrice(_entry.TotalBytes, settings);
        TransferSourceItem sourceItem = new(
            _entry.Name,
            _entry.FolderPath,
            _entry.TotalBytes,
            price,
            _entry.HasLargeFiles);

        _ = _messenger.Send(new EnqueueTransferRequestMessage((TransferSourceItem[])[sourceItem]));
        QueueActionMessage = $"Added \"{_entry.Name}\" to transfer queue.";
        HasQueueActionMessage = true;
    }

    /// <summary>
    /// Cancels any active asynchronous folder inspection or size computation.
    /// </summary>
    public void CancelFolderLoad()
    {
        CancellationTokenSource? cts = Interlocked.Exchange(ref _loadCts, null);
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already completing and disposed by the owning call.
        }
    }

    /// <summary>
    /// Asynchronously loads directory and file items from the specified folder path.
    /// </summary>
    public async Task LoadFolderContentsAsync(string folderPath, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using CancellationTokenSource currentCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationTokenSource? previous = Interlocked.Exchange(ref _loadCts, currentCts);
        if (previous is not null)
        {
            try
            {
                await previous.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Already disposed by prior execution.
            }
        }

        CancellationToken ct = currentCts.Token;

        try
        {
            await RunOnUiThreadAsync(() =>
            {
                FolderContents.Clear();
                IsFolderStatusVisible = false;
            }).ConfigureAwait(false);

            (bool exists, string[] dirs, string[] files) = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                if (!_fileSystemService.DirectoryExists(folderPath))
                {
                    return (false, Array.Empty<string>(), Array.Empty<string>());
                }

                string[] orderedDirs = _fileSystemService.GetDirectories(folderPath)
                    .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                ct.ThrowIfCancellationRequested();
                string[] orderedFiles = _fileSystemService.GetFiles(folderPath)
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                return (true, orderedDirs, orderedFiles);
            }, ct).ConfigureAwait(false);

            if (!ReferenceEquals(Volatile.Read(ref _loadCts), currentCts) || ct.IsCancellationRequested)
            {
                return;
            }

            List<FileSystemItem> folderItems = new(dirs.Length);
            List<FileSystemItem> allItems = new(dirs.Length + files.Length);
            foreach (string dir in dirs)
            {
                FileSystemItem folderItem = new(dir, true);
                folderItems.Add(folderItem);
                allItems.Add(folderItem);
            }

            foreach (string file in files)
            {
                allItems.Add(new FileSystemItem(file, false));
            }

            await RunOnUiThreadAsync(() =>
            {
                if (!ReferenceEquals(Volatile.Read(ref _loadCts), currentCts) || ct.IsCancellationRequested)
                {
                    return;
                }

                FolderContents.Clear();
                if (!exists)
                {
                    FolderStatusMessage = "Folder not found";
                    IsFolderStatusVisible = true;
                    return;
                }

                foreach (FileSystemItem item in allItems)
                {
                    FolderContents.Add(item);
                }

                if (FolderContents.Count == 0)
                {
                    FolderStatusMessage = "Empty folder";
                    IsFolderStatusVisible = true;
                }
            }).ConfigureAwait(false);

            if (!exists || folderItems.Count == 0 || ct.IsCancellationRequested)
            {
                return;
            }

            await Parallel.ForEachAsync(
                folderItems,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = MaxFolderSizeParallelism,
                    CancellationToken = ct
                },
                (item, token) =>
                {
                    CalculateFolderSizeSync(item, token);
                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded or closed before completion.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
        {
            await RunOnUiThreadAsync(() =>
            {
                if (ReferenceEquals(Volatile.Read(ref _loadCts), currentCts))
                {
                    FolderStatusMessage = $"Error loading folder: {ex.Message}";
                    IsFolderStatusVisible = true;
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref _loadCts, null, currentCts);
        }
    }

    private void CalculateFolderSizeSync(FileSystemItem item, CancellationToken cancellationToken)
    {
        if (!item.IsFolder || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            long size = _fileSystemService.CalculateDirectorySize(item.Path);
            if (!cancellationToken.IsCancellationRequested)
            {
                _ = _dispatcherService.TryEnqueue(() =>
                {
                    item.SizeFormatted = FormattingHelpers.FormatBytes(size);
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Ignored on cancellation.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                _ = _dispatcherService.TryEnqueue(() =>
                {
                    item.SizeFormatted = "Unknown";
                });
            }
        }
    }

    private Task RunOnUiThreadAsync(Action action)
    {
        if (_dispatcherService.HasThreadAccess)
        {
            action();
            return Task.CompletedTask;
        }

        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_dispatcherService.TryEnqueue(() =>
        {
            try
            {
                action();
                tcs.SetResult();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                tcs.SetException(ex);
            }
        }))
        {
            tcs.TrySetResult();
        }

        return tcs.Task;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        if (disposing)
        {
            CancelFolderLoad();
        }

        _disposed = true;
    }
}

