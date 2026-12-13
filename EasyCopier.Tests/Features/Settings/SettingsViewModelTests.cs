using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.Settings;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Models;
using EasyCopier.Shared.Platform;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace EasyCopier.Tests.Features.Settings;

public sealed class SettingsViewModelTests
{
    private readonly Mock<ISettingsService> _settingsServiceMock = new();
    private readonly Mock<IFolderPickerService> _folderPickerMock = new();
    private readonly Mock<IFilePickerService> _filePickerMock = new();
    private readonly Mock<ISourceFolderValidator> _folderValidatorMock = new();
    private readonly Mock<IProcessService> _processServiceMock = new();
    private readonly Mock<IGameMetadataDownloader> _metadataDownloaderMock = new();
    private readonly Mock<IRufusExecutableResolver> _rufusResolverMock = new();
    private readonly Mock<IStartupService> _startupServiceMock = new();
    private readonly Mock<IDispatcherService> _dispatcherMock = new();
    private readonly Mock<IUpdateService> _updateServiceMock = new();
    private readonly Mock<IDialogService> _dialogServiceMock = new();
    private readonly Mock<IWindowService> _windowServiceMock = new();
    private readonly StrongReferenceMessenger _messenger = new();

    public SettingsViewModelTests()
    {
        _folderValidatorMock
            .Setup(v => v.ValidateSourceFoldersAsync(It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync((IEnumerable<string> paths) =>
                [.. paths.Select(p => new SourceFolder(p, true, DateTime.UtcNow))]);

        _settingsServiceMock
            .Setup(s => s.SaveSettingsAsync(It.IsAny<AppSettings>()))
            .Returns(Task.CompletedTask);

        _rufusResolverMock
            .Setup(r => r.ResolveLatestRufusPath(It.IsAny<string?>()))
            .Returns((string? path) => path ?? string.Empty);
    }

    private SettingsViewModel CreateViewModel() => new(
        NullLogger<SettingsViewModel>.Instance,
        _settingsServiceMock.Object,
        _folderPickerMock.Object,
        _filePickerMock.Object,
        _folderValidatorMock.Object,
        _processServiceMock.Object,
        _metadataDownloaderMock.Object,
        _rufusResolverMock.Object,
        _startupServiceMock.Object,
        _dispatcherMock.Object,
        _updateServiceMock.Object,
        _dialogServiceMock.Object,
        _windowServiceMock.Object,
        _messenger);

    [Fact]
    public async Task SaveAndCloseCommand_WhenSourcePathsAndPriceTiersChange_BroadcastsAccurateSettingsChangedMessage()
    {
        _settingsServiceMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(new AppSettings
        {
            PriceTier1 = 100,
            GameSourceFolders = [@"C:\Games"]
        });

        using SettingsViewModel vm = CreateViewModel();
        await vm.LoadSettingsAsync();

        SettingsChangedMessage? received = null;
        _messenger.Register<SettingsViewModelTests, SettingsChangedMessage>(this, (_, msg) => received = msg);

        bool closeRequested = false;
        vm.CloseRequested += (_, _) => closeRequested = true;

        vm.PriceTier1 = "150";
        vm.GameSourceFolders.Add(@"D:\MoreGames");

        await vm.SaveAndCloseCommand.ExecuteAsync(null);

        Assert.NotNull(received);
        Assert.True(received!.SourcePathsUpdated);
        Assert.True(received.PriceTiersUpdated);
        Assert.True(closeRequested);
        _settingsServiceMock.Verify(s => s.SaveSettingsAsync(It.Is<AppSettings>(a => a.PriceTier1 == 150 && a.GameSourceFolders.Count == 2)), Times.Once);
        _startupServiceMock.Verify(s => s.UpdateStartOnLogon(false), Times.Once);
    }

    [Fact]
    public async Task SaveCommand_WhenOnlyToggleChanges_BroadcastsFalseFlagsInSettingsChangedMessage()
    {
        _settingsServiceMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(new AppSettings
        {
            PriceTier1 = 100,
            PlayNotificationSounds = true
        });

        using SettingsViewModel vm = CreateViewModel();
        await vm.LoadSettingsAsync();

        SettingsChangedMessage? received = null;
        _messenger.Register<SettingsViewModelTests, SettingsChangedMessage>(this, (_, msg) => received = msg);

        vm.PlayNotificationSounds = false;
        await vm.SaveAndCloseCommand.ExecuteAsync(null);

        Assert.NotNull(received);
        Assert.False(received!.SourcePathsUpdated);
        Assert.False(received.PriceTiersUpdated);
    }

    [Fact]
    public async Task SaveAndCloseCommand_WhenFolderInaccessibleAndCancelled_DoesNotSaveOrBroadcast()
    {
        _settingsServiceMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(new AppSettings
        {
            GameSourceFolders = [@"Z:\Missing"]
        });

        using SettingsViewModel vm = CreateViewModel();
        await vm.LoadSettingsAsync();

        _folderValidatorMock
            .Setup(v => v.ValidateSourceFoldersAsync(It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync((IEnumerable<string> paths) =>
                [.. paths.Select(p => new SourceFolder(p, false, DateTime.UtcNow))]);

        _dialogServiceMock
            .Setup(d => d.ShowConfirmationDialogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(false);

        SettingsChangedMessage? received = null;
        _messenger.Register<SettingsViewModelTests, SettingsChangedMessage>(this, (_, msg) => received = msg);

        bool closeRequested = false;
        vm.CloseRequested += (_, _) => closeRequested = true;

        await vm.SaveAndCloseCommand.ExecuteAsync(null);

        Assert.Null(received);
        Assert.False(closeRequested);
        _settingsServiceMock.Verify(s => s.SaveSettingsAsync(It.IsAny<AppSettings>()), Times.Never);
    }

    [Fact]
    public async Task SaveAndCloseCommand_WhenSaveThrows_ShowsErrorAndDoesNotClose()
    {
        _settingsServiceMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(new AppSettings());
        using SettingsViewModel vm = CreateViewModel();
        await vm.LoadSettingsAsync();

        _settingsServiceMock
            .Setup(s => s.SaveSettingsAsync(It.IsAny<AppSettings>()))
            .ThrowsAsync(new IOException("disk full"));

        bool closeRequested = false;
        vm.CloseRequested += (_, _) => closeRequested = true;

        await vm.SaveAndCloseCommand.ExecuteAsync(null);

        Assert.False(closeRequested);
        _dialogServiceMock.Verify(d => d.ShowMessageDialogAsync("Save Failed", It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task SaveAndCloseCommand_WhenPriceTierInvalid_DoesNotSaveOrClose()
    {
        _settingsServiceMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(new AppSettings());
        using SettingsViewModel vm = CreateViewModel();
        await vm.LoadSettingsAsync();

        vm.PriceTier2 = "abc";
        bool closeRequested = false;
        vm.CloseRequested += (_, _) => closeRequested = true;

        await vm.SaveAndCloseCommand.ExecuteAsync(null);

        Assert.False(closeRequested);
        _settingsServiceMock.Verify(s => s.SaveSettingsAsync(It.IsAny<AppSettings>()), Times.Never);
    }

    [Fact]
    public async Task SaveCommand_PreservesLastSelectedDriveAndScanTime()
    {
        DateTime scanTime = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        _settingsServiceMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(new AppSettings
        {
            LastSelectedDrive = "E:",
            LastScanTime = scanTime
        });
        using SettingsViewModel vm = CreateViewModel();
        await vm.LoadSettingsAsync();

        await vm.SaveSettingsCommand.ExecuteAsync(null);

        _settingsServiceMock.Verify(s => s.SaveSettingsAsync(It.Is<AppSettings>(a => a.LastSelectedDrive == "E:" && a.LastScanTime == scanTime)), Times.Once);
    }

    [Fact]
    public async Task AddNewSourceFolderCommand_WhenPathDiffersOnlyByCaseOrTrailingSeparator_DoesNotAddDuplicate()
    {
        _settingsServiceMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(new AppSettings { GameSourceFolders = [@"C:\Games"] });
        using SettingsViewModel vm = CreateViewModel();
        await vm.LoadSettingsAsync();
        _settingsServiceMock.Invocations.Clear();

        _folderPickerMock.Setup(p => p.PickFolderAsync()).ReturnsAsync(@"c:\games\");
        _folderValidatorMock.Setup(v => v.FolderExistsAsync(It.IsAny<string>())).ReturnsAsync(true);

        await vm.AddNewSourceFolderCommand.ExecuteAsync("Game");

        Assert.Single(vm.GameSourceFolders);
        _settingsServiceMock.Verify(s => s.SaveSettingsAsync(It.IsAny<AppSettings>()), Times.Never);
    }

    [Fact]
    public async Task AddNewSourceFolderCommand_WhenFolderMissing_ShowsDialogAndDoesNotAdd()
    {
        _settingsServiceMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(new AppSettings());
        using SettingsViewModel vm = CreateViewModel();
        await vm.LoadSettingsAsync();

        _folderPickerMock.Setup(p => p.PickFolderAsync()).ReturnsAsync(@"Z:\Missing");
        _folderValidatorMock.Setup(v => v.FolderExistsAsync(It.IsAny<string>())).ReturnsAsync(false);

        await vm.AddNewSourceFolderCommand.ExecuteAsync("Game");

        Assert.Empty(vm.GameSourceFolders);
        _dialogServiceMock.Verify(d => d.ShowMessageDialogAsync("Folder Inaccessible", It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task AddNewSourceFolderCommand_WhenOtherFoldersInaccessible_SavesWithoutPrompting()
    {
        _settingsServiceMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(new AppSettings { AppSourceFolders = [@"Z:\Missing"] });
        using SettingsViewModel vm = CreateViewModel();
        await vm.LoadSettingsAsync();

        _folderPickerMock.Setup(p => p.PickFolderAsync()).ReturnsAsync(@"D:\Games");
        _folderValidatorMock.Setup(v => v.FolderExistsAsync(It.IsAny<string>())).ReturnsAsync(true);

        await vm.AddNewSourceFolderCommand.ExecuteAsync("Game");

        Assert.Single(vm.GameSourceFolders);
        _dialogServiceMock.Verify(d => d.ShowConfirmationDialogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _settingsServiceMock.Verify(s => s.SaveSettingsAsync(It.IsAny<AppSettings>()), Times.Once);
    }

    [Fact]
    public async Task SourceFolderValidator_TreatsBlankPathsAsInvalid()
    {
        SourceFolderValidator validator = new(NullLogger<SourceFolderValidator>.Instance);

        IReadOnlyList<SourceFolder> results = await validator.ValidateSourceFoldersAsync(["", "   "]);

        Assert.All(results, r => Assert.False(r.IsValid));
        Assert.False(await validator.FolderExistsAsync(" "));
    }

    [Fact]
    public void FindDuplicatesCommand_OpensDuplicateManagerWindowViaWindowService()
    {
        using SettingsViewModel vm = CreateViewModel();

        vm.FindDuplicatesCommand.Execute(null);

        _windowServiceMock.Verify(w => w.ShowWindow(AppWindowKind.DuplicateManager, null, null), Times.Once);
    }

    [Fact]
    public async Task SourceFolderValidator_DetectsExistingAndMissingFolders()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"EasyCopierValidator_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string missingDir = Path.Combine(Path.GetTempPath(), $"Missing_{Guid.NewGuid():N}");

        try
        {
            SourceFolderValidator validator = new(NullLogger<SourceFolderValidator>.Instance);
            IReadOnlyList<SourceFolder> results = await validator.ValidateSourceFoldersAsync([tempDir, missingDir]);

            Assert.Equal(2, results.Count);
            Assert.True(results[0].IsValid);
            Assert.False(results[1].IsValid);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LoadSettingsAsync_PopulatesInlineFolderValidationItemsForMissingAndUnreachableShares()
    {
        _settingsServiceMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(new AppSettings
        {
            GameSourceFolders = [@"C:\Games", @"Z:\MissingLocal"],
            AppSourceFolders = [@"\\server\missing-share"]
        });

        _folderValidatorMock
            .Setup(v => v.ValidateSourceFoldersAsync(It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync((IEnumerable<string> paths) =>
                [.. paths.Select(p => new SourceFolder(p, p == @"C:\Games", DateTime.UtcNow))]);

        using SettingsViewModel vm = CreateViewModel();
        await vm.LoadSettingsAsync();

        Assert.Equal(2, vm.GameFolderItems.Count);
        Assert.True(vm.GameFolderItems[0].IsValid);
        Assert.Equal(string.Empty, vm.GameFolderItems[0].ValidationMessage);

        Assert.False(vm.GameFolderItems[1].IsValid);
        Assert.Contains("missing or inaccessible", vm.GameFolderItems[1].ValidationMessage, StringComparison.OrdinalIgnoreCase);

        ValidatedSourceFolderItem uncItem = Assert.Single(vm.AppFolderItems);
        Assert.False(uncItem.IsValid);
        Assert.Contains("network share", uncItem.ValidationMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SettingsViewModel_TracksUnsavedChangesAndRestoresPageDefaults()
    {
        _settingsServiceMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(new AppSettings
        {
            AutoScanOnStartup = false,
            PriceTier1 = 250,
            CurrencySymbol = "$",
            AppFileExtensions = ".dmg",
            GameSourceFolders = [@"D:\Games"]
        });

        using SettingsViewModel vm = CreateViewModel();
        await vm.LoadSettingsAsync();

        Assert.False(vm.HasUnsavedChanges);
        Assert.Equal("All changes saved", vm.SaveStateLabel);

        vm.AutoScanOnStartup = true;
        Assert.True(vm.HasUnsavedChanges);
        Assert.Equal("Unsaved changes", vm.SaveStateLabel);

        await vm.SaveSettingsCommand.ExecuteAsync(null);
        Assert.False(vm.HasUnsavedChanges);
        Assert.Equal("All changes saved", vm.SaveStateLabel);

        vm.RestorePageDefaultsCommand.Execute("Games");
        Assert.Equal("100", vm.PriceTier1);
        Assert.Equal("Rs.", vm.CurrencySymbol);
        Assert.Single(vm.GameSourceFolders);
        Assert.True(vm.HasUnsavedChanges);

        vm.RestorePageDefaultsCommand.Execute("Apps");
        Assert.Equal(".exe,.msi,.rar,.zip", vm.AppFileExtensions);
    }

    [Fact]
    public async Task DiagnosticLoggingService_TogglesDebugLevelReadsTailAndExportsZip()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"EasyCopierDiagTest_{Guid.NewGuid():N}");
        string logsDir = Path.Combine(tempDir, "Logs");
        string settingsPath = Path.Combine(tempDir, "settings.json");
        string zipPath = Path.Combine(tempDir, "out", "diagnostics.zip");
        _ = Directory.CreateDirectory(logsDir);

        try
        {
            await File.WriteAllLinesAsync(
                Path.Combine(logsDir, "log-20261213.txt"),
                Enumerable.Range(1, 10).Select(i => $"Line {i}"));
            await File.WriteAllTextAsync(settingsPath, "{\"EnablePricing\":true}");

            Serilog.Core.LoggingLevelSwitch levelSwitch = new(Serilog.Events.LogEventLevel.Information);
            DiagnosticLoggingService service = new(levelSwitch, logsDir, settingsPath);

            Assert.False(service.IsDebugLoggingEnabled);
            service.IsDebugLoggingEnabled = true;
            Assert.True(service.IsDebugLoggingEnabled);
            Assert.Equal(Serilog.Events.LogEventLevel.Debug, levelSwitch.MinimumLevel);

            string tail = await service.ReadLogTailAsync(3);
            Assert.Contains("Line 8", tail, StringComparison.Ordinal);
            Assert.Contains("Line 10", tail, StringComparison.Ordinal);
            Assert.DoesNotContain("Line 1\n", tail, StringComparison.Ordinal);

            await service.ExportDiagnosticZipAsync(zipPath);
            Assert.True(File.Exists(zipPath));

            await using System.IO.Compression.ZipArchive archive = await System.IO.Compression.ZipFile.OpenReadAsync(zipPath);
            Assert.Contains(archive.Entries, e => e.FullName.Equals("Logs/log-20261213.txt", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(archive.Entries, e => e.FullName.Equals("settings.json", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}

