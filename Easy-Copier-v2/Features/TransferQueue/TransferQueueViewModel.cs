using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Models;
using EasyCopier.Shared.Platform;
using EasyCopier.Shared.UI.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// ViewModel managing removable drive selection, pre-copy validation, destination folder overrides,
/// conflict prompts, and background queue job orchestration.
/// </summary>
public sealed partial class TransferQueueViewModel
    : ObservableRecipient, IRecipient<EnqueueTransferRequestMessage>, IDisposable
{
    private const long CancelConfirmationThresholdBytes = 25L * 1024 * 1024;
    private const double CancelConfirmationThresholdPercent = 10.0;
    private const double LowSpaceThresholdPercent = 85.0;

    private readonly IDriveCoordinatorService _driveCoordinatorService;
    private readonly ITransferQueueService _transferQueueService;
    private readonly IFolderStatsService _folderStatsService;
    private readonly IFolderPickerService _folderPickerService;
    private readonly IFileSystemService _fileSystemService;
    private readonly IConflictPromptService _conflictPromptService;
    private readonly IProcessService _processService;
    private readonly IDialogService _dialogService;
    private readonly IDispatcherService _dispatcherService;
    private readonly ILogger<TransferQueueViewModel> _logger;
    private readonly ITransferQueuePersistenceService? _queuePersistenceService;
    private readonly IDriveProfileService? _driveProfileService;
    private readonly Channel<EnqueueWorkItem> _enqueueChannel = Channel.CreateUnbounded<EnqueueWorkItem>(
        new UnboundedChannelOptions { SingleReader = true });

    private string? _profileAppliedDestination;
    private int _profileLoadVersion;
    private int _isDisposed;
    private readonly List<TransferQueueItem> _observedQueueItems = [];

    private sealed record EnqueueWorkItem(
        IReadOnlyList<GameEntry> Entries,
        string? TargetDriveLetter,
        TaskCompletionSource? Completion);

    /// <summary>Gets the observable collection of discovered removable drives.</summary>
    public ObservableCollection<RemovableDrive> AvailableDrives { get; } = [];

    /// <summary>Gets the observable collection of validation warnings or errors for the current copy request.</summary>
    public ObservableCollection<ValidationResult> ValidationMessages { get; } = [];

    /// <summary>Gets the live collection of transfer queue jobs.</summary>
    public ObservableCollection<TransferQueueItem> TransferQueue => _transferQueueService.QueueItems;

    /// <summary>Gets selectable drive wrappers for multi-drive broadcast queueing.</summary>
    public ObservableCollection<SelectableBroadcastDrive> BroadcastDrives { get; } = [];

    /// <summary>Gets a value indicating whether more than one removable drive is connected for multi-drive broadcasting.</summary>
    public bool HasMultipleDrives => AvailableDrives.Count > 1;

    /// <summary>Gets the count of drives checked for broadcast copying.</summary>
    public int SelectedBroadcastCount => BroadcastDrives.Count(d => d.IsSelected);

    /// <summary>Gets a value indicating whether at least one broadcast drive is checked.</summary>
    public bool HasSelectedBroadcastDrives => SelectedBroadcastCount > 0;

    /// <summary>Gets aggregated active progress summaries grouped by target drive letter.</summary>
    public ObservableCollection<DriveTransferSummary> ActiveDriveSummaries { get; } = [];

    /// <summary>Gets a value indicating whether at least one drive has active transfers.</summary>
    public bool HasActiveDriveSummaries => ActiveDriveSummaries.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedDrive))]
    [NotifyPropertyChangedFor(nameof(DriveSpaceSummary))]
    [NotifyPropertyChangedFor(nameof(DriveDetailsSummary))]
    [NotifyPropertyChangedFor(nameof(IsSelectedDriveLowSpace))]
    [NotifyPropertyChangedFor(nameof(DriveUsedPercentLabel))]
    public partial RemovableDrive? SelectedDrive { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCustomDestination))]
    public partial string? CustomDestinationPath { get; set; }

    [ObservableProperty]
    public partial bool IsTransferring { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsDryRunMode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveDriveProfile))]
    [NotifyPropertyChangedFor(nameof(ActiveDriveProfileSummary))]
    public partial DriveProfile? ActiveDriveProfile { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedProfileConflictLabel))]
    public partial CopyAction SelectedProfileConflictAction { get; set; } = CopyAction.Default;

    /// <summary>Gets a value indicating whether the selected drive has a saved profile.</summary>
    public bool HasActiveDriveProfile => ActiveDriveProfile is not null;

    /// <summary>Gets the human-readable summary of the active per-drive profile.</summary>
    public string ActiveDriveProfileSummary
    {
        get
        {
            if (ActiveDriveProfile is null)
            {
                return string.Empty;
            }

            List<string> parts = [];
            if (!string.IsNullOrWhiteSpace(ActiveDriveProfile.DefaultDestinationSubfolder))
            {
                parts.Add($"\\{ActiveDriveProfile.DefaultDestinationSubfolder}");
            }

            if (ActiveDriveProfile.DefaultConflictAction != CopyAction.Default)
            {
                parts.Add($"Conflict: {ActiveDriveProfile.DefaultConflictAction}");
            }

            if (ActiveDriveProfile.VerificationModeOverride is { } mode)
            {
                parts.Add($"Verify: {mode}");
            }

            return parts.Count > 0 ? $"Profile: {string.Join(" \u2022 ", parts)}" : "Profile saved";
        }
    }

    /// <summary>Gets the display label for the conflict policy applied when saving a drive profile.</summary>
    public string SelectedProfileConflictLabel => SelectedProfileConflictAction switch
    {
        CopyAction.Replace => "Conflict: Replace",
        CopyAction.Merge => "Conflict: Merge",
        CopyAction.Skip => "Conflict: Skip",
        _ => "Conflict: Prompt"
    };

    /// <summary>Gets a value indicating whether a target removable drive is currently selected.</summary>
    public bool HasSelectedDrive => SelectedDrive is not null;

    /// <summary>Gets a value indicating whether any removable drives were detected.</summary>
    public bool HasAvailableDrives => AvailableDrives.Count > 0;

    /// <summary>Gets a value indicating whether no removable drives are currently connected.</summary>
    public bool HasNoDrives => AvailableDrives.Count == 0;

    /// <summary>Gets a value indicating whether the selected drive is at or above the low-space warning threshold.</summary>
    public bool IsSelectedDriveLowSpace => SelectedDrive is { UsedPercentage: >= LowSpaceThresholdPercent };

    /// <summary>Gets a short formatted percentage label for the selected drive's used capacity.</summary>
    public string DriveUsedPercentLabel => SelectedDrive is null ? string.Empty : $"{SelectedDrive.UsedPercentage:0}% used";

    /// <summary>Gets a value indicating whether a custom destination directory override is specified.</summary>
    public bool HasCustomDestination => !string.IsNullOrEmpty(CustomDestinationPath);

    /// <summary>Gets a value indicating whether any items exist in the transfer queue.</summary>
    public bool HasQueueItems => TransferQueue.Count > 0;

    /// <summary>Gets a value indicating whether the transfer queue is empty.</summary>
    public bool IsQueueEmpty => TransferQueue.Count == 0;

    /// <summary>Gets the total number of items in the transfer queue.</summary>
    public int QueueCount => TransferQueue.Count;

    /// <summary>Gets a formatted summary of free and total capacity for <see cref="SelectedDrive"/>.</summary>
    public string DriveSpaceSummary => SelectedDrive is null
        ? string.Empty
        : $"{FormattingHelpers.FormatBytes(SelectedDrive.FreeBytes)} free of {FormattingHelpers.FormatBytes(SelectedDrive.TotalBytes)}";

    /// <summary>Gets a formatted summary of drive letter, brand, and file system for <see cref="SelectedDrive"/>.</summary>
    public string DriveDetailsSummary => SelectedDrive is null
        ? string.Empty
        : $"{SelectedDrive.DriveLetter} \u2022 {SelectedDrive.Brand} \u2022 {SelectedDrive.FileSystem}";

    /// <summary>Occurs when a new transfer job is added to the queue.</summary>
    public event EventHandler? ItemQueued;

    /// <summary>Occurs when a drive batch finishes execution.</summary>
    public event EventHandler<(string Title, string Message, bool IsSuccess)>? BatchCompleted;

    /// <summary>
    /// Initializes a new instance of the <see cref="TransferQueueViewModel"/> class.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public TransferQueueViewModel(
        IDriveCoordinatorService driveCoordinatorService,
        ITransferQueueService transferQueueService,
        IFolderStatsService folderStatsService,
        IFolderPickerService folderPickerService,
        IFileSystemService fileSystemService,
        IConflictPromptService conflictPromptService,
        IProcessService processService,
        IDialogService dialogService,
        IDispatcherService dispatcherService,
        IMessenger messenger,
        ILogger<TransferQueueViewModel> logger,
        ITransferQueuePersistenceService? queuePersistenceService = null,
        IDriveProfileService? driveProfileService = null)
        : base(messenger)
    {
        ArgumentNullException.ThrowIfNull(driveCoordinatorService);
        ArgumentNullException.ThrowIfNull(transferQueueService);
        ArgumentNullException.ThrowIfNull(folderStatsService);
        ArgumentNullException.ThrowIfNull(folderPickerService);
        ArgumentNullException.ThrowIfNull(fileSystemService);
        ArgumentNullException.ThrowIfNull(conflictPromptService);
        ArgumentNullException.ThrowIfNull(processService);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(dispatcherService);
        ArgumentNullException.ThrowIfNull(logger);

        _driveCoordinatorService = driveCoordinatorService;
        _transferQueueService = transferQueueService;
        _folderStatsService = folderStatsService;
        _folderPickerService = folderPickerService;
        _fileSystemService = fileSystemService;
        _conflictPromptService = conflictPromptService;
        _processService = processService;
        _dialogService = dialogService;
        _dispatcherService = dispatcherService;
        _logger = logger;
        _queuePersistenceService = queuePersistenceService;
        _driveProfileService = driveProfileService;

        _driveCoordinatorService.DrivesChanged += OnDrivesChanged;
        _transferQueueService.ItemCompleted += OnQueueItemCompleted;
        _transferQueueService.BatchCompleted += OnQueueBatchCompleted;
        AvailableDrives.CollectionChanged += OnAvailableDrivesCollectionChanged;
        TransferQueue.CollectionChanged += OnTransferQueueCollectionChanged;
        SyncQueueItemSubscriptions();
        UpdateActiveDriveSummaries();

        _ = Task.Run(RunEnqueueWorkerAsync);
        IsActive = true;
    }

    private bool IsDisposed => Volatile.Read(ref _isDisposed) != 0;

    /// <summary>Starts hardware drive monitoring and performs initial removable drive enumeration.</summary>
    public async Task InitializeAsync()
    {
        if (IsDisposed)
        {
            return;
        }

        _driveCoordinatorService.StartWatching();
        await RefreshDrivesAsync();
        await OfferResumePreviousQueueAsync();
    }

    private async Task OfferResumePreviousQueueAsync()
    {
        if (_queuePersistenceService is null || IsDisposed)
        {
            return;
        }

        try
        {
            IReadOnlyList<PersistedTransferQueueBatch> pendingBatches = await _queuePersistenceService.LoadPendingItemsAsync();
            if (pendingBatches.Count == 0 || IsDisposed)
            {
                return;
            }

            int totalItems = pendingBatches.Sum(b => b.Items.Count);
            bool resume = await _dialogService.ShowConfirmationDialogAsync(
                "Resume Previous Queue",
                $"Found {pendingBatches.Count} unfinished transfer batch(es) ({totalItems} item(s)) from a previous session. Would you like to resume them?",
                "Resume Queue",
                "Discard");

            if (IsDisposed)
            {
                return;
            }

            if (!resume)
            {
                await _queuePersistenceService.ClearAllAsync();
                StatusMessage = "Discarded previous transfer queue.";
                return;
            }

            int resumedCount = 0;
            int skippedDisconnected = 0;
            foreach (PersistedTransferQueueBatch batch in pendingBatches)
            {
                RemovableDrive? liveDrive = AvailableDrives.FirstOrDefault(d =>
                    string.Equals(d.DriveLetter, batch.TargetDrive.DriveLetter, StringComparison.OrdinalIgnoreCase));

                if (liveDrive is null)
                {
                    skippedDisconnected++;
                    continue;
                }

                await _queuePersistenceService.RemovePendingItemAsync(batch.QueueItemId);
                _ = batch.VerificationModeOverride is { } verificationOverride
                    ? _transferQueueService.Enqueue(
                        batch.Items,
                        liveDrive,
                        batch.DestinationPath,
                        new TransferEnqueueOptions(IsDryRun: false, VerificationModeOverride: verificationOverride))
                    : _transferQueueService.Enqueue(batch.Items, liveDrive, batch.DestinationPath);
                resumedCount++;
            }

            StatusMessage = skippedDisconnected > 0
                ? $"Resumed {resumedCount} batch(es); kept {skippedDisconnected} batch(es) waiting for disconnected drive(s)."
                : $"Resumed {resumedCount} previous transfer batch(es).";
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Failed to restore pending transfer queue from SQLite.");
        }
    }

    partial void OnSelectedDriveChanged(RemovableDrive? value)
    {
        if (value is null)
        {
            ActiveDriveProfile = null;
            SelectedProfileConflictAction = CopyAction.Default;
            if (_profileAppliedDestination is not null
                && string.Equals(CustomDestinationPath, _profileAppliedDestination, StringComparison.OrdinalIgnoreCase))
            {
                CustomDestinationPath = null;
            }

            _profileAppliedDestination = null;
            return;
        }

        _ = LoadActiveDriveProfileAsync(value);
    }

    private async Task LoadActiveDriveProfileAsync(RemovableDrive drive)
    {
        if (_driveProfileService is null || IsDisposed)
        {
            return;
        }

        int version = Interlocked.Increment(ref _profileLoadVersion);
        try
        {
            DriveProfile? profile = await _driveProfileService.GetProfileAsync(drive);
            if (IsDisposed || Volatile.Read(ref _profileLoadVersion) != version)
            {
                return;
            }

            if (SelectedDrive is null || !string.Equals(SelectedDrive.DriveLetter, drive.DriveLetter, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            ActiveDriveProfile = profile;
            SelectedProfileConflictAction = profile?.DefaultConflictAction ?? CopyAction.Default;

            if (profile is not null && !string.IsNullOrWhiteSpace(profile.DefaultDestinationSubfolder))
            {
                string resolved = _driveProfileService.ResolveDestinationPath(drive, profile);
                _profileAppliedDestination = resolved;
                CustomDestinationPath = resolved;
            }
            else if (_profileAppliedDestination is not null
                     && string.Equals(CustomDestinationPath, _profileAppliedDestination, StringComparison.OrdinalIgnoreCase))
            {
                _profileAppliedDestination = null;
                CustomDestinationPath = null;
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Failed to load per-drive profile for {Drive}.", drive.DriveLetter);
        }
    }

    /// <summary>Evaluates a fast whole-batch preflight summary for <paramref name="entries"/> on the selected drive.</summary>
    public BatchPreflightSummary? EvaluateBatchPreflight(IReadOnlyList<GameEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        if (SelectedDrive is null || entries.Count == 0)
        {
            return null;
        }

        long reserved = _transferQueueService.GetReservedBytes(SelectedDrive.DriveLetter);
        return BatchPreflightEvaluator.Evaluate(entries, SelectedDrive, reserved);
    }

    /// <summary>Runs detailed whole-batch validation against the selected drive without enqueuing items.</summary>
    public async Task RunFullPreflightAsync(IReadOnlyList<GameEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        if (SelectedDrive is null || entries.Count == 0)
        {
            return;
        }

        try
        {
            string destinationPath = CustomDestinationPath ?? $"{SelectedDrive.DriveLetter}\\";
            RemovableDrive driveForValidation = GetDriveForValidation(SelectedDrive);
            IReadOnlyList<ValidationResult> validation = await _driveCoordinatorService.ValidateTransferAsync(
                entries,
                driveForValidation,
                destinationPath);

            ValidationMessages.UpdateFrom(validation);
            StatusMessage = validation.Any(v => v.Severity == ValidationSeverity.Error)
                ? "Preflight found blocking issues. See validation details."
                : $"Preflight ready: {entries.Count} item(s) validated for {SelectedDrive.DriveLetter}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or InvalidOperationException or ArgumentException)
        {
            _logger.LogWarning(ex, "Preflight validation failed.");
            StatusMessage = $"Preflight error: {ex.Message}";
        }
    }

    /// <summary>Cycles the default conflict action stored with the active drive profile.</summary>
    [RelayCommand]
    private void CycleDriveProfileConflictAction()
    {
        SelectedProfileConflictAction = SelectedProfileConflictAction switch
        {
            CopyAction.Default => CopyAction.Merge,
            CopyAction.Merge => CopyAction.Replace,
            CopyAction.Replace => CopyAction.Skip,
            _ => CopyAction.Default
        };
    }

    /// <summary>Saves the current drive subfolder and conflict policy as a reusable per-drive profile.</summary>
    [RelayCommand]
    private async Task SaveCurrentDriveProfileAsync()
    {
        if (_driveProfileService is null || SelectedDrive is null)
        {
            return;
        }

        RemovableDrive drive = SelectedDrive;
        string driveRoot = $"{drive.DriveLetter}\\";
        string subfolder = string.Empty;

        if (!string.IsNullOrWhiteSpace(CustomDestinationPath)
            && Path.GetFullPath(CustomDestinationPath).StartsWith(Path.GetFullPath(driveRoot), StringComparison.OrdinalIgnoreCase))
        {
            string relative = Path.GetRelativePath(driveRoot, CustomDestinationPath);
            if (!string.Equals(relative, ".", StringComparison.Ordinal))
            {
                subfolder = relative;
            }
        }

        DriveProfile profile = new(
            _driveProfileService.ComputeProfileKey(drive),
            string.IsNullOrWhiteSpace(drive.DriveLabel) ? drive.DriveLetter : drive.DriveLabel,
            subfolder,
            SelectedProfileConflictAction,
            ActiveDriveProfile?.VerificationModeOverride);

        try
        {
            await _driveProfileService.SaveProfileAsync(profile);
            ActiveDriveProfile = profile;
            _profileAppliedDestination = string.IsNullOrWhiteSpace(subfolder)
                ? null
                : _driveProfileService.ResolveDestinationPath(drive, profile);
            StatusMessage = $"Saved profile for {drive.DriveLetter} ({ActiveDriveProfileSummary}).";
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Failed to save drive profile for {Drive}.", drive.DriveLetter);
            StatusMessage = $"Could not save drive profile: {ex.Message}";
        }
    }

    /// <summary>Deletes the saved per-drive profile for the currently selected drive.</summary>
    [RelayCommand]
    private async Task ClearDriveProfileAsync()
    {
        if (_driveProfileService is null || ActiveDriveProfile is null)
        {
            return;
        }

        string key = ActiveDriveProfile.ProfileKey;
        try
        {
            await _driveProfileService.DeleteProfileAsync(key);
            ActiveDriveProfile = null;
            SelectedProfileConflictAction = CopyAction.Default;
            if (_profileAppliedDestination is not null
                && string.Equals(CustomDestinationPath, _profileAppliedDestination, StringComparison.OrdinalIgnoreCase))
            {
                CustomDestinationPath = null;
            }

            _profileAppliedDestination = null;
            StatusMessage = "Cleared saved drive profile.";
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Failed to delete drive profile {Key}.", key);
        }
    }

    /// <summary>Asynchronously queries connected removable storage devices and updates <see cref="AvailableDrives"/>.</summary>
    [RelayCommand]
    public async Task RefreshDrivesAsync()
    {
        try
        {
            StatusMessage = "Refreshing drives...";
            IReadOnlyList<RemovableDrive> drives = await _driveCoordinatorService.GetRemovableDrivesAsync();

            AvailableDrives.UpdateFrom(drives);

            if (AvailableDrives.Count == 0)
            {
                StatusMessage = "No removable drives found";
                SelectedDrive = null;
            }
            else
            {
                StatusMessage = $"Found {AvailableDrives.Count} removable drive(s)";
                if (SelectedDrive is null || !AvailableDrives.Any(d => string.Equals(d.DriveLetter, SelectedDrive.DriveLetter, StringComparison.OrdinalIgnoreCase)))
                {
                    SelectedDrive = AvailableDrives[0];
                }
                else
                {
                    // Refresh SelectedDrive reference to latest space metrics
                    RemovableDrive updated = AvailableDrives.First(d => string.Equals(d.DriveLetter, SelectedDrive.DriveLetter, StringComparison.OrdinalIgnoreCase));
                    SelectedDrive = updated;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ManagementException or COMException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Error refreshing removable drives.");
            StatusMessage = $"Error refreshing drives: {ex.Message}";
        }
    }

    /// <summary>Prompts the user to pick a custom destination directory path on the selected target drive.</summary>
    [RelayCommand]
    private async Task SelectCustomDestinationAsync()
    {
        if (SelectedDrive is null)
        {
            return;
        }

        string? selectedFolder = await _folderPickerService.PickFolderAsync($"{SelectedDrive.DriveLetter}\\");
        if (!string.IsNullOrEmpty(selectedFolder))
        {
            string rootDrive = Path.GetPathRoot(selectedFolder) ?? string.Empty;
            if (!rootDrive.Equals($"{SelectedDrive.DriveLetter}\\", StringComparison.OrdinalIgnoreCase))
            {
                StatusMessage = $"Selected destination must be on the target drive ({SelectedDrive.DriveLetter}).";
                return;
            }

            CustomDestinationPath = selectedFolder;
        }
    }

    /// <summary>Clears the custom destination directory path override.</summary>
    [RelayCommand]
    private void ClearCustomDestination()
    {
        CustomDestinationPath = null;
    }

    /// <summary>
    /// Validates the supplied <paramref name="entries"/> against the target drive, resolves conflicts,
    /// and enqueues them for background copying on the serialized enqueue channel.
    /// </summary>
    public async Task EnqueueEntriesAsync(IReadOnlyList<GameEntry> entries, string? targetDriveLetter = null)
    {
        ArgumentNullException.ThrowIfNull(entries);

        if (IsDisposed || entries.Count == 0)
        {
            return;
        }

        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_enqueueChannel.Writer.TryWrite(new EnqueueWorkItem(entries, targetDriveLetter, completion)))
        {
            return;
        }

        await completion.Task;
    }

    /// <summary>
    /// Broadcasts <paramref name="entries"/> sequentially through conflict resolution and enqueues onto each drive in <paramref name="drives"/>.
    /// </summary>
    public async Task<int> EnqueueToMultipleDrivesAsync(
        IReadOnlyList<GameEntry> entries,
        IReadOnlyList<RemovableDrive> drives)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(drives);

        if (IsDisposed || entries.Count == 0 || drives.Count == 0)
        {
            return 0;
        }

        List<RemovableDrive> distinctDrives = drives
            .GroupBy(d => d.DriveLetter, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        int enqueuedDrives = 0;
        foreach (RemovableDrive drive in distinctDrives)
        {
            int beforeCount = TransferQueue.Count;
            await EnqueueEntriesAsync(entries, drive.DriveLetter);
            if (TransferQueue.Count > beforeCount)
            {
                enqueuedDrives++;
            }
        }

        if (enqueuedDrives > 0)
        {
            StatusMessage = $"Queued {entries.Count} item(s) to {enqueuedDrives} drive(s).";
        }

        return enqueuedDrives;
    }

    private async Task ProcessEnqueueCoreAsync(IReadOnlyList<GameEntry> entries, string? targetDriveLetter)
    {
        RemovableDrive? targetDrive = !string.IsNullOrWhiteSpace(targetDriveLetter)
            ? AvailableDrives.FirstOrDefault(d => string.Equals(d.DriveLetter, targetDriveLetter, StringComparison.OrdinalIgnoreCase)) ?? SelectedDrive
            : SelectedDrive;

        if (targetDrive is null || entries.Count == 0)
        {
            return;
        }

        try
        {
            DriveProfile? profile = ActiveDriveProfile;
            if (profile is null && _driveProfileService is not null)
            {
                profile = await _driveProfileService.GetProfileAsync(targetDrive);
            }

            string destinationPath = CustomDestinationPath
                ?? (_driveProfileService is not null
                    ? _driveProfileService.ResolveDestinationPath(targetDrive, profile)
                    : $"{targetDrive.DriveLetter}\\");
            RemovableDrive driveForValidation = GetDriveForValidation(targetDrive);

            IReadOnlyList<ValidationResult> validation = await _driveCoordinatorService.ValidateTransferAsync(
                entries,
                driveForValidation,
                destinationPath);

            ValidationMessages.UpdateFrom(validation);

            if (!IsDryRunMode && validation.Any(v => v.Severity == ValidationSeverity.Error))
            {
                StatusMessage = "Cannot queue transfer: validation failed. See warnings.";
                return;
            }

            List<TransferItem> itemsToQueue = await BuildItemsToQueueAsync(
                entries,
                destinationPath,
                profile?.DefaultConflictAction ?? CopyAction.Default);

            if (itemsToQueue.Count > 0)
            {
                bool hasCustomOptions = IsDryRunMode || profile?.VerificationModeOverride is not null;
                _ = hasCustomOptions
                    ? _transferQueueService.Enqueue(
                        itemsToQueue,
                        targetDrive,
                        destinationPath,
                        new TransferEnqueueOptions(IsDryRunMode, profile?.VerificationModeOverride))
                    : _transferQueueService.Enqueue(itemsToQueue, targetDrive, destinationPath);

                StatusMessage = IsDryRunMode
                    ? $"Queued dry run of {itemsToQueue.Count} item(s) for {targetDrive.DriveLetter} (simulation only)"
                    : $"Queued {itemsToQueue.Count} item(s) for {targetDrive.DriveLetter} ({TransferQueue.Count} in queue)";
                IsTransferring = TransferQueue.Any(i => i.IsActive);
                ItemQueued?.Invoke(this, EventArgs.Empty);

                if (profile is null || string.IsNullOrWhiteSpace(profile.DefaultDestinationSubfolder))
                {
                    ClearCustomDestination();
                }
            }
            else
            {
                StatusMessage = "No items to queue (all skipped).";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or InvalidOperationException or OperationCanceledException or ArgumentException)
        {
            _logger.LogError(ex, "Queue error while enqueuing transfer entries.");
            StatusMessage = $"Queue error: {ex.Message}";
        }
    }

    /// <summary>Clears all completed, failed, or cancelled items from the transfer queue.</summary>
    [RelayCommand]
    private void ClearFinishedQueueItems() => _transferQueueService.ClearFinished();

    /// <summary>Toggles expanded speed graph visibility for the given queue card.</summary>
    [RelayCommand]
    private static void ToggleSpeedGraph(TransferQueueItem? item)
    {
        if (item is not null)
        {
            item.IsSpeedGraphExpanded = !item.IsSpeedGraphExpanded;
        }
    }

    /// <summary>Cancels a queued or in-progress transfer queue item, confirming when significant progress was already made.</summary>
    [RelayCommand]
    private Task CancelQueueItemAsync(TransferQueueItem? item)
    {
        if (item is null || !item.IsActive)
        {
            return Task.CompletedTask;
        }

        bool needsConfirmation = item.Status == TransferQueueItemStatus.InProgress
            && (item.EstimatedBytesCopied >= CancelConfirmationThresholdBytes
                || item.ProgressPercentage >= CancelConfirmationThresholdPercent);

        if (!needsConfirmation)
        {
            _transferQueueService.CancelItem(item);
            return Task.CompletedTask;
        }

        return ConfirmAndCancelRunningItemAsync(item);
    }

    private async Task ConfirmAndCancelRunningItemAsync(TransferQueueItem item)
    {
        string copiedText = FormattingHelpers.FormatBytes(item.EstimatedBytesCopied);
        bool confirmed = await _dialogService.ShowConfirmationDialogAsync(
            "Cancel transfer?",
            $"About {copiedText} ({item.ProgressPercentage:0}%) of \"{item.ItemsSummary}\" has already been copied. Cancel anyway?",
            "Cancel transfer",
            "Keep copying");

        if (confirmed && !IsDisposed)
        {
            _transferQueueService.CancelItem(item);
        }
    }

    /// <summary>Re-enqueues a failed or cancelled transfer queue item for execution.</summary>
    [RelayCommand]
    private void RetryQueueItem(TransferQueueItem? item)
    {
        if (item is not null)
        {
            _transferQueueService.RetryItem(item);
            IsTransferring = TransferQueue.Any(i => i.IsActive);
        }
    }

    /// <summary>Re-enqueues only the failed items or sub-files within a failed transfer queue item.</summary>
    [RelayCommand]
    private void RetryFailedFilesQueueItem(TransferQueueItem? item)
    {
        if (item is not null)
        {
            _transferQueueService.RetryFailedFiles(item);
            IsTransferring = TransferQueue.Any(i => i.IsActive);
        }
    }

    /// <summary>Cancels all active or queued transfers immediately.</summary>
    public void CancelAllActiveTransfers()
    {
        foreach (TransferQueueItem item in TransferQueue.Where(i => i.IsActive).ToList())
        {
            _transferQueueService.CancelItem(item);
        }

        IsTransferring = TransferQueue.Any(i => i.IsActive);
    }

    /// <summary>Opens the root directory of the selected drive in Windows File Explorer.</summary>
    [RelayCommand]
    private void OpenDriveInExplorer()
    {
        OpenDriveInExplorerByLetter(SelectedDrive?.DriveLetter);
    }

    /// <summary>Opens the root directory of the specified drive letter in Windows File Explorer.</summary>
    public void OpenDriveInExplorerByLetter(string? driveLetter)
    {
        if (!string.IsNullOrWhiteSpace(driveLetter))
        {
            string normalized = driveLetter.Trim().TrimEnd('\\');
            _processService.OpenInExplorer($"{normalized}\\");
        }
    }

    /// <summary>Retries all failed queue items targeting <paramref name="driveLetter"/> (or all drives when omitted).</summary>
    public int RetryFailedItemsForDrive(string? driveLetter = null)
    {
        string? normalized = string.IsNullOrWhiteSpace(driveLetter) ? null : driveLetter.Trim().TrimEnd('\\');
        List<TransferQueueItem> failedItems = TransferQueue
            .Where(i => i.Status == TransferQueueItemStatus.Failed
                        && (normalized is null
                            || string.Equals(i.TargetDrive.DriveLetter.Trim().TrimEnd('\\'), normalized, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        foreach (TransferQueueItem item in failedItems)
        {
            if (item.CanRetryFailedFilesOnly)
            {
                _transferQueueService.RetryFailedFiles(item);
            }
            else
            {
                _transferQueueService.RetryItem(item);
            }
        }

        if (failedItems.Count > 0)
        {
            IsTransferring = TransferQueue.Any(i => i.IsActive);
        }

        return failedItems.Count;
    }

    /// <summary>Opens the Windows native format dialog for the selected drive after safety checks and confirmation.</summary>
    [RelayCommand]
    private async Task FormatDriveAsync()
    {
        if (SelectedDrive is not { } drive)
        {
            return;
        }

        if (TransferQueue.Any(i => i.IsActive && string.Equals(i.TargetDrive.DriveLetter, drive.DriveLetter, StringComparison.OrdinalIgnoreCase)))
        {
            await _dialogService.ShowMessageDialogAsync(
                "Drive in use",
                $"Drive {drive.DriveLetter} has queued or running transfers. Cancel or finish them before formatting.");
            return;
        }

        bool confirmed = await _dialogService.ShowConfirmationDialogAsync(
            "Format drive?",
            $"Formatting {drive.DriveLetter} ({drive.Brand}, {FormattingHelpers.FormatBytes(drive.TotalBytes)}) permanently erases everything on it. Windows will ask once more before it starts.",
            "Continue",
            "Cancel");

        if (confirmed)
        {
            _processService.OpenFormatDialog(drive.DriveLetter);
        }
    }

    /// <inheritdoc />
    public void Receive(EnqueueTransferRequestMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (IsDisposed || message.Items.Count == 0)
        {
            return;
        }

        List<GameEntry> entries = message.Items
            .Select(i => new GameEntry(
                i.Name,
                i.SourcePath,
                i.SizeBytes,
                null,
                DateTime.MinValue,
                i.HasFat32OversizedFiles))
            .ToList();

        if (!_enqueueChannel.Writer.TryWrite(new EnqueueWorkItem(entries, message.TargetDriveLetter, Completion: null)))
        {
            _logger.LogWarning("Skipped enqueue transfer request because the queue channel is closed.");
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Enqueue worker boundary observes and logs unexpected exceptions instead of dropping them or terminating the single-reader loop.")]
    private async Task RunEnqueueWorkerAsync()
    {
        try
        {
            await foreach (EnqueueWorkItem work in _enqueueChannel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (IsDisposed)
                {
                    _ = work.Completion?.TrySetCanceled();
                    continue;
                }

                try
                {
                    await ExecuteOnUiThreadAsync(() => ProcessEnqueueCoreAsync(work.Entries, work.TargetDriveLetter)).ConfigureAwait(false);
                    _ = work.Completion?.TrySetResult();
                }
                catch (Exception ex) when (!IsFatalException(ex))
                {
                    _logger.LogError(ex, "Unhandled failure while processing queued transfer enqueue request.");
                    _ = work.Completion?.TrySetException(ex);
                }
            }
        }
        catch (Exception ex) when (!IsFatalException(ex))
        {
            _logger.LogError(ex, "Transfer enqueue worker terminated unexpectedly.");
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Forwards dispatcher callback exceptions to the awaiting enqueue worker via TaskCompletionSource.")]
    private Task ExecuteOnUiThreadAsync(Func<Task> action)
    {
        if (_dispatcherService.HasThreadAccess)
        {
            return action();
        }

        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool queued = _dispatcherService.TryEnqueue(async () =>
        {
            try
            {
                await action().ConfigureAwait(false);
                _ = tcs.TrySetResult();
            }
            catch (Exception ex) when (!IsFatalException(ex))
            {
                _ = tcs.TrySetException(ex);
            }
        });

        if (!queued)
        {
            _ = tcs.TrySetException(new InvalidOperationException("The UI dispatcher is not available."));
        }

        return tcs.Task;
    }

    private static bool IsFatalException(Exception ex) =>
        ex is OutOfMemoryException or AccessViolationException or InvalidProgramException or BadImageFormatException;

    private RemovableDrive GetDriveForValidation(RemovableDrive drive)
    {
        long reservedBytes = _transferQueueService.GetReservedBytes(drive.DriveLetter);
        return reservedBytes > 0
            ? drive with { FreeBytes = Math.Max(0, drive.FreeBytes - reservedBytes) }
            : drive;
    }

    private async Task<List<TransferItem>> BuildItemsToQueueAsync(
        IReadOnlyList<GameEntry> entries,
        string destinationPath,
        CopyAction profileDefaultConflictAction = CopyAction.Default)
    {
        List<TransferItem> itemsToQueue = [];
        bool applyToAll = profileDefaultConflictAction != CopyAction.Default;
        CopyAction globalAction = profileDefaultConflictAction;

        foreach (GameEntry game in entries)
        {
            string destItemPath = _fileSystemService.FileExists(game.FolderPath)
                ? Path.Combine(destinationPath, Path.GetFileName(game.FolderPath))
                : Path.Combine(destinationPath, game.Name);

            bool destExists = _fileSystemService.DirectoryExists(destItemPath) || _fileSystemService.FileExists(destItemPath);

            if (destExists)
            {
                if (applyToAll)
                {
                    if (globalAction != CopyAction.Skip)
                    {
                        itemsToQueue.Add(new TransferItem(game, globalAction));
                    }
                }
                else
                {
                    (long srcSize, int srcCount) = await _folderStatsService.GetFolderStatsAsync(game.FolderPath);
                    (long destSize, int destCount) = await _folderStatsService.GetFolderStatsAsync(destItemPath);

                    (CopyAction action, bool applyAll) = await _conflictPromptService.PromptConflictAsync(
                        game.Name,
                        srcSize,
                        srcCount,
                        destSize,
                        destCount);

                    if (applyAll)
                    {
                        applyToAll = true;
                        globalAction = action;
                    }

                    if (action != CopyAction.Skip)
                    {
                        itemsToQueue.Add(new TransferItem(game, action));
                    }
                }
            }
            else
            {
                itemsToQueue.Add(new TransferItem(game, CopyAction.Default));
            }
        }

        return itemsToQueue;
    }

    private void OnAvailableDrivesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncBroadcastDrives();
        OnPropertyChanged(nameof(HasAvailableDrives));
        OnPropertyChanged(nameof(HasNoDrives));
        OnPropertyChanged(nameof(HasMultipleDrives));
    }

    private void SyncBroadcastDrives()
    {
        HashSet<string> previouslySelected = new(
            BroadcastDrives.Where(b => b.IsSelected).Select(b => b.Drive.DriveLetter),
            StringComparer.OrdinalIgnoreCase);

        foreach (SelectableBroadcastDrive existing in BroadcastDrives)
        {
            existing.PropertyChanged -= OnBroadcastDriveSelectionChanged;
        }

        BroadcastDrives.Clear();
        foreach (RemovableDrive drive in AvailableDrives)
        {
            bool selected = previouslySelected.Contains(drive.DriveLetter);
            SelectableBroadcastDrive item = new(drive, selected);
            item.PropertyChanged += OnBroadcastDriveSelectionChanged;
            BroadcastDrives.Add(item);
        }

        OnPropertyChanged(nameof(SelectedBroadcastCount));
        OnPropertyChanged(nameof(HasSelectedBroadcastDrives));
    }

    private void OnBroadcastDriveSelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SelectableBroadcastDrive.IsSelected))
        {
            OnPropertyChanged(nameof(SelectedBroadcastCount));
            OnPropertyChanged(nameof(HasSelectedBroadcastDrives));
        }
    }

    private void OnTransferQueueCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncQueueItemSubscriptions();
        OnPropertyChanged(nameof(HasQueueItems));
        OnPropertyChanged(nameof(IsQueueEmpty));
        OnPropertyChanged(nameof(QueueCount));
        IsTransferring = TransferQueue.Any(i => i.IsActive);
        UpdateActiveDriveSummaries();
    }

    private void SyncQueueItemSubscriptions()
    {
        HashSet<TransferQueueItem> current = [.. TransferQueue];

        for (int i = _observedQueueItems.Count - 1; i >= 0; i--)
        {
            TransferQueueItem existing = _observedQueueItems[i];
            if (!current.Contains(existing))
            {
                existing.PropertyChanged -= OnQueueItemPropertyChanged;
                _observedQueueItems.RemoveAt(i);
            }
        }

        foreach (TransferQueueItem item in TransferQueue)
        {
            if (!_observedQueueItems.Contains(item))
            {
                item.PropertyChanged += OnQueueItemPropertyChanged;
                _observedQueueItems.Add(item);
            }
        }
    }

    private void OnQueueItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TransferQueueItem.Status)
            or nameof(TransferQueueItem.ProgressPercentage)
            or nameof(TransferQueueItem.CurrentSpeedMBps))
        {
            UpdateActiveDriveSummaries();
        }
    }

    private void UpdateActiveDriveSummaries()
    {
        var activeGroups = TransferQueue
            .Where(i => i.IsActive)
            .GroupBy(i => i.TargetDrive.DriveLetter, StringComparer.OrdinalIgnoreCase)
            .ToList();

        HashSet<string> activeDriveKeys = new(activeGroups.Select(g => g.Key), StringComparer.OrdinalIgnoreCase);

        for (int i = ActiveDriveSummaries.Count - 1; i >= 0; i--)
        {
            if (!activeDriveKeys.Contains(ActiveDriveSummaries[i].DriveLetter))
            {
                ActiveDriveSummaries.RemoveAt(i);
            }
        }

        foreach (var group in activeGroups)
        {
            long totalBytes = group.Sum(i => Math.Max(1L, i.TotalBytes));
            double completedBytes = group.Sum(i =>
                Math.Max(1L, i.TotalBytes) * (Math.Clamp(i.ProgressPercentage, 0.0, 100.0) / 100.0));
            double overallPercent = totalBytes > 0 ? (completedBytes / totalBytes) * 100.0 : 0.0;
            double combinedSpeed = group.Where(i => i.IsInProgress).Sum(i => i.CurrentSpeedMBps);

            DriveTransferSummary? summary = ActiveDriveSummaries.FirstOrDefault(
                s => string.Equals(s.DriveLetter, group.Key, StringComparison.OrdinalIgnoreCase));
            if (summary is null)
            {
                summary = new DriveTransferSummary(group.Key);
                ActiveDriveSummaries.Add(summary);
            }

            summary.Update(group.Count(), overallPercent, combinedSpeed);
        }

        OnPropertyChanged(nameof(HasActiveDriveSummaries));
    }

    private void OnDrivesChanged(object? sender, EventArgs e)
    {
        if (IsDisposed)
        {
            return;
        }

        if (!_dispatcherService.HasThreadAccess)
        {
            _ = _dispatcherService.TryEnqueue(() =>
            {
                if (!IsDisposed)
                {
                    _ = RefreshDrivesAsync();
                }
            });
            return;
        }

        _ = RefreshDrivesAsync();
    }

    private void OnQueueItemCompleted(object? sender, TransferQueueItem completedItem)
    {
        if (IsDisposed)
        {
            return;
        }

        IsTransferring = TransferQueue.Any(i => i.IsActive);

        if (completedItem.Status == TransferQueueItemStatus.Completed)
        {
            StatusMessage = $"Completed: {completedItem.ItemsSummary} \u2192 {completedItem.TargetDrive.DriveLetter}";
            _ = RefreshDrivesAsync();
        }
        else
        {
            StatusMessage = $"Transfer failed: {completedItem.ItemsSummary} - {completedItem.StatusMessage}";
        }
    }

    private void OnQueueBatchCompleted(object? sender, (string Title, string Message, bool IsSuccess) args)
    {
        if (!IsDisposed)
        {
            BatchCompleted?.Invoke(this, args);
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
        _ = _enqueueChannel.Writer.TryComplete();
        _driveCoordinatorService.DrivesChanged -= OnDrivesChanged;
        _transferQueueService.ItemCompleted -= OnQueueItemCompleted;
        _transferQueueService.BatchCompleted -= OnQueueBatchCompleted;
        AvailableDrives.CollectionChanged -= OnAvailableDrivesCollectionChanged;
        TransferQueue.CollectionChanged -= OnTransferQueueCollectionChanged;
        foreach (TransferQueueItem item in _observedQueueItems)
        {
            item.PropertyChanged -= OnQueueItemPropertyChanged;
        }

        _observedQueueItems.Clear();
        _driveCoordinatorService.StopWatching();
    }
}

