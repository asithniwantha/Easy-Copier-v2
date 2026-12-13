using System.Collections.ObjectModel;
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
/// Represents a single file listed in the video details flyout.
/// </summary>
public sealed record VideoFileInfo(string Name, string SizeFormatted, bool IsLarge);

/// <summary>
/// ViewModel for the film/TV details flyout, exposing the folder path, cover art, file list, total size, and actions.
/// </summary>
public partial class VideoDetailsViewModel : ObservableObject
{
    private const long Fat32MaxFileBytes = 4_294_967_295;

    private readonly IFileSystemService _fileSystemService;
    private readonly IProcessService? _processService;
    private readonly IMessenger? _messenger;
    private readonly ISettingsService? _settingsService;
    private readonly IClipboardService? _clipboardService;
    private GameEntry? _entry;

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FolderPath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? CoverImagePath { get; set; }

    [ObservableProperty]
    public partial bool HasCover { get; set; }

    [ObservableProperty]
    public partial bool HasNoCover { get; set; } = true;

    [ObservableProperty]
    public partial bool HasLargeFiles { get; set; }

    [ObservableProperty]
    public partial string CopyPathButtonText { get; set; } = "Copy path";

    [ObservableProperty]
    public partial string QueueActionMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasQueueActionMessage { get; set; }

    [ObservableProperty]
    public partial string Summary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsStatusVisible { get; set; }

    /// <summary>Gets the files contained in the video folder.</summary>
    public ObservableCollection<VideoFileInfo> Files { get; } = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoDetailsViewModel"/> class.
    /// </summary>
    public VideoDetailsViewModel(
        IFileSystemService fileSystemService,
        IProcessService? processService = null,
        IMessenger? messenger = null,
        ISettingsService? settingsService = null,
        IClipboardService? clipboardService = null)
    {
        _fileSystemService = fileSystemService ?? throw new ArgumentNullException(nameof(fileSystemService));
        _processService = processService;
        _messenger = messenger;
        _settingsService = settingsService;
        _clipboardService = clipboardService;
    }

    /// <summary>
    /// Populates entry cover metadata and loads the file list off the UI thread.
    /// </summary>
    public Task InitializeAsync(GameEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _entry = entry;
        CoverImagePath = entry.CoverImagePath;
        HasCover = entry.HasCover;
        HasNoCover = entry.HasNoCover;
        HasLargeFiles = entry.HasLargeFiles;
        CopyPathButtonText = "Copy path";
        QueueActionMessage = string.Empty;
        HasQueueActionMessage = false;

        return InitializeAsync(entry.Name, entry.FolderPath);
    }

    /// <summary>
    /// Loads the file list for the given folder off the UI thread.
    /// </summary>
    public async Task InitializeAsync(string title, string folderPath)
    {
        Title = title;
        FolderPath = folderPath;
        CopyPathButtonText = "Copy path";
        Files.Clear();

        (List<VideoFileInfo> files, long total, string? error) = await Task.Run(() => LoadFiles(folderPath));

        if (error != null)
        {
            StatusMessage = error;
            IsStatusVisible = true;
            Summary = string.Empty;
            return;
        }

        IsStatusVisible = false;
        if (!HasLargeFiles)
        {
            HasLargeFiles = files.Any(f => f.IsLarge);
        }

        foreach (VideoFileInfo file in files)
        {
            Files.Add(file);
        }

        Summary = $"{files.Count} file(s) \u2022 {FormattingHelpers.FormatBytes(total)}";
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

    private (List<VideoFileInfo> Files, long Total, string? Error) LoadFiles(string folderPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return ([], 0, "Folder not found");
            }

            if (_fileSystemService.FileExists(folderPath))
            {
                long fileLength = _fileSystemService.GetFileLength(folderPath);
                if (fileLength <= 0 && _entry is not null)
                {
                    fileLength = _entry.TotalBytes;
                }

                VideoFileInfo singleFile = new(
                    Path.GetFileName(folderPath),
                    FormattingHelpers.FormatBytes(fileLength),
                    fileLength > Fat32MaxFileBytes);
                return ([singleFile], fileLength, null);
            }

            if (!_fileSystemService.DirectoryExists(folderPath))
            {
                return ([], 0, "Folder not found");
            }

            List<(string RelativePath, long Length)> rawFiles = [.. _fileSystemService.EnumerateFilesRelative(folderPath)];
            List<VideoFileInfo> files = [.. rawFiles
                .OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)
                .Select(f => new VideoFileInfo(
                    f.RelativePath,
                    FormattingHelpers.FormatBytes(f.Length),
                    f.Length > Fat32MaxFileBytes))];

            return (files, rawFiles.Sum(f => f.Length), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return ([], 0, $"Unable to read folder: {ex.Message}");
        }
    }
}
