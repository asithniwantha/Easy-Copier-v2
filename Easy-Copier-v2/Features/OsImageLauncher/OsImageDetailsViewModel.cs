using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Platform;
using EasyCopier.Shared.UI.Helpers;

namespace EasyCopier.Features.OsImageLauncher;

/// <summary>
/// ViewModel for the OS Image details flyout, providing properties for display dates, size, path, and quick actions.
/// </summary>
public sealed partial class OsImageDetailsViewModel : ObservableObject
{
    private const long Fat32MaxFileSizeBytes = 4_294_967_295L;

    private readonly IFileSystemService _fileSystemService;
    private readonly IProcessService? _processService;
    private readonly IIsoBootstrapperService? _isoBootstrapperService;
    private readonly IMessenger? _messenger;
    private readonly ISettingsService? _settingsService;
    private GameEntry? _entry;

    [ObservableProperty]
    public partial string ImageName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FilePath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FormattedSize { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasFormattedSize { get; set; }

    [ObservableProperty]
    public partial bool HasLargeFiles { get; set; }

    [ObservableProperty]
    public partial string CopyPathButtonText { get; set; } = "Copy path";

    [ObservableProperty]
    public partial string DateCreatedFormatted { get; set; } = "N/A";

    [ObservableProperty]
    public partial string DateModifiedFormatted { get; set; } = "N/A";

    [ObservableProperty]
    public partial string DateAccessedFormatted { get; set; } = "N/A";

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsStatusVisible { get; set; }

    [ObservableProperty]
    public partial string ActionMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasActionMessage { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="OsImageDetailsViewModel"/> class.
    /// </summary>
    public OsImageDetailsViewModel(
        IFileSystemService fileSystemService,
        IProcessService? processService = null,
        IIsoBootstrapperService? isoBootstrapperService = null,
        IMessenger? messenger = null,
        ISettingsService? settingsService = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystemService);
        _fileSystemService = fileSystemService;
        _processService = processService;
        _isoBootstrapperService = isoBootstrapperService;
        _messenger = messenger;
        _settingsService = settingsService;
    }

    /// <summary>
    /// Initializes the ViewModel details from a <see cref="GameEntry"/>, capturing size and FAT32 warning state.
    /// </summary>
    public void Initialize(GameEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        FormattedSize = FormattingHelpers.FormatBytes(entry.TotalBytes);
        HasFormattedSize = entry.TotalBytes > 0;
        HasLargeFiles = entry.HasLargeFiles;
        Initialize(entry.Name, entry.FolderPath);
        _entry = entry;
    }

    /// <summary>
    /// Initializes the ViewModel details by reading file/directory metadata from the specified file system path.
    /// </summary>
    public void Initialize(string name, string path)
    {
        _entry = null;
        ImageName = name;
        FilePath = path;
        CopyPathButtonText = "Copy path";
        ActionMessage = string.Empty;
        HasActionMessage = false;

        (DateTime? created, DateTime? modified, DateTime? accessed) = _fileSystemService.GetPathMetadata(path);

        if (!created.HasValue && !modified.HasValue && !accessed.HasValue)
        {
            StatusMessage = "File or folder not found";
            IsStatusVisible = true;
            DateCreatedFormatted = "N/A";
            DateModifiedFormatted = "N/A";
            DateAccessedFormatted = "N/A";
            return;
        }

        IsStatusVisible = false;
        StatusMessage = string.Empty;
        const string dateFormat = "dd/MM/yyyy hh:mm tt";

        DateCreatedFormatted = created.HasValue
            ? created.Value.ToString(dateFormat, CultureInfo.CurrentCulture)
            : "N/A";

        DateModifiedFormatted = modified.HasValue
            ? modified.Value.ToString(dateFormat, CultureInfo.CurrentCulture)
            : "N/A";

        DateAccessedFormatted = accessed.HasValue
            ? accessed.Value.ToString(dateFormat, CultureInfo.CurrentCulture)
            : "N/A";
    }

    [RelayCommand]
    private void CopyPath()
    {
        if (ClipboardHelper.CopyText(FilePath))
        {
            CopyPathButtonText = "Copied!";
        }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (!string.IsNullOrWhiteSpace(FilePath))
        {
            _processService?.OpenInExplorer(FilePath);
        }
    }

    [RelayCommand]
    private async Task OpenInRufusAsync()
    {
        if (_isoBootstrapperService is null || string.IsNullOrWhiteSpace(FilePath))
        {
            return;
        }

        (_, string message) = await _isoBootstrapperService.LaunchWithIsoAsync(FilePath);
        ActionMessage = message;
        HasActionMessage = !string.IsNullOrWhiteSpace(message);
    }

    [RelayCommand]
    private void AddToQueue()
    {
        if (_messenger is null || string.IsNullOrWhiteSpace(FilePath))
        {
            return;
        }

        long totalBytes = _entry?.TotalBytes ?? _fileSystemService.GetFileLength(FilePath);
        bool hasLargeFiles = _entry?.HasLargeFiles ?? (totalBytes > Fat32MaxFileSizeBytes);
        AppSettings settings = _settingsService?.LoadSettingsSync() ?? new AppSettings();
        int price = FormattingHelpers.CalculatePrice(totalBytes, settings);

        TransferSourceItem sourceItem = new(ImageName, FilePath, totalBytes, price, hasLargeFiles);
        _ = _messenger.Send(new EnqueueTransferRequestMessage((TransferSourceItem[])[sourceItem]));

        ActionMessage = $"Added \"{ImageName}\" to transfer queue.";
        HasActionMessage = true;
    }
}
