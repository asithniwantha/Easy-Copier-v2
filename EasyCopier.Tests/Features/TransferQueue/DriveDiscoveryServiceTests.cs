using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.TransferQueue;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Messages;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EasyCopier.Tests.Features.TransferQueue;

public sealed class DriveDiscoveryServiceTests
{
    private sealed class DummyDisposable : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task GetRemovableDrivesAsync_ShortCircuitsNonEligibleDriveTypesAndSystemDriveBeforeWmi()
    {
        List<string> wmiQueriedLetters = [];
        DriveVolumeSnapshot[] drives =
        [
            new(@"C:\", DriveType.Fixed, true, "Windows", "NTFS", 500_000_000_000L, 200_000_000_000L),
            new(@"Z:\", DriveType.Network, true, "NAS", "NTFS", 1_000_000_000_000L, 500_000_000_000L),
            new(@"D:\", DriveType.CDRom, true, "DVD", "UDF", 4_700_000_000L, 0L),
            new(@"R:\", DriveType.Ram, true, "RamDisk", "NTFS", 1_000_000_000L, 500_000_000L),
            new(@"E:\", DriveType.Removable, true, "FLASH", "exFAT", 64_000_000_000L, 32_000_000_000L),
            new(@"F:\", DriveType.Fixed, true, "USB_SSD", "NTFS", 256_000_000_000L, 128_000_000_000L),
            new(@"G:\", DriveType.Removable, false, string.Empty, string.Empty, 0L, 0L)
        ];

        using var service = new DriveDiscoveryService(
            NullLogger<DriveDiscoveryService>.Instance,
            new StrongReferenceMessenger(),
            () => drives,
            letter =>
            {
                wmiQueriedLetters.Add(letter);
                return letter == "F:" ? ("Samsung T7", true) : ("SanDisk Ultra", false);
            },
            _ => new DummyDisposable(),
            TimeSpan.FromMilliseconds(30),
            TimeSpan.FromMilliseconds(30),
            @"C:\");

        IReadOnlyList<RemovableDrive> result = await service.GetRemovableDrivesAsync();

        Assert.Equal(["E:", "F:"], result.Select(d => d.DriveLetter));
        Assert.Equal("SanDisk Ultra", result[0].Brand);
        Assert.Equal("Samsung T7", result[1].Brand);
        Assert.DoesNotContain("C:", wmiQueriedLetters);
        Assert.DoesNotContain("Z:", wmiQueriedLetters);
        Assert.DoesNotContain("D:", wmiQueriedLetters);
        Assert.DoesNotContain("R:", wmiQueriedLetters);
        Assert.DoesNotContain("G:", wmiQueriedLetters);
        Assert.Equal(["E:", "F:"], wmiQueriedLetters);
    }

    [Fact]
    public async Task GetRemovableDrivesAsync_CachesWmiQueriesUntilDriveDisconnects()
    {
        int wmiCalls = 0;
        List<DriveVolumeSnapshot> currentDrives =
        [
            new(@"E:\", DriveType.Removable, true, "USB_A", "exFAT", 32_000_000_000L, 16_000_000_000L),
            new(@"H:\", DriveType.Fixed, true, "InternalData", "NTFS", 1_000_000_000_000L, 500_000_000_000L)
        ];

        StrongReferenceMessenger messenger = new();
        List<DriveConnectionChangedMessage> messages = [];
        messenger.Register<DriveDiscoveryServiceTests, DriveConnectionChangedMessage>(this, (_, msg) => messages.Add(msg));

        using var service = new DriveDiscoveryService(
            NullLogger<DriveDiscoveryService>.Instance,
            messenger,
            () => [.. currentDrives],
            letter =>
            {
                Interlocked.Increment(ref wmiCalls);
                return letter == "E:" ? ("ModelA", false) : ("InternalDisk", false);
            },
            _ => new DummyDisposable(),
            TimeSpan.FromMilliseconds(30),
            TimeSpan.FromMilliseconds(30),
            @"C:\");

        _ = await service.GetRemovableDrivesAsync();
        Assert.Equal(2, wmiCalls);

        // Second refresh with same drives must reuse cached WMI results (0 additional WMI calls).
        _ = await service.GetRemovableDrivesAsync();
        Assert.Equal(2, wmiCalls);

        // Disconnect E: and verify removal message + WMI cache eviction for E:.
        currentDrives.RemoveAt(0);
        _ = await service.GetRemovableDrivesAsync();
        Assert.Contains(messages, m => m.DriveLetter == "E:" && !m.IsConnected);

        // Reconnect a different drive on E: -> WMI must be queried again for E:, while H: stays cached.
        currentDrives.Add(new(@"E:\", DriveType.Removable, true, "USB_B", "FAT32", 16_000_000_000L, 8_000_000_000L));
        IReadOnlyList<RemovableDrive> updated = await service.GetRemovableDrivesAsync();
        Assert.Single(updated);
        Assert.Equal(3, wmiCalls);
    }

    [Fact]
    public async Task StartWatching_DebouncesRapidWmiEvents()
    {
        Action? capturedWmiCallback = null;
        using var service = new DriveDiscoveryService(
            NullLogger<DriveDiscoveryService>.Instance,
            new StrongReferenceMessenger(),
            () => [],
            _ => (null, false),
            callback =>
            {
                capturedWmiCallback = callback;
                return new DummyDisposable();
            },
            TimeSpan.FromMilliseconds(80),
            TimeSpan.FromMilliseconds(30),
            @"C:\");

        int eventCount = 0;
        TaskCompletionSource firstEventTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        service.DrivesChanged += (_, _) =>
        {
            _ = Interlocked.Increment(ref eventCount);
            firstEventTcs.TrySetResult();
        };

        service.StartWatching();
        Assert.NotNull(capturedWmiCallback);

        // Simulate 5 rapid WMI bursts within 10ms.
        for (int i = 0; i < 5; i++)
        {
            capturedWmiCallback!();
            await Task.Delay(10);
        }

        await firstEventTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(120);

        Assert.Equal(1, Volatile.Read(ref eventCount));
        service.StopWatching();
    }

    [Fact]
    public async Task StartWatching_WhenWmiWatcherFails_FallsBackToPollingAndRaisesDrivesChanged()
    {
        List<DriveVolumeSnapshot> currentDrives =
        [
            new(@"C:\", DriveType.Fixed, true, "OS", "NTFS", 500_000_000_000L, 200_000_000_000L)
        ];

        using var service = new DriveDiscoveryService(
            NullLogger<DriveDiscoveryService>.Instance,
            new StrongReferenceMessenger(),
            () => [.. currentDrives],
            _ => ("USB", false),
            _ => throw new InvalidOperationException("WMI quota exceeded"),
            TimeSpan.FromMilliseconds(20),
            TimeSpan.FromMilliseconds(35),
            @"C:\");

        TaskCompletionSource changedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        service.DrivesChanged += (_, _) => changedTcs.TrySetResult();

        service.StartWatching();

        // Simulate plugging in a removable drive after WMI failed.
        currentDrives.Add(new(@"E:\", DriveType.Removable, true, "NEW_USB", "exFAT", 64_000_000_000L, 64_000_000_000L));

        await changedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        service.StopWatching();
    }
}

