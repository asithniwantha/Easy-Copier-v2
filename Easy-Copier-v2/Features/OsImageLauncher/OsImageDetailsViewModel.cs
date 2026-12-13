using System.Buffers;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Platform;
using EasyCopier.Shared.UI.Helpers;
using Microsoft.Extensions.DependencyInjection;

namespace EasyCopier.Features.OsImageLauncher;

/// <summary>
/// ViewModel for the OS Image details flyout, providing properties for display dates, size, path, and quick actions.
/// </summary>
public sealed partial class OsImageDetailsViewModel : ObservableObject
{
    private const long Fat32MaxFileSizeBytes = 4_294_967_295L;
    private const int HashBufferSize = 4 * 1024 * 1024;

    private readonly IFileSystemService _fileSystemService;
    private readonly IProcessService? _processService;
    private readonly IIsoBootstrapperService? _isoBootstrapperService;
    private readonly IMessenger? _messenger;
    private readonly ISettingsService? _settingsService;
    private readonly IClipboardService? _clipboardService;
    private readonly IVentoyDriveDetector? _ventoyDetector;
    private readonly IDispatcherService? _dispatcherService;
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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasComputedSha256))]
    [NotifyPropertyChangedFor(nameof(Sha256VerificationText))]
    [NotifyPropertyChangedFor(nameof(IsSha256VerifiedMatch))]
    [NotifyPropertyChangedFor(nameof(HasSha256Mismatch))]
    [NotifyCanExecuteChangedFor(nameof(CopySha256Command))]
    public partial string ComputedSha256 { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Sha256VerificationText))]
    [NotifyPropertyChangedFor(nameof(IsSha256VerifiedMatch))]
    [NotifyPropertyChangedFor(nameof(HasSha256Mismatch))]
    public partial string ExpectedSha256 { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsComputingSha256 { get; set; }

    [ObservableProperty]
    public partial double Sha256ProgressPercent { get; set; }

    /// <summary>Gets whether a SHA-256 digest has been computed for the selected image.</summary>
    public bool HasComputedSha256 => !string.IsNullOrWhiteSpace(ComputedSha256);

    /// <summary>Gets whether the computed SHA-256 matches the expected checksum.</summary>
    public bool IsSha256VerifiedMatch => TryCompareSha256() == true;

    /// <summary>Gets whether both checksums are present and disagree.</summary>
    public bool HasSha256Mismatch => TryCompareSha256() == false;

    /// <summary>Gets human-readable verification status text comparing computed and expected hashes.</summary>
    public string Sha256VerificationText => TryCompareSha256() switch
    {
        true => "SHA-256 verified: matches expected checksum.",
        false => "SHA-256 mismatch: file checksum does not match expected value.",
        null => string.Empty
    };

    /// <summary>Gets the detected Ventoy multi-boot drives.</summary>
    public ObservableCollection<VentoyDriveInfo> VentoyDrives { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyToVentoyCommand))]
    public partial VentoyDriveInfo? SelectedVentoyDrive { get; set; }

    [ObservableProperty]
    public partial bool HasVentoyDrives { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="OsImageDetailsViewModel"/> class.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public OsImageDetailsViewModel(
        IFileSystemService fileSystemService,
        IProcessService? processService = null,
        IIsoBootstrapperService? isoBootstrapperService = null,
        IMessenger? messenger = null,
        ISettingsService? settingsService = null,
        IClipboardService? clipboardService = null,
        IVentoyDriveDetector? ventoyDetector = null,
        IDispatcherService? dispatcherService = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystemService);
        _fileSystemService = fileSystemService;
        _processService = processService;
        _isoBootstrapperService = isoBootstrapperService;
        _messenger = messenger;
        _settingsService = settingsService;
        _clipboardService = clipboardService;
        _ventoyDetector = ventoyDetector;
        _dispatcherService = dispatcherService;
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
        ComputedSha256 = string.Empty;
        Sha256ProgressPercent = 0;
        RefreshVentoyDrives();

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

    /// <summary>Computes the streaming SHA-256 digest of the selected OS image file.</summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task ComputeSha256Async(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(FilePath) || !_fileSystemService.FileExists(FilePath))
        {
            StatusMessage = "Image file not found on disk.";
            IsStatusVisible = true;
            return;
        }

        IsComputingSha256 = true;
        Sha256ProgressPercent = 0;
        ComputedSha256 = string.Empty;

        try
        {
            string digest = await Task.Run(() =>
            {
                using FileStream stream = new(
                    FilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    HashBufferSize,
                    FileOptions.SequentialScan);
                using IncrementalHash sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = ArrayPool<byte>.Shared.Rent(HashBufferSize);
                try
                {
                    long totalLength = stream.Length;
                    long totalRead = 0;
                    double lastReportedPct = -1;
                    long lastReportedMs = 0;
                    int bytesRead;

                    while ((bytesRead = stream.Read(buffer, 0, HashBufferSize)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        sha256.AppendData(buffer, 0, bytesRead);
                        totalRead += bytesRead;

                        if (totalLength > 0)
                        {
                            double pct = Math.Round((double)totalRead * 100.0 / totalLength, 1);
                            long nowMs = Environment.TickCount64;
                            if (pct - lastReportedPct >= 1.0 || nowMs - lastReportedMs >= 100)
                            {
                                lastReportedPct = pct;
                                lastReportedMs = nowMs;
                                ReportSha256Progress(pct);
                            }
                        }
                    }

                    byte[] hashBytes = sha256.GetHashAndReset();
                    return Convert.ToHexString(hashBytes);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }, cancellationToken);

            Sha256ProgressPercent = 100;
            ComputedSha256 = digest;
        }
        catch (OperationCanceledException)
        {
            ActionMessage = "SHA-256 calculation cancelled.";
            HasActionMessage = true;
        }
        catch (IOException ex)
        {
            StatusMessage = $"Failed to compute SHA-256: {ex.Message}";
            IsStatusVisible = true;
        }
        finally
        {
            IsComputingSha256 = false;
        }
    }

    /// <summary>Copies the computed SHA-256 digest to the clipboard.</summary>
    [RelayCommand(CanExecute = nameof(HasComputedSha256))]
    private void CopySha256()
    {
        if (string.IsNullOrWhiteSpace(ComputedSha256))
        {
            return;
        }

        bool copied = _clipboardService is not null
            ? CopyWithService(ComputedSha256)
            : ClipboardHelper.CopyText(ComputedSha256);

        if (copied)
        {
            ActionMessage = "Copied SHA-256 checksum to clipboard.";
            HasActionMessage = true;
        }
    }

    /// <summary>Refreshes connected Ventoy multi-boot drives.</summary>
    [RelayCommand]
    private void RefreshVentoyDrives()
    {
        VentoyDrives.Clear();
        if (_ventoyDetector is not null)
        {
            foreach (VentoyDriveInfo drive in _ventoyDetector.DetectVentoyDrives())
            {
                VentoyDrives.Add(drive);
            }
        }

        HasVentoyDrives = VentoyDrives.Count > 0;
        SelectedVentoyDrive = VentoyDrives.FirstOrDefault();
    }

    private bool CanCopyToVentoy() =>
        _messenger is not null
        && !string.IsNullOrWhiteSpace(FilePath)
        && SelectedVentoyDrive is not null;

    /// <summary>Queues the OS image for transfer to the selected Ventoy USB drive.</summary>
    [RelayCommand(CanExecute = nameof(CanCopyToVentoy))]
    private void CopyToVentoy()
    {
        if (_messenger is null || string.IsNullOrWhiteSpace(FilePath) || SelectedVentoyDrive is null)
        {
            return;
        }

        long totalBytes = _entry?.TotalBytes ?? _fileSystemService.GetFileLength(FilePath);
        bool hasLargeFiles = _entry?.HasLargeFiles ?? (totalBytes > Fat32MaxFileSizeBytes);
        AppSettings settings = _settingsService?.LoadSettingsSync() ?? new AppSettings();
        int price = FormattingHelpers.CalculatePrice(totalBytes, settings);

        TransferSourceItem sourceItem = new(ImageName, FilePath, totalBytes, price, hasLargeFiles);
        string driveRoot = Path.GetPathRoot(SelectedVentoyDrive.RootPath) ?? SelectedVentoyDrive.RootPath;
        _ = _messenger.Send(new EnqueueTransferRequestMessage((TransferSourceItem[])[sourceItem], driveRoot));

        ActionMessage = $"Queued \"{ImageName}\" to Ventoy drive ({SelectedVentoyDrive.DisplayName}).";
        HasActionMessage = true;
    }

    private void ReportSha256Progress(double pct)
    {
        if (_dispatcherService is null || _dispatcherService.HasThreadAccess)
        {
            Sha256ProgressPercent = pct;
            return;
        }

        _ = _dispatcherService.TryEnqueue(() => Sha256ProgressPercent = pct);
    }

    private bool CopyWithService(string text)
    {
        _clipboardService?.SetText(text);
        return _clipboardService is not null;
    }

    private bool? TryCompareSha256()
    {
        string computed = NormalizeHash(ComputedSha256);
        string expected = NormalizeHash(ExpectedSha256);
        if (computed.Length == 0 || expected.Length == 0)
        {
            return null;
        }

        return string.Equals(computed, expected, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeHash(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string trimmed = value.Trim();
        if (trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed["sha256:".Length..].Trim();
        }

        return trimmed;
    }
}
