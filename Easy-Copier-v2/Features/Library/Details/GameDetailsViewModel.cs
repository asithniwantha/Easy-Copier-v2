using System.Collections.ObjectModel;
using System.Security;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Platform;
using EasyCopier.Shared.UI.Helpers;

namespace EasyCopier.Features.Library.Details;

/// <summary>
/// ViewModel for displaying detailed folder contents and status information of a game entry.
/// </summary>
public partial class GameDetailsViewModel : ObservableObject
{
    private readonly IDispatcherService _dispatcherService;
    private readonly IFileSystemService _fileSystemService;
    private readonly ISettingsService? _settingsService;
    private readonly IProcessService? _processService;
    private readonly IMessenger? _messenger;
    private GameEntry? _entry;

    /// <summary>Gets the collection of file system items contained in the target game folder.</summary>
    public ObservableCollection<FileSystemItem> FolderContents { get; } = [];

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

    /// <summary>
    /// Initializes a new instance of the <see cref="GameDetailsViewModel"/> class.
    /// </summary>
    public GameDetailsViewModel(
        IDispatcherService dispatcherService,
        IFileSystemService fileSystemService,
        ISettingsService? settingsService = null,
        IProcessService? processService = null,
        IMessenger? messenger = null)
    {
        _dispatcherService = dispatcherService ?? throw new ArgumentNullException(nameof(dispatcherService));
        _fileSystemService = fileSystemService ?? throw new ArgumentNullException(nameof(fileSystemService));
        _settingsService = settingsService;
        _processService = processService;
        _messenger = messenger;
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
        HasLargeFiles = entry.HasLargeFiles;
        CopyPathButtonText = "Copy path";
        QueueActionMessage = string.Empty;
        HasQueueActionMessage = false;

        AppSettings settings = _settingsService?.LoadSettingsSync() ?? new AppSettings();
        ShowPrice = settings.EnablePricing && entry.Category == LibraryCategory.Game;
        FormattedPrice = ShowPrice
            ? FormattingHelpers.FormatPrice(FormattingHelpers.CalculatePrice(entry.TotalBytes, settings), settings)
            : string.Empty;
    }

    [RelayCommand]
    private void CopyPath()
    {
        if (ClipboardHelper.CopyText(FolderPath))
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
    /// Asynchronously loads directory and file items from the specified folder path.
    /// </summary>
    public Task LoadFolderContentsAsync(string folderPath)
    {
        FolderContents.Clear();
        IsFolderStatusVisible = false;

        try
        {
            if (_fileSystemService.DirectoryExists(folderPath))
            {
                IOrderedEnumerable<string> dirs = _fileSystemService.GetDirectories(folderPath).OrderBy(d => d);
                IOrderedEnumerable<string> files = _fileSystemService.GetFiles(folderPath).OrderBy(f => f);

                foreach (string dir in dirs)
                {
                    FileSystemItem item = new(dir, true);
                    FolderContents.Add(item);
                    _ = CalculateFolderSizeAsync(item);
                }

                foreach (string file in files)
                {
                    FolderContents.Add(new FileSystemItem(file, false));
                }

                if (FolderContents.Count == 0)
                {
                    FolderStatusMessage = "Empty folder";
                    IsFolderStatusVisible = true;
                }
            }
            else
            {
                FolderStatusMessage = "Folder not found";
                IsFolderStatusVisible = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
        {
            FolderStatusMessage = $"Error loading folder: {ex.Message}";
            IsFolderStatusVisible = true;
        }

        return Task.CompletedTask;
    }

    private async Task CalculateFolderSizeAsync(FileSystemItem item)
    {
        if (!item.IsFolder)
        {
            return;
        }

        await Task.Run(() =>
        {
            try
            {
                long size = _fileSystemService.CalculateDirectorySize(item.Path);
                _ = _dispatcherService.TryEnqueue(() =>
                {
                    item.SizeFormatted = FormattingHelpers.FormatBytes(size);
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
            {
                _ = _dispatcherService.TryEnqueue(() =>
                {
                    item.SizeFormatted = "Unknown";
                });
            }
        }).ConfigureAwait(false);
    }
}

