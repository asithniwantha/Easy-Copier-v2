using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Security;
using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Provides physical and logical drive detection, debounced real-time insertion/removal monitoring via WMI
/// with a polling fallback, WMI metadata caching, and thread-safe <see cref="DriveConnectionChangedMessage"/> publishing.
/// </summary>
public sealed class DriveDiscoveryService : IDriveDiscoveryService
{
    private const ushort UsbBusType = 7;
    private static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan DefaultPollingInterval = TimeSpan.FromSeconds(3);

    private readonly ILogger<DriveDiscoveryService> _logger;
    private readonly IMessenger _messenger;
    private readonly Func<IReadOnlyList<DriveVolumeSnapshot>> _driveEnumerator;
    private readonly Func<string, (string? Model, bool IsUsb)> _physicalDiskInfoProvider;
    private readonly Func<Action, IDisposable?> _wmiWatcherStarter;
    private readonly TimeSpan _debounceDelay;
    private readonly TimeSpan _pollingInterval;
    private readonly string _systemDriveRoot;

    private readonly object _watcherLock = new();
    private readonly object _knownDrivesLock = new();
    private readonly object _wmiCacheLock = new();
    private readonly ManualResetEventSlim _driveChangeCallbacksCompleted = new(initialState: true);
    private readonly Dictionary<string, WmiCacheEntry> _wmiCache = new(StringComparer.OrdinalIgnoreCase);

    private Dictionary<string, RemovableDrive> _knownDrives = new(StringComparer.OrdinalIgnoreCase);
    private IDisposable? _wmiWatcherHandle;
    private Timer? _debounceTimer;
    private Timer? _pollingTimer;
    private string _lastPolledSignature = string.Empty;
    private int _isPolling;
    private int _activeDriveChangeCallbacks;
    private int _isWatching;
    private int _isDisposed;

    private readonly record struct WmiCacheEntry(string? Model, bool IsUsb, long TotalSize, string VolumeLabel);

    /// <inheritdoc />
    public event EventHandler? DrivesChanged;

    /// <summary>
    /// Initializes a new instance of the <see cref="DriveDiscoveryService"/> class.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public DriveDiscoveryService(ILogger<DriveDiscoveryService> logger, IMessenger messenger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(messenger);

        _logger = logger;
        _messenger = messenger;
        _driveEnumerator = EnumerateSystemDrives;
        _physicalDiskInfoProvider = GetPhysicalDiskInfo;
        _wmiWatcherStarter = StartDefaultWmiWatcher;
        _debounceDelay = DefaultDebounceDelay;
        _pollingInterval = DefaultPollingInterval;
        _systemDriveRoot = NormalizeDriveRoot(Path.GetPathRoot(Environment.SystemDirectory));
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DriveDiscoveryService"/> class with injectable dependencies (for tests).
    /// </summary>
    public DriveDiscoveryService(
        ILogger<DriveDiscoveryService> logger,
        IMessenger messenger,
        Func<IReadOnlyList<DriveVolumeSnapshot>> driveEnumerator,
        Func<string, (string? Model, bool IsUsb)> physicalDiskInfoProvider,
        Func<Action, IDisposable?> wmiWatcherStarter,
        TimeSpan? debounceDelay = null,
        TimeSpan? pollingInterval = null,
        string? systemDriveRoot = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(messenger);
        ArgumentNullException.ThrowIfNull(driveEnumerator);
        ArgumentNullException.ThrowIfNull(physicalDiskInfoProvider);
        ArgumentNullException.ThrowIfNull(wmiWatcherStarter);

        _logger = logger;
        _messenger = messenger;
        _driveEnumerator = driveEnumerator;
        _physicalDiskInfoProvider = physicalDiskInfoProvider;
        _wmiWatcherStarter = wmiWatcherStarter;
        _debounceDelay = debounceDelay ?? DefaultDebounceDelay;
        _pollingInterval = pollingInterval ?? DefaultPollingInterval;
        _systemDriveRoot = NormalizeDriveRoot(systemDriveRoot ?? Path.GetPathRoot(Environment.SystemDirectory));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RemovableDrive>> GetRemovableDrivesAsync()
    {
        IReadOnlyList<RemovableDrive> drives = await Task.Run(() =>
        {
            List<RemovableDrive> removableDrives = [];

            try
            {
                IReadOnlyList<DriveVolumeSnapshot> allDrives = _driveEnumerator();
                HashSet<string> activeDriveLetters = new(StringComparer.OrdinalIgnoreCase);

                foreach (DriveVolumeSnapshot drive in allDrives)
                {
                    try
                    {
                        if (!drive.IsReady)
                        {
                            continue;
                        }

                        // Short-circuit Network, CDRom, Ram, Unknown, and the OS system volume before querying WMI.
                        if (drive.DriveType is not (DriveType.Removable or DriveType.Fixed))
                        {
                            continue;
                        }

                        string driveLetterWithColon = drive.Name.TrimEnd('\\');
                        _ = activeDriveLetters.Add(driveLetterWithColon);

                        if (drive.DriveType == DriveType.Fixed
                            && !string.IsNullOrEmpty(_systemDriveRoot)
                            && string.Equals(NormalizeDriveRoot(drive.Name), _systemDriveRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        (string? model, bool isUsb) = GetCachedOrQueryPhysicalDiskInfo(
                            driveLetterWithColon,
                            drive.TotalSize,
                            drive.VolumeLabel);

                        bool isEligible = drive.DriveType == DriveType.Removable
                            || (drive.DriveType == DriveType.Fixed && isUsb);

                        if (!isEligible)
                        {
                            continue;
                        }

                        long usedBytes = drive.TotalSize - drive.AvailableFreeSpace;
                        double usedPercentage = drive.TotalSize > 0
                            ? (double)usedBytes / drive.TotalSize * 100
                            : 0;

                        string brand = model ?? "Unknown";

                        RemovableDrive removableDrive = new(
                            driveLetterWithColon,
                            string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "Removable Drive" : drive.VolumeLabel,
                            drive.DriveFormat,
                            drive.TotalSize,
                            drive.AvailableFreeSpace,
                            usedPercentage,
                            brand);

                        removableDrives.Add(removableDrive);

                        _logger.LogDebug(
                            "Found removable drive: {Letter} ({Label}), {Format}, {Brand}, {Free} free of {Total}",
                            drive.Name, drive.VolumeLabel, drive.DriveFormat, brand,
                            drive.AvailableFreeSpace, drive.TotalSize);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ManagementException or COMException or InvalidOperationException)
                    {
                        _logger.LogWarning(ex, "Error reading drive: {Name}", drive.Name);
                    }
                }

                EvictDisconnectedWmiCacheEntries(activeDriveLetters);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or ManagementException or COMException)
            {
                _logger.LogError(ex, "Error enumerating drives");
            }

            return (IReadOnlyList<RemovableDrive>)removableDrives;
        }).ConfigureAwait(false);

        PublishConnectionChanges(drives);
        return drives;
    }

    private (string? Model, bool IsUsb) GetCachedOrQueryPhysicalDiskInfo(
        string driveLetterWithColon,
        long totalSize,
        string volumeLabel)
    {
        lock (_wmiCacheLock)
        {
            if (_wmiCache.TryGetValue(driveLetterWithColon, out WmiCacheEntry cached)
                && cached.TotalSize == totalSize
                && string.Equals(cached.VolumeLabel, volumeLabel, StringComparison.Ordinal))
            {
                return (cached.Model, cached.IsUsb);
            }
        }

        (string? model, bool isUsb) = _physicalDiskInfoProvider(driveLetterWithColon);

        lock (_wmiCacheLock)
        {
            _wmiCache[driveLetterWithColon] = new WmiCacheEntry(model, isUsb, totalSize, volumeLabel);
        }

        return (model, isUsb);
    }

    private void EvictDisconnectedWmiCacheEntries(HashSet<string> activeDriveLetters)
    {
        lock (_wmiCacheLock)
        {
            if (_wmiCache.Count == 0)
            {
                return;
            }

            List<string> staleKeys = [];
            foreach (string key in _wmiCache.Keys)
            {
                if (!activeDriveLetters.Contains(key))
                {
                    staleKeys.Add(key);
                }
            }

            foreach (string staleKey in staleKeys)
            {
                _ = _wmiCache.Remove(staleKey);
            }
        }
    }

    private void PublishConnectionChanges(IReadOnlyList<RemovableDrive> currentDrives)
    {
        Dictionary<string, RemovableDrive> currentMap = currentDrives.ToDictionary(d => d.DriveLetter, StringComparer.OrdinalIgnoreCase);
        List<DriveConnectionChangedMessage> pendingMessages = [];

        lock (_knownDrivesLock)
        {
            foreach ((string letter, RemovableDrive previous) in _knownDrives)
            {
                if (!currentMap.ContainsKey(letter))
                {
                    pendingMessages.Add(new DriveConnectionChangedMessage(letter, false, 0, previous.TotalBytes));
                }
            }

            foreach (RemovableDrive drive in currentDrives)
            {
                if (!_knownDrives.TryGetValue(drive.DriveLetter, out RemovableDrive? previous)
                    || previous.FreeBytes != drive.FreeBytes
                    || previous.TotalBytes != drive.TotalBytes)
                {
                    pendingMessages.Add(new DriveConnectionChangedMessage(drive.DriveLetter, true, drive.FreeBytes, drive.TotalBytes));
                }
            }

            _knownDrives = currentMap;
        }

        foreach (DriveConnectionChangedMessage message in pendingMessages)
        {
            _ = _messenger.Send(message);
        }
    }

    private List<DriveVolumeSnapshot> EnumerateSystemDrives()
    {
        DriveInfo[] allDrives = DriveInfo.GetDrives();
        List<DriveVolumeSnapshot> snapshots = new(allDrives.Length);

        foreach (DriveInfo drive in allDrives)
        {
            try
            {
                // Skip non-eligible or unready drives before reading VolumeLabel/DriveFormat/TotalSize.
                if (drive.DriveType is not (DriveType.Removable or DriveType.Fixed))
                {
                    continue;
                }

                if (!drive.IsReady)
                {
                    continue;
                }

                snapshots.Add(new DriveVolumeSnapshot(
                    drive.Name,
                    drive.DriveType,
                    IsReady: true,
                    drive.VolumeLabel,
                    drive.DriveFormat,
                    drive.TotalSize,
                    drive.AvailableFreeSpace));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException)
            {
                _logger.LogDebug(ex, "Skipping unreadable drive {Name} during enumeration", drive.Name);
            }
        }

        return snapshots;
    }

    private (string? Model, bool IsUsb) GetPhysicalDiskInfo(string driveLetterWithColon)
    {
        if (!OperatingSystem.IsWindows())
        {
            return (null, false);
        }

        try
        {
            string escapedLetter = driveLetterWithColon.Replace("\\", "\\\\", StringComparison.Ordinal);

            using ManagementObjectSearcher partitionSearcher = new(
                $"ASSOCIATORS OF {{Win32_LogicalDisk.DeviceID='{escapedLetter}'}} WHERE AssocClass = Win32_LogicalDiskToPartition");

            using ManagementObjectCollection partitions = partitionSearcher.Get();
            foreach (ManagementBaseObject partitionObj in partitions)
            {
                using (partitionObj)
                {
                    if (partitionObj is not ManagementObject partition)
                    {
                        continue;
                    }

                    string? partitionDeviceId = partition["DeviceID"]?.ToString();
                    if (string.IsNullOrEmpty(partitionDeviceId))
                    {
                        continue;
                    }

                    string escapedPartitionId = partitionDeviceId.Replace("\\", "\\\\", StringComparison.Ordinal);

                    using ManagementObjectSearcher diskSearcher = new(
                        $"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{escapedPartitionId}'}} WHERE AssocClass = Win32_DiskDriveToDiskPartition");

                    using ManagementObjectCollection disks = diskSearcher.Get();
                    foreach (ManagementBaseObject diskObj in disks)
                    {
                        using (diskObj)
                        {
                            if (diskObj is not ManagementObject disk)
                            {
                                continue;
                            }

                            string? model = disk["Model"]?.ToString();
                            string? interfaceType = disk["InterfaceType"]?.ToString();
                            bool isUsb = string.Equals(interfaceType, "USB", StringComparison.OrdinalIgnoreCase);

                            if (!isUsb && disk["Index"] is not null)
                            {
                                isUsb = IsUsbBusType(disk["Index"].ToString());
                            }

                            return (string.IsNullOrWhiteSpace(model) ? null : model.Trim(), isUsb);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException or PlatformNotSupportedException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Error querying physical disk info for {Letter}", driveLetterWithColon);
        }

        return (null, false);
    }

    private bool IsUsbBusType(string? diskIndex)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(diskIndex))
        {
            return false;
        }

        try
        {
            ManagementScope scope = new(@"root\Microsoft\Windows\Storage");
            scope.Connect();

            using ManagementObjectSearcher searcher = new(
                scope,
                new ObjectQuery($"SELECT BusType FROM MSFT_PhysicalDisk WHERE DeviceId = '{diskIndex}'"));

            using ManagementObjectCollection physicalDisks = searcher.Get();
            foreach (ManagementBaseObject physicalDiskObj in physicalDisks)
            {
                using (physicalDiskObj)
                {
                    if (physicalDiskObj is ManagementObject physicalDisk)
                    {
                        ushort busType = Convert.ToUInt16(physicalDisk["BusType"], CultureInfo.InvariantCulture);
                        return busType == UsbBusType;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException or PlatformNotSupportedException or FormatException or InvalidCastException or OverflowException)
        {
            _logger.LogWarning(ex, "Error querying MSFT_PhysicalDisk BusType for disk index {Index}", diskIndex);
        }

        return false;
    }

    /// <inheritdoc />
    public void StartWatching()
    {
        lock (_watcherLock)
        {
            if (_isWatching != 0 || _isDisposed != 0)
            {
                return;
            }

            try
            {
                _wmiWatcherHandle = _wmiWatcherStarter(OnRawDriveChangeNotification);
                _isWatching = 1;
                _logger.LogInformation("Drive watcher started");
            }
            catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException or PlatformNotSupportedException or InvalidOperationException)
            {
                _logger.LogWarning(ex, "WMI drive watcher failed to start; falling back to periodic polling.");
                _lastPolledSignature = ComputeDriveTopologySignature();
                _pollingTimer = new Timer(OnPollingTimerTick, null, _pollingInterval, _pollingInterval);
                _isWatching = 1;
            }
        }
    }

    private WmiWatcherSubscription StartDefaultWmiWatcher(Action onChanged)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WMI drive watcher is only supported on Windows.");
        }

        WqlEventQuery query = new("SELECT * FROM Win32_VolumeChangeEvent WHERE EventType = 2 OR EventType = 3");
        ManagementEventWatcher watcher = new(query);
        void Handler(object sender, EventArrivedEventArgs e) => onChanged();
        watcher.EventArrived += Handler;
        try
        {
            watcher.Start();
            return new WmiWatcherSubscription(watcher, Handler, _logger);
        }
        catch
        {
            watcher.EventArrived -= Handler;
            watcher.Dispose();
            throw;
        }
    }

    private sealed class WmiWatcherSubscription(
        ManagementEventWatcher watcher,
        EventArrivedEventHandler handler,
        ILogger<DriveDiscoveryService> logger) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    watcher.EventArrived -= handler;
                    watcher.Stop();
                }
            }
            catch (Exception ex) when (ex is ManagementException or COMException or InvalidOperationException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                logger.LogError(ex, "Error stopping drive watcher");
            }
            finally
            {
                watcher.Dispose();
            }
        }
    }

    /// <inheritdoc />
    public void StopWatching()
    {
        IDisposable? watcherToDispose;
        Timer? pollingTimerToDispose;
        Timer? debounceTimerToDispose;

        lock (_watcherLock)
        {
            if (_isWatching == 0)
            {
                return;
            }

            _isWatching = 0;
            watcherToDispose = _wmiWatcherHandle;
            _wmiWatcherHandle = null;

            pollingTimerToDispose = _pollingTimer;
            _pollingTimer = null;

            debounceTimerToDispose = _debounceTimer;
            _debounceTimer = null;
        }

        try
        {
            pollingTimerToDispose?.Dispose();
            debounceTimerToDispose?.Dispose();
            watcherToDispose?.Dispose();
        }
        finally
        {
            WaitForPendingDriveNotifications();
            _logger.LogInformation("Drive watcher stopped");
        }
    }

    private void OnRawDriveChangeNotification()
    {
        if (Volatile.Read(ref _isWatching) == 0 || Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        _logger.LogDebug("Drive change detected");
        ScheduleDebouncedDrivesChanged();
    }

    private void ScheduleDebouncedDrivesChanged()
    {
        lock (_watcherLock)
        {
            if (_isWatching == 0 || _isDisposed != 0)
            {
                return;
            }

            _debounceTimer ??= new Timer(OnDebounceTimerElapsed, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _ = _debounceTimer.Change(_debounceDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnDebounceTimerElapsed(object? _)
    {
        if (Volatile.Read(ref _isWatching) == 0 || Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        if (Interlocked.Increment(ref _activeDriveChangeCallbacks) == 1)
        {
            _driveChangeCallbacksCompleted.Reset();
        }

        try
        {
            if (Volatile.Read(ref _isWatching) == 0 || Volatile.Read(ref _isDisposed) != 0)
            {
                return;
            }

            DrivesChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            if (Interlocked.Decrement(ref _activeDriveChangeCallbacks) == 0)
            {
                _driveChangeCallbacksCompleted.Set();
            }
        }
    }

    private void OnPollingTimerTick(object? _)
    {
        if (Volatile.Read(ref _isWatching) == 0 || Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _isPolling, 1, 0) != 0)
        {
            return;
        }

        try
        {
            string signature = ComputeDriveTopologySignature();
            if (!string.Equals(signature, _lastPolledSignature, StringComparison.Ordinal))
            {
                _lastPolledSignature = signature;
                _logger.LogDebug("Drive topology change detected via polling fallback");
                ScheduleDebouncedDrivesChanged();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Polling drive check encountered an error");
        }
        finally
        {
            _ = Interlocked.Exchange(ref _isPolling, 0);
        }
    }

    private string ComputeDriveTopologySignature()
    {
        IReadOnlyList<DriveVolumeSnapshot> snapshots = _driveEnumerator();
        List<string> parts = [];

        foreach (DriveVolumeSnapshot drive in snapshots)
        {
            if (!drive.IsReady || drive.DriveType is not (DriveType.Removable or DriveType.Fixed))
            {
                continue;
            }

            if (drive.DriveType == DriveType.Fixed
                && !string.IsNullOrEmpty(_systemDriveRoot)
                && string.Equals(NormalizeDriveRoot(drive.Name), _systemDriveRoot, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            parts.Add($"{drive.Name}|{drive.DriveType}|{drive.TotalSize}|{drive.VolumeLabel}");
        }

        parts.Sort(StringComparer.OrdinalIgnoreCase);
        return string.Join(";", parts);
    }

    private static string NormalizeDriveRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return string.Empty;
        }

        string trimmed = root.Trim().TrimEnd('\\');
        return trimmed + "\\";
    }

    private void WaitForPendingDriveNotifications()
    {
        if (!_driveChangeCallbacksCompleted.Wait(TimeSpan.FromSeconds(2)))
        {
            _logger.LogWarning("Timed out waiting for pending drive watcher callbacks to finish.");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        StopWatching();
        _driveChangeCallbacksCompleted.Dispose();
    }
}
