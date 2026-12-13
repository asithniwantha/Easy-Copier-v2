using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.OsImageLauncher;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Platform;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace EasyCopier.Tests.Features.OsImageLauncher;

public sealed class OsImageLauncherTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"EasyCopierOsTest_{Guid.NewGuid():N}");

    public OsImageLauncherTests()
    {
        _ = Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void RufusResolutionHelper_ParsesVersionsAndResolvesHighestVersionBinary()
    {
        Assert.Equal(new Version(4, 7), RufusResolutionHelper.TryParseVersionFromFileName("rufus-4.7.exe"));
        Assert.Equal(new Version(4, 11, 1), RufusResolutionHelper.TryParseVersionFromFileName("rufus-4.11.1.exe"));
        Assert.Null(RufusResolutionHelper.TryParseVersionFromFileName("not-rufus.exe"));

        string oldExe = Path.Combine(_tempRoot, "rufus-4.5.exe");
        string newExe = Path.Combine(_tempRoot, "rufus-4.7.exe");
        File.WriteAllText(oldExe, "old");
        File.WriteAllText(newExe, "new");

        string resolved = RufusResolutionHelper.ResolveLatestRufusPath(oldExe);
        Assert.Equal(newExe, resolved);
    }

    [Fact]
    public async Task IsoBootstrapperService_LaunchWithIsoAsync_ValidatesAndLaunchesExecutable()
    {
        string isoPath = Path.Combine(_tempRoot, "windows11.iso");
        string oldRufus = Path.Combine(_tempRoot, "rufus-4.5.exe");
        string latestRufus = Path.Combine(_tempRoot, "rufus-4.7.exe");
        await File.WriteAllTextAsync(isoPath, "iso");
        await File.WriteAllTextAsync(oldRufus, "old");
        await File.WriteAllTextAsync(latestRufus, "new");

        AppSettings savedSettings = new() { RufusExecutablePath = oldRufus };

        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(savedSettings);
        settingsMock.Setup(s => s.SaveSettingsAsync(It.IsAny<AppSettings>())).Returns(Task.CompletedTask);

        Mock<IProcessService> processMock = new();

        IsoBootstrapperService service = new(
            settingsMock.Object,
            new FileSystemService(),
            processMock.Object,
            new RufusExecutableResolverAdapter(),
            NullLogger<IsoBootstrapperService>.Instance);

        (bool missingSuccess, _) = await service.LaunchWithIsoAsync(Path.Combine(_tempRoot, "missing.iso"));
        Assert.False(missingSuccess);

        (bool success, string msg) = await service.LaunchWithIsoAsync(isoPath);
        Assert.True(success);
        Assert.Contains("windows11.iso", msg, StringComparison.Ordinal);
        settingsMock.Verify(s => s.SaveSettingsAsync(It.Is<AppSettings>(a => a.RufusExecutablePath == latestRufus)), Times.Once);
        processMock.Verify(p => p.LaunchExecutable(latestRufus, $"-i \"{isoPath}\""), Times.Once);
    }

    [Fact]
    public async Task OsImagesTabViewModel_ScansFiltersSortsAndLaunchesRufus()
    {
        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "Ubuntu.iso"), new byte[100]);
        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "Arch.iso"), new byte[500]);
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "readme.txt"), "ignore");

        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(new AppSettings
        {
            OsImageSourceFolders = [_tempRoot]
        });

        Mock<IIsoBootstrapperService> bootstrapperMock = new();
        bootstrapperMock
            .Setup(b => b.LaunchWithIsoAsync(It.IsAny<string>()))
            .ReturnsAsync((true, "Launched!"));

        Mock<IDispatcherService> dispatcherMock = new();
        dispatcherMock
            .Setup(d => d.TryEnqueue(It.IsAny<Action>()))
            .Returns((Action a) =>
            {
                a();
                return true;
            });

        StrongReferenceMessenger messenger = new();
        LibrarySelectionCoordinator coordinator = new(settingsMock.Object, messenger);
        coordinator.SetActiveTab(isOsImagesTabActive: true);

        using OsImagesTabViewModel vm = new(
            coordinator,
            settingsMock.Object,
            bootstrapperMock.Object,
            dispatcherMock.Object,
            messenger,
            NullLogger<OsImagesTabViewModel>.Instance);

        await vm.ScanOsImagesCommand.ExecuteAsync(null);

        Assert.Equal(2, vm.OsImages.Count);
        Assert.False(vm.IsOsImagesEmpty);

        vm.SelectedOsImageSortOption = OsImageSortOption.Name;
        Assert.Equal(["Arch", "Ubuntu"], vm.OsImages.Select(x => x.Name).ToArray());

        vm.SearchText = "ub";
        Assert.Single(vm.OsImages);
        Assert.Equal("Ubuntu", vm.OsImages[0].Name);

        vm.UpdateSelection([vm.OsImages[0]]);
        await vm.OpenInRufusCommand.ExecuteAsync(null);
        Assert.Equal("Launched!", vm.StatusMessage);

        vm.SearchText = string.Empty;
        vm.SelectedOsImageSortOption = OsImageSortOption.Size;
        Assert.Equal(["Arch", "Ubuntu"], vm.OsImages.Select(x => x.Name).ToArray());
    }

    [Fact]
    public void OsImageDetailsViewModel_InitializesMetadataForValidAndMissingPaths()
    {
        string isoPath = Path.Combine(_tempRoot, "test.iso");
        File.WriteAllText(isoPath, "data");

        OsImageDetailsViewModel vm = new(new FileSystemService());
        vm.Initialize("test", isoPath);
        Assert.False(vm.IsStatusVisible);
        Assert.NotEqual("N/A", vm.DateCreatedFormatted);

        vm.Initialize("missing", Path.Combine(_tempRoot, "nope.iso"));
        Assert.True(vm.IsStatusVisible);
        Assert.Equal("N/A", vm.DateCreatedFormatted);
    }

    [Fact]
    public void RufusResolutionHelper_DiscoversRufusFromSearchDirectoriesWhenConfiguredPathIsEmpty()
    {
        string pathDir = Path.Combine(_tempRoot, "PathDir");
        string wingetDir = Path.Combine(_tempRoot, "WinGetDir");
        _ = Directory.CreateDirectory(pathDir);
        _ = Directory.CreateDirectory(wingetDir);

        string older = Path.Combine(pathDir, "rufus-4.4.exe");
        string newer = Path.Combine(wingetDir, "rufus-4.9.exe");
        File.WriteAllText(older, "old");
        File.WriteAllText(newer, "new");

        string resolved = RufusResolutionHelper.ResolveLatestRufusPath(string.Empty, [pathDir, wingetDir]);
        Assert.Equal(newer, resolved);

        string unversionedDir = Path.Combine(_tempRoot, "PlainBin");
        _ = Directory.CreateDirectory(unversionedDir);
        string plainRufus = Path.Combine(unversionedDir, "rufus.exe");
        File.WriteAllText(plainRufus, "plain");

        Assert.Equal(plainRufus, RufusResolutionHelper.ResolveLatestRufusPath(string.Empty, [unversionedDir]));
        Assert.Equal(string.Empty, RufusResolutionHelper.ResolveLatestRufusPath(string.Empty, [Path.Combine(_tempRoot, "EmptyDir")]));
    }

    [Fact]
    public async Task IsoBootstrapperService_PromptsForRufusWhenUnconfiguredAndSavesPickedExecutable()
    {
        string isoPath = Path.Combine(_tempRoot, "linux.iso");
        string pickedRufus = Path.Combine(_tempRoot, "rufus-4.8.exe");
        await File.WriteAllTextAsync(isoPath, "iso");
        await File.WriteAllTextAsync(pickedRufus, "exe");

        AppSettings settings = new() { RufusExecutablePath = string.Empty };
        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(settings);
        settingsMock.Setup(s => s.SaveSettingsAsync(It.IsAny<AppSettings>())).Returns(Task.CompletedTask);

        Mock<IRufusExecutableResolver> resolverMock = new();
        resolverMock.Setup(r => r.ResolveLatestRufusPath(string.Empty)).Returns(string.Empty);
        resolverMock.Setup(r => r.ResolveLatestRufusPath(pickedRufus)).Returns(pickedRufus);

        Mock<IFilePickerService> pickerMock = new();
        pickerMock.Setup(p => p.PickOpenFileAsync(It.IsAny<IList<string>>())).ReturnsAsync(pickedRufus);

        Mock<IProcessService> processMock = new();

        IsoBootstrapperService service = new(
            settingsMock.Object,
            new FileSystemService(),
            processMock.Object,
            resolverMock.Object,
            NullLogger<IsoBootstrapperService>.Instance,
            pickerMock.Object);

        (bool success, _) = await service.LaunchWithIsoAsync(isoPath);

        Assert.True(success);
        settingsMock.Verify(s => s.SaveSettingsAsync(It.Is<AppSettings>(a => a.RufusExecutablePath == pickedRufus)), Times.Once);
        processMock.Verify(p => p.LaunchExecutable(pickedRufus, $"-i \"{isoPath}\""), Times.Once);
    }

    [Fact]
    public async Task OsImagesTabViewModel_CancelsOverlappingScanAndDiscoversNestedIsoAndImgFiles()
    {
        string nestedDir = Path.Combine(_tempRoot, "Windows", "11");
        string sysDir = Path.Combine(_tempRoot, "$RECYCLE.BIN");
        _ = Directory.CreateDirectory(nestedDir);
        _ = Directory.CreateDirectory(sysDir);

        string isoPath = Path.Combine(nestedDir, "Win11.iso");
        string imgPath = Path.Combine(nestedDir, "Recovery.img");
        await File.WriteAllBytesAsync(isoPath, new byte[256]);
        await File.WriteAllBytesAsync(imgPath, new byte[512]);
        await File.WriteAllBytesAsync(Path.Combine(sysDir, "trashed.iso"), new byte[128]);

        int loadCount = 0;
        TaskCompletionSource firstLoadEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseFirstLoad = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsAsync()).Returns(async () =>
        {
            if (Interlocked.Increment(ref loadCount) == 1)
            {
                _ = firstLoadEntered.TrySetResult();
                await releaseFirstLoad.Task;
                return new AppSettings { OsImageSourceFolders = [] };
            }

            return new AppSettings { OsImageSourceFolders = [_tempRoot] };
        });

        Mock<IDispatcherService> dispatcherMock = new();
        dispatcherMock.Setup(d => d.TryEnqueue(It.IsAny<Action>())).Returns((Action a) =>
        {
            a();
            return true;
        });

        StrongReferenceMessenger messenger = new();
        LibrarySelectionCoordinator coordinator = new(settingsMock.Object, messenger);
        using OsImagesTabViewModel vm = new(
            coordinator,
            settingsMock.Object,
            Mock.Of<IIsoBootstrapperService>(),
            dispatcherMock.Object,
            messenger,
            NullLogger<OsImagesTabViewModel>.Instance);

        Task firstScan = vm.ScanOsImagesAsync();
        await firstLoadEntered.Task;

        Task secondScan = vm.ScanOsImagesAsync();
        await secondScan;

        _ = releaseFirstLoad.TrySetResult();
        await firstScan;

        Assert.False(vm.IsScanning);
        Assert.Equal(2, vm.OsImages.Count);
        Assert.Contains(vm.OsImages, e => e.Name == "Win11" && e.FolderPath == isoPath);
        Assert.Contains(vm.OsImages, e => e.Name == "Recovery" && e.FolderPath == imgPath);
    }

    [Fact]
    public async Task OsImageDetailsViewModel_ExecutesOpenInRufusAndAddToQueueCommands()
    {
        string imgPath = Path.Combine(_tempRoot, "steamdeck.img");
        await File.WriteAllBytesAsync(imgPath, new byte[2048]);

        Mock<IIsoBootstrapperService> bootstrapperMock = new();
        bootstrapperMock
            .Setup(b => b.LaunchWithIsoAsync(imgPath))
            .ReturnsAsync((true, "Launched Rufus with steamdeck.img"));

        StrongReferenceMessenger messenger = new();
        EnqueueTransferRequestMessage? received = null;
        messenger.Register<EnqueueTransferRequestMessage>(this, (_, msg) => received = msg);

        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsSync()).Returns(new AppSettings());

        OsImageDetailsViewModel vm = new(
            new FileSystemService(),
            Mock.Of<IProcessService>(),
            bootstrapperMock.Object,
            messenger,
            settingsMock.Object);

        GameEntry entry = new("steamdeck", imgPath, 2048, null, DateTime.UtcNow, false, LibraryCategory.OsImage);
        vm.Initialize(entry);

        await vm.OpenInRufusCommand.ExecuteAsync(null);
        Assert.Equal("Launched Rufus with steamdeck.img", vm.ActionMessage);
        Assert.True(vm.HasActionMessage);

        vm.AddToQueueCommand.Execute(null);
        Assert.NotNull(received);
        TransferSourceItem queued = Assert.Single(received.Items);
        Assert.Equal(imgPath, queued.SourcePath);
        Assert.Equal(2048L, queued.SizeBytes);
        Assert.Contains("transfer queue", vm.ActionMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OsImageDetailsViewModel_ComputeSha256_VerifiesExpectedDigestAndDetectsVentoyDrives()
    {
        string isoPath = Path.Combine(_tempRoot, "ubuntu.iso");
        byte[] payload = "easy-copier-ubuntu-iso-payload"u8.ToArray();
        await File.WriteAllBytesAsync(isoPath, payload);
        string expectedHex = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload));

        string ventoyRoot = Path.Combine(_tempRoot, "VentoyUsb");
        _ = Directory.CreateDirectory(Path.Combine(ventoyRoot, "ventoy"));
        _ = Directory.CreateDirectory(Path.Combine(ventoyRoot, "ISO"));
        await File.WriteAllTextAsync(Path.Combine(ventoyRoot, "ventoy", "ventoy.json"), "{}");

        IReadOnlyList<VentoyDriveInfo> detected = VentoyDriveDetector.DetectFromRoots([(ventoyRoot, "Ventoy")]);
        VentoyDriveInfo driveInfo = Assert.Single(detected);
        Assert.Equal(Path.Combine(ventoyRoot, "ISO"), driveInfo.TargetIsoDirectory);

        Mock<IVentoyDriveDetector> ventoyMock = new();
        ventoyMock.Setup(v => v.DetectVentoyDrives()).Returns(detected);

        StrongReferenceMessenger messenger = new();
        EnqueueTransferRequestMessage? queuedMsg = null;
        messenger.Register<EnqueueTransferRequestMessage>(this, (_, msg) => queuedMsg = msg);

        Mock<IClipboardService> clipboardMock = new() { CallBase = true };
        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsSync()).Returns(new AppSettings());

        OsImageDetailsViewModel vm = new(
            new FileSystemService(),
            Mock.Of<IProcessService>(),
            Mock.Of<IIsoBootstrapperService>(),
            messenger,
            settingsMock.Object,
            clipboardMock.Object,
            ventoyMock.Object);

        vm.Initialize(new GameEntry("ubuntu", isoPath, payload.Length, null, DateTime.UtcNow, false, LibraryCategory.OsImage));
        Assert.True(vm.HasVentoyDrives);

        await vm.ComputeSha256Command.ExecuteAsync(null);
        Assert.Equal(expectedHex, vm.ComputedSha256);

        string lowerHex = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(payload));
        vm.ExpectedSha256 = $"sha256: {lowerHex}";
        Assert.True(vm.IsSha256VerifiedMatch);
        Assert.False(vm.HasSha256Mismatch);

        vm.ExpectedSha256 = new string('0', 64);
        Assert.False(vm.IsSha256VerifiedMatch);
        Assert.True(vm.HasSha256Mismatch);

        vm.CopySha256Command.Execute(null);
        clipboardMock.Verify(c => c.TrySetText(expectedHex), Times.Once);
        clipboardMock.Verify(c => c.SetText(expectedHex), Times.Once);

        vm.CopyToVentoyCommand.Execute(null);
        Assert.NotNull(queuedMsg);
        Assert.Equal("ubuntu", Assert.Single(queuedMsg!.Items).Name);
    }
}

