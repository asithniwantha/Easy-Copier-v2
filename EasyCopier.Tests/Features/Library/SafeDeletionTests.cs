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
}

