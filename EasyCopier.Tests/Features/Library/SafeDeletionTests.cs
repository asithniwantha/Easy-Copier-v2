using EasyCopier.Features.Library.Duplicates;
using EasyCopier.Features.Library.Models;
using EasyCopier.Features.Library.Scanning;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Platform;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace EasyCopier.Tests.Features.Library;

public sealed class SafeDeletionTests
{
    private static IDispatcherService CreateSyncDispatcher()
    {
        Mock<IDispatcherService> mock = new();
        mock.Setup(d => d.HasThreadAccess).Returns(true);
        mock.Setup(d => d.TryEnqueue(It.IsAny<Action>())).Returns((Action a) =>
        {
            a();
            return true;
        });
        mock.Setup(d => d.TryEnqueue(It.IsAny<Func<Task>>())).Returns((Func<Task> f) =>
        {
            _ = f();
            return true;
        });
        return mock.Object;
    }

    [Fact]
    public void GetPathsWithoutRecycleBin_DetectsRemovableNetworkAndUncPaths()
    {
        string[] candidates =
        [
            @"C:\Games\FixedGame",
            @"\\?\C:\Games\ExtendedFixedGame",
            @"E:\Games\UsbStickGame",
            @"\\?\E:\Games\ExtendedUsbGame",
            @"Z:\Games\MappedShareGame",
            @"\\nas\media\Games\UncGame",
            @"\\?\UNC\nas\media\Games\ExtendedUncGame"
        ];

        static DriveType FakeDriveType(string root) => root.ToUpperInvariant() switch
        {
            @"C:\" => DriveType.Fixed,
            @"E:\" => DriveType.Removable,
            @"Z:\" => DriveType.Network,
            _ => DriveType.Unknown
        };

        IReadOnlyList<string> permanent = SafeDeletionPathClassifier.GetPathsWithoutRecycleBin(candidates, FakeDriveType);

        Assert.Equal(
            [
                @"E:\Games\UsbStickGame",
                @"\\?\E:\Games\ExtendedUsbGame",
                @"Z:\Games\MappedShareGame",
                @"\\nas\media\Games\UncGame",
                @"\\?\UNC\nas\media\Games\ExtendedUncGame"
            ],
            permanent);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(@"relative\folder", false)]
    [InlineData(@"\\server\share\game", false)]
    [InlineData("//server/share/game", false)]
    [InlineData(@"\\?\UNC\server\share\game", false)]
    public void SupportsRecycleBin_HandlesEdgeAndNetworkPaths(string? path, bool expected)
    {
        bool actual = SafeDeletionPathClassifier.SupportsRecycleBin(path!, _ => DriveType.Fixed);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task DeleteSelected_WarnsWhenAllTargetsBypassRecycleBin()
    {
        DuplicateGroup group = new("UsbGame",
        [
            new DuplicateItemEntry("UsbGame", @"E:\Games\UsbGame", LibraryCategory.Game, 2048, new DateTime(2024, 1, 1)),
            new DuplicateItemEntry("UsbGame", @"C:\Games\UsbGame", LibraryCategory.Game, 2048, new DateTime(2025, 1, 1))
        ]);

        Mock<ILibraryScannerService> scannerMock = new();
        scannerMock.Setup(s => s.GetDuplicateGroupsAsync(It.IsAny<AppSettings>(), It.IsAny<IProgress<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([group]);

        Mock<ISafeDeletionService> deletionMock = new();
        deletionMock.Setup(d => d.GetPathsWithoutRecycleBin(It.IsAny<IEnumerable<string>>()))
            .Returns([@"E:\Games\UsbGame"]);
        deletionMock.Setup(d => d.BatchDeleteToRecycleBinAsync(
                It.IsAny<IReadOnlyList<(string Path, long Bytes)>>(),
                It.IsAny<IProgress<double>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SafeDeletionResult(1, 0, 2048, []));

        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsSync()).Returns(new AppSettings());

        string? capturedTitle = null;
        string? capturedMessage = null;
        string? capturedPrimaryButton = null;

        Mock<IDialogService> dialogMock = new();
        dialogMock.Setup(d => d.ShowConfirmationDialogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string, string, string>((title, msg, primary, _) =>
            {
                capturedTitle = title;
                capturedMessage = msg;
                capturedPrimaryButton = primary;
            })
            .ReturnsAsync(true);

        using DuplicateManagerViewModel vm = new(
            scannerMock.Object,
            deletionMock.Object,
            settingsMock.Object,
            dialogMock.Object,
            CreateSyncDispatcher(),
            NullLogger<DuplicateManagerViewModel>.Instance);

        await vm.ScanDuplicatesAsync();
        vm.SelectOlderCopies();
        await vm.DeleteSelectedAsync();

        Assert.NotNull(capturedTitle);
        Assert.NotNull(capturedMessage);
        Assert.Contains("Permanent", capturedTitle, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("removable or network drive", capturedMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("permanently deleted", capturedMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("restore them from the Recycle Bin", capturedMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Delete Permanently", capturedPrimaryButton);
    }

    [Fact]
    public async Task DeleteSelected_WarnsWhenMixedFixedAndRemovableTargets()
    {
        DuplicateGroup group = new("MixedGame",
        [
            new DuplicateItemEntry("MixedGame", @"E:\Games\MixedGame", LibraryCategory.Game, 1024, new DateTime(2024, 1, 1)),
            new DuplicateItemEntry("MixedGame", @"D:\Games\MixedGame", LibraryCategory.Game, 1024, new DateTime(2024, 6, 1)),
            new DuplicateItemEntry("MixedGame", @"C:\Games\MixedGame", LibraryCategory.Game, 1024, new DateTime(2025, 1, 1))
        ]);

        Mock<ILibraryScannerService> scannerMock = new();
        scannerMock.Setup(s => s.GetDuplicateGroupsAsync(It.IsAny<AppSettings>(), It.IsAny<IProgress<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([group]);

        Mock<ISafeDeletionService> deletionMock = new();
        deletionMock.Setup(d => d.GetPathsWithoutRecycleBin(It.IsAny<IEnumerable<string>>()))
            .Returns([@"E:\Games\MixedGame"]);
        deletionMock.Setup(d => d.BatchDeleteToRecycleBinAsync(
                It.IsAny<IReadOnlyList<(string Path, long Bytes)>>(),
                It.IsAny<IProgress<double>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SafeDeletionResult(2, 0, 2048, []));

        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsSync()).Returns(new AppSettings());

        string? capturedMessage = null;
        Mock<IDialogService> dialogMock = new();
        dialogMock.Setup(d => d.ShowConfirmationDialogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string, string, string>((_, msg, _, _) => capturedMessage = msg)
            .ReturnsAsync(true);

        using DuplicateManagerViewModel vm = new(
            scannerMock.Object,
            deletionMock.Object,
            settingsMock.Object,
            dialogMock.Object,
            CreateSyncDispatcher(),
            NullLogger<DuplicateManagerViewModel>.Instance);

        await vm.ScanDuplicatesAsync();
        vm.SelectOlderCopies();
        await vm.DeleteSelectedAsync();

        Assert.NotNull(capturedMessage);
        Assert.Contains("1 item(s) are on a removable or network drive", capturedMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("permanently deleted", capturedMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("remaining 1 item(s) will be moved to the Windows Recycle Bin", capturedMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DuplicateManagerViewModel_ComputesGroupSummaryAndPreviewMetrics()
    {
        DuplicateGroup group = new("SampleGame",
        [
            new DuplicateItemEntry("SampleGame", @"E:\Games\SampleGame", LibraryCategory.Game, 2048, new DateTime(2024, 1, 1)),
            new DuplicateItemEntry("SampleGame", @"C:\Games\SampleGame", LibraryCategory.Game, 2048, new DateTime(2025, 1, 1))
        ]);

        Mock<ILibraryScannerService> scannerMock = new();
        scannerMock.Setup(s => s.GetDuplicateGroupsAsync(It.IsAny<AppSettings>(), It.IsAny<IProgress<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([group]);

        Mock<ISafeDeletionService> deletionMock = new();
        deletionMock.Setup(d => d.GetPathsWithoutRecycleBin(It.IsAny<IEnumerable<string>>()))
            .Returns([@"E:\Games\SampleGame"]);

        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsSync()).Returns(new AppSettings());

        using DuplicateManagerViewModel vm = new(
            scannerMock.Object,
            deletionMock.Object,
            settingsMock.Object,
            Mock.Of<IDialogService>(),
            CreateSyncDispatcher(),
            NullLogger<DuplicateManagerViewModel>.Instance);

        await vm.ScanDuplicatesAsync();
        DuplicateGroupViewModel groupVm = Assert.Single(vm.DuplicateGroups);
        Assert.Equal("Keeping all 2 copies", groupVm.GroupSelectionSummary);

        vm.SelectOlderCopies();
        Assert.Equal("Keep 1 \u2022 Delete 1 (2 KB)", groupVm.GroupSelectionSummary);
        Assert.Equal("Permanent delete", groupVm.Entries[0].DispositionLabel);
        Assert.Equal("Keep", groupVm.Entries[1].DispositionLabel);
        Assert.True(vm.HasPermanentDeletions);
        Assert.Equal("Delete 1 Permanently", vm.PrimaryDeleteButtonText);
        Assert.Contains("Will remove 1 item(s) across 1 group(s), keep 1 copy/copies, and recover 2 KB.", vm.DeletionPreviewSummary, StringComparison.Ordinal);
        Assert.Contains("without a Windows Recycle Bin", vm.PermanentDeletionWarningText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeleteSelected_PartialFailure_RemovesOnlySucceededPathsAndExposesErrors()
    {
        DuplicateGroup group = new("PartialGame",
        [
            new DuplicateItemEntry("PartialGame", @"C:\Games\PartialGame_Old1", LibraryCategory.Game, 1024, new DateTime(2023, 1, 1)),
            new DuplicateItemEntry("PartialGame", @"C:\Games\PartialGame_Old2", LibraryCategory.Game, 2048, new DateTime(2024, 1, 1)),
            new DuplicateItemEntry("PartialGame", @"C:\Games\PartialGame_New", LibraryCategory.Game, 2048, new DateTime(2025, 1, 1))
        ]);

        Mock<ILibraryScannerService> scannerMock = new();
        scannerMock.Setup(s => s.GetDuplicateGroupsAsync(It.IsAny<AppSettings>(), It.IsAny<IProgress<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([group]);

        Mock<ISafeDeletionService> deletionMock = new();
        deletionMock.Setup(d => d.GetPathsWithoutRecycleBin(It.IsAny<IEnumerable<string>>()))
            .Returns([]);
        deletionMock.Setup(d => d.BatchDeleteToRecycleBinAsync(
                It.IsAny<IReadOnlyList<(string Path, long Bytes)>>(),
                It.IsAny<IProgress<double>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SafeDeletionResult(
                SucceededCount: 1,
                FailedCount: 1,
                RecoveredBytes: 1024,
                Errors: [@"Error recycling 'C:\Games\PartialGame_Old2': File in use"],
                SucceededPaths: [@"C:\Games\PartialGame_Old1"]));

        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsSync()).Returns(new AppSettings());

        Mock<IDialogService> dialogMock = new();
        dialogMock.Setup(d => d.ShowConfirmationDialogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(true);

        using DuplicateManagerViewModel vm = new(
            scannerMock.Object,
            deletionMock.Object,
            settingsMock.Object,
            dialogMock.Object,
            CreateSyncDispatcher(),
            NullLogger<DuplicateManagerViewModel>.Instance);

        await vm.ScanDuplicatesAsync();
        vm.SelectOlderCopies();
        await vm.DeleteSelectedAsync();

        DuplicateGroupViewModel remainingGroup = Assert.Single(vm.DuplicateGroups);
        Assert.Equal(2, remainingGroup.Entries.Count);
        Assert.DoesNotContain(remainingGroup.Entries, e => e.FolderPath == @"C:\Games\PartialGame_Old1");
        Assert.Contains(remainingGroup.Entries, e => e.FolderPath == @"C:\Games\PartialGame_Old2");
        Assert.Contains(remainingGroup.Entries, e => e.FolderPath == @"C:\Games\PartialGame_New");
        Assert.True(vm.HasDeletionErrors);
        Assert.Contains("File in use", vm.DeletionErrorMessage, StringComparison.Ordinal);
        Assert.Contains("1 item(s) could not be deleted", vm.StatusMessage, StringComparison.Ordinal);

        vm.DismissDeletionErrors();
        Assert.False(vm.HasDeletionErrors);
    }

    [Fact]
    public async Task ScanAndDelete_OffUiThread_MarshalsAllPropertyChangesViaDispatcher()
    {
        bool onDispatcherThread = false;
        int directOffThreadPropertyChangedCount = 0;

        Mock<IDispatcherService> dispatcherMock = new();
        dispatcherMock.Setup(d => d.HasThreadAccess).Returns(() => onDispatcherThread);
        dispatcherMock.Setup(d => d.TryEnqueue(It.IsAny<Action>())).Returns((Action action) =>
        {
            bool previous = onDispatcherThread;
            onDispatcherThread = true;
            try
            {
                action();
            }
            finally
            {
                onDispatcherThread = previous;
            }

            return true;
        });

        Mock<ILibraryScannerService> scannerMock = new();
        scannerMock.SetupSequence(s => s.GetDuplicateGroupsAsync(It.IsAny<AppSettings>(), It.IsAny<IProgress<string>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("disk offline"))
            .ThrowsAsync(new OperationCanceledException())
            .ReturnsAsync(
            [
                new DuplicateGroup("MarshalledGame",
                [
                    new DuplicateItemEntry("MarshalledGame", @"C:\Games\Marshalled_Old", LibraryCategory.Game, 1024, new DateTime(2024, 1, 1)),
                    new DuplicateItemEntry("MarshalledGame", @"C:\Games\Marshalled_New", LibraryCategory.Game, 1024, new DateTime(2025, 1, 1))
                ])
            ]);

        Mock<ISafeDeletionService> deletionMock = new();
        deletionMock.Setup(d => d.GetPathsWithoutRecycleBin(It.IsAny<IEnumerable<string>>())).Returns([]);
        deletionMock.Setup(d => d.BatchDeleteToRecycleBinAsync(
                It.IsAny<IReadOnlyList<(string Path, long Bytes)>>(),
                It.IsAny<IProgress<double>?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UnauthorizedAccessException("access denied"));

        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsSync()).Returns(new AppSettings());

        Mock<IDialogService> dialogMock = new();
        dialogMock.Setup(d => d.ShowConfirmationDialogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns(async () =>
            {
                await Task.Yield(); // Simulate continuation resuming off the UI thread.
                return true;
            });

        using DuplicateManagerViewModel vm = new(
            scannerMock.Object,
            deletionMock.Object,
            settingsMock.Object,
            dialogMock.Object,
            dispatcherMock.Object,
            NullLogger<DuplicateManagerViewModel>.Instance);

        vm.PropertyChanged += (_, _) =>
        {
            if (!onDispatcherThread)
            {
                Interlocked.Increment(ref directOffThreadPropertyChangedCount);
            }
        };

        await vm.ScanDuplicatesAsync(); // error path
        await vm.ScanDuplicatesAsync(); // cancel path
        await vm.ScanDuplicatesAsync(); // success path

        onDispatcherThread = true;
        vm.SelectOlderCopies();
        onDispatcherThread = false;

        await vm.DeleteSelectedAsync(); // confirmation + error path

        Assert.Equal(0, directOffThreadPropertyChangedCount);
        Assert.True(vm.HasDeletionErrors);
        Assert.Contains("access denied", vm.DeletionErrorMessage, StringComparison.Ordinal);
        dispatcherMock.Verify(d => d.TryEnqueue(It.IsAny<Action>()), Times.AtLeast(4));
    }

    [Fact]
    public async Task Dispose_CancelsActiveDuplicateScanToken()
    {
        TaskCompletionSource scanStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool tokenWasCancelled = false;

        Mock<ILibraryScannerService> scannerMock = new();
        scannerMock.Setup(s => s.GetDuplicateGroupsAsync(It.IsAny<AppSettings>(), It.IsAny<IProgress<string>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (AppSettings _, IProgress<string>? _, CancellationToken ct) =>
            {
                scanStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    tokenWasCancelled = true;
                    throw;
                }

                return [];
            });

        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsSync()).Returns(new AppSettings());

        DuplicateManagerViewModel vm = new(
            scannerMock.Object,
            Mock.Of<ISafeDeletionService>(),
            settingsMock.Object,
            Mock.Of<IDialogService>(),
            CreateSyncDispatcher(),
            NullLogger<DuplicateManagerViewModel>.Instance);

        Task scanTask = vm.ScanDuplicatesAsync();
        await scanStarted.Task;
        vm.Dispose();
        await scanTask;

        Assert.True(tokenWasCancelled);
    }

    [Fact]
    public void RecycleOperationFlags_IncludesRecycleOnDelete()
    {
        Assert.True(SafeDeletionService.RecycleOperationFlags.HasFlag(EasyCopier.Shared.Interop.FILEOP_FLAGS.FOFX_RECYCLEONDELETE));
        Assert.True(SafeDeletionService.RecycleOperationFlags.HasFlag(EasyCopier.Shared.Interop.FILEOP_FLAGS.FOF_ALLOWUNDO));
    }
}

