using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Platform;
using EasyCopier.Shared.UI.Helpers;

namespace EasyCopier.Features.OsImageLauncher;

/// <summary>
/// ViewModel for the OS Image details flyout, providing properties for display dates, size, path, and quick actions.
/// </summary>
public sealed partial class OsImageDetailsViewModel : ObservableObject
{
    private readonly IFileSystemService _fileSystemService;
    private readonly IProcessService? _processService;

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

    /// <summary>
    /// Initializes a new instance of the <see cref="OsImageDetailsViewModel"/> class.
    /// </summary>
    public OsImageDetailsViewModel(IFileSystemService fileSystemService, IProcessService? processService = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystemService);
        _fileSystemService = fileSystemService;
        _processService = processService;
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
    }

    /// <summary>
    /// Initializes the ViewModel details by reading file/directory metadata from the specified file system path.
    /// </summary>
    public void Initialize(string name, string path)
    {
        ImageName = name;
        FilePath = path;
        CopyPathButtonText = "Copy path";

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
}
