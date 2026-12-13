using System.Diagnostics.CodeAnalysis;
using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.Library;
using EasyCopier.Features.Library.Scanning;
using EasyCopier.Features.Library.Tabs;
using EasyCopier.Features.OsImageLauncher;
using EasyCopier.Features.Settings;
using EasyCopier.Features.Shell;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Features.SmartAdder;
using EasyCopier.Features.TransferQueue;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Models;
using EasyCopier.Shared.Platform;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace EasyCopier.Tests.Features.Shell;

public sealed class ShellViewModelTests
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

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Test helper transfers created instances into the returned ShellViewModel.")]
    private static (
        ShellViewModel Shell,
        StrongReferenceMessenger Messenger,
        Mock<IWindowService> WindowServiceMock,
        LibrarySelectionCoordinator SelectionCoordinator,
        TransferQueueViewModel TransferQueueVm) CreateShellSut(
        IUpdateService? updateService = null,
        ISettingsService? settingsService = null,
        IClipboardService? clipboardService = null,
        IFileSystemService? fileSystemService = null)
    {
        StrongReferenceMessenger messenger = new();
        IDispatcherService dispatcher = CreateSyncDispatcher();
        Mock<IWindowService> windowServiceMock = new();

        Mock<ISettingsService> settingsMock = new();
        AppSettings defaultSettings = new()
        {
            PriceTier1 = 100,
            PriceTier2 = 200,
            PriceTier3 = 300,
            PriceTier4 = 400
        };
        settingsMock.Setup(s => s.LoadSettingsSync()).Returns(defaultSettings);
        settingsMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(defaultSettings);
        ISettingsService effectiveSettingsService = settingsService ?? settingsMock.Object;

        LibrarySelectionCoordinator selectionCoordinator = new(effectiveSettingsService, messenger);

        LibraryCatalogService catalog = new(
            effectiveSettingsService,
            Mock.Of<ILibraryScannerService>(),
            Mock.Of<ILibraryCacheService>(),
            Mock.Of<ILibraryFilterService>(),
            dispatcher,
            messenger,
            NullLogger<LibraryCatalogService>.Instance);

        GamesTabViewModel gamesTab = new(selectionCoordinator, catalog);
        AppsTabViewModel appsTab = new(selectionCoordinator, catalog);
        TvAndFilmsTabViewModel tvTab = new(selectionCoordinator, catalog);

        OsImagesTabViewModel osImagesTab = new(
            selectionCoordinator,
            effectiveSettingsService,
            Mock.Of<IIsoBootstrapperService>(),
            dispatcher,
            messenger,
            NullLogger<OsImagesTabViewModel>.Instance);

        Mock<ITransferQueueService> queueServiceMock = new();
        queueServiceMock.Setup(q => q.QueueItems).Returns([]);

        TransferQueueViewModel transferQueueVm = new(
            Mock.Of<IDriveCoordinatorService>(),
            queueServiceMock.Object,
            Mock.Of<IFolderStatsService>(),
            Mock.Of<IFolderPickerService>(),
            Mock.Of<IFileSystemService>(),
            Mock.Of<IConflictPromptService>(),
            Mock.Of<IProcessService>(),
            Mock.Of<IDialogService>(),
            dispatcher,
            messenger,
            NullLogger<TransferQueueViewModel>.Instance);

        SmartAdderViewModel smartAdderVm = new(
            windowServiceMock.Object,
            Mock.Of<ISmartAdderHistoryService>(),
            NullLogger<SmartAdderViewModel>.Instance);

        Mock<IUpdateService> updateMock = new();
        updateMock.Setup(u => u.CheckForUpdatesAsync()).ReturnsAsync(false);

        ShellViewModel shell = new(
            NullLogger<ShellViewModel>.Instance,
            windowServiceMock.Object,
            effectiveSettingsService,
            updateService ?? updateMock.Object,
            dispatcher,
            selectionCoordinator,
            catalog,
            gamesTab,
            appsTab,
            tvTab,
            osImagesTab,
            transferQueueVm,
            smartAdderVm,
            messenger,
            clipboardService,
            fileSystemService);

        return (shell, messenger, windowServiceMock, selectionCoordinator, transferQueueVm);
    }

    [Fact]
    public async Task DownloadUpdateCommand_ShowsFailureAndKeepsUpdateAvailableWhenDownloadFails()
    {
        Mock<IUpdateService> update = new();
        update.Setup(u => u.DownloadUpdateAsync(It.IsAny<IProgress<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(UpdateDownloadResult.Failure("Failed to download the update."));
        (ShellViewModel shell, _, _, _, _) = CreateShellSut(update.Object);
        using ShellViewModel disposedShell = shell;

        await shell.DownloadUpdateCommand.ExecuteAsync(null);

        Assert.False(shell.IsUpdateReadyToInstall);
        Assert.True(shell.IsUpdateAvailable);
        Assert.Equal("Failed to download the update.", shell.UpdateMessage);
    }

    [Fact]
    public async Task DownloadUpdateCommand_MarksUpdateReadyOnSuccess()
    {
        Mock<IUpdateService> update = new();
        update.Setup(u => u.DownloadUpdateAsync(It.IsAny<IProgress<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(UpdateDownloadResult.Success);
        (ShellViewModel shell, _, _, _, _) = CreateShellSut(update.Object);
        using ShellViewModel disposedShell = shell;

        await shell.DownloadUpdateCommand.ExecuteAsync(null);

        Assert.True(shell.IsUpdateReadyToInstall);
        Assert.False(shell.IsUpdateAvailable);
        Assert.True(shell.RestartAndApplyUpdateCommand.CanExecute(null));
    }

    [Fact]
    public void CopySelectedGamesCommand_RespectsCanExecuteAndSendsEnqueueTransferRequestMessage()
    {
        (ShellViewModel shell, StrongReferenceMessenger messenger, _, LibrarySelectionCoordinator selection, TransferQueueViewModel queueVm) = CreateShellSut();
        using ShellViewModel disposedShell = shell;

        Assert.False(shell.CopySelectedGamesCommand.CanExecute(null));

        GameEntry game = new("Hades", @"C:\Games\Hades", 3L * 1024 * 1024 * 1024, null, DateTime.UtcNow, false);
        selection.SetCategorySelection(LibraryCategory.Game, [game]);
        Assert.False(shell.CopySelectedGamesCommand.CanExecute(null));

        RemovableDrive drive = new("E:", "GAMES", "NTFS", 64_000_000_000L, 32_000_000_000L, 50.0);
        queueVm.SelectedDrive = drive;
        Assert.True(shell.CopySelectedGamesCommand.CanExecute(null));

        shell.CurrentTabIndex = (int)LibraryTabIndex.OsImages;
        Assert.True(shell.IsOsImagesTabActive);
        Assert.False(shell.CopySelectedGamesCommand.CanExecute(null));

        shell.CurrentTabIndex = (int)LibraryTabIndex.Games;
        Assert.True(shell.CopySelectedGamesCommand.CanExecute(null));

        EnqueueTransferRequestMessage? captured = null;
        messenger.Register<ShellViewModelTests, EnqueueTransferRequestMessage>(this, (_, msg) => captured = msg);

        shell.CopySelectedGamesCommand.Execute(null);

        Assert.NotNull(captured);
        Assert.Equal("E:", captured!.TargetDriveLetter);
        TransferSourceItem item = Assert.Single(captured.Items);
        Assert.Equal("Hades", item.Name);
        Assert.Equal(@"C:\Games\Hades", item.SourcePath);
        Assert.Equal(100m, item.CalculatedPrice);
    }

    [Fact]
    public void NavigationCommands_RouteToExpectedWindowKindsAndTabSpecificAddFolderAction()
    {
        (ShellViewModel shell, _, Mock<IWindowService> windowServiceMock, LibrarySelectionCoordinator selection, _) = CreateShellSut();
        using ShellViewModel disposedShell = shell;

        shell.OpenSettingsCommand.Execute(null);
        shell.OpenHistoryCommand.Execute(null);
        shell.OpenAboutCommand.Execute(null);

        windowServiceMock.Verify(w => w.ShowWindow(AppWindowKind.Settings, null, null), Times.Once);
        windowServiceMock.Verify(w => w.ShowWindow(AppWindowKind.History, null, null), Times.Once);
        windowServiceMock.Verify(w => w.ShowWindow(AppWindowKind.About, null, null), Times.Once);

        shell.CurrentTabIndex = (int)LibraryTabIndex.Games;
        shell.AddSourceFolderCommand.Execute(null);
        shell.CurrentTabIndex = (int)LibraryTabIndex.Apps;
        shell.AddSourceFolderCommand.Execute(null);
        shell.CurrentTabIndex = (int)LibraryTabIndex.TvAndFilms;
        shell.AddSourceFolderCommand.Execute(null);
        shell.CurrentTabIndex = (int)LibraryTabIndex.OsImages;
        shell.AddSourceFolderCommand.Execute(null);

        windowServiceMock.Verify(w => w.ShowWindow(AppWindowKind.Settings, SettingsOpenAction.AddGameFolder, null), Times.Once);
        windowServiceMock.Verify(w => w.ShowWindow(AppWindowKind.Settings, SettingsOpenAction.AddAppFolder, null), Times.Once);
        windowServiceMock.Verify(w => w.ShowWindow(AppWindowKind.Settings, SettingsOpenAction.AddTvAndFilmFolder, null), Times.Once);
        windowServiceMock.Verify(w => w.ShowWindow(AppWindowKind.Settings, SettingsOpenAction.AddOsImageFolder, null), Times.Once);

        shell.CurrentTabIndex = (int)LibraryTabIndex.Games;
        selection.SetCategorySelection(LibraryCategory.Game, [new GameEntry("G", @"C:\G", 10, null, DateTime.UtcNow, false)]);
        Assert.True(shell.HasSelectedGames);
        shell.ClearSelectionCommand.Execute(null);
        Assert.False(shell.HasSelectedGames);
    }

    [Fact]
    public void BatchCompletedMessage_UpdatesStatusAndBanner_AndDisposeUnregistersRecipient()
    {
        (ShellViewModel shell, StrongReferenceMessenger messenger, _, _, _) = CreateShellSut();

        Assert.True(messenger.IsRegistered<TransferBatchCompletedMessage>(shell));

        messenger.Send(new TransferBatchCompletedMessage(
            Guid.NewGuid(),
            "E:",
            SuccessCount: 2,
            FailureCount: 0,
            TotalBytesTransferred: 2_147_483_648L,
            Duration: TimeSpan.FromSeconds(10),
            TargetDriveLabel: "USB"));

        Assert.Contains("Completed 2 item(s)", shell.StatusMessage, StringComparison.Ordinal);
        Assert.True(shell.IsGlobalNotificationVisible);
        Assert.True(shell.CanDisplayGlobalNotification);
        Assert.Equal(ValidationSeverity.Success, shell.GlobalNotificationSeverity);

        shell.Dispose();
        Assert.False(messenger.IsRegistered<TransferBatchCompletedMessage>(shell));
    }

    [Fact]
    public void BatchPreflightAndDryRunNotification_UpdateShellProperties()
    {
        (ShellViewModel shell, StrongReferenceMessenger messenger, _, LibrarySelectionCoordinator selection, TransferQueueViewModel queueVm) = CreateShellSut();
        using ShellViewModel disposedShell = shell;

        Assert.False(shell.HasBatchPreflight);

        queueVm.SelectedDrive = new RemovableDrive("E:", "USB", "exFAT", 10_000_000_000L, 2_000_000_000L, 80.0);
        selection.SetCategorySelection(LibraryCategory.Game, [new GameEntry("TooLarge", @"C:\TooLarge", 3_000_000_000L, null, DateTime.UtcNow, false)]);

        Assert.True(shell.HasBatchPreflight);
        Assert.Equal(ValidationSeverity.Error, shell.BatchPreflightSeverity);
        Assert.Contains("Won't fit", shell.BatchPreflightSummaryText, StringComparison.Ordinal);

        messenger.Send(new TransferBatchCompletedMessage(
            Guid.NewGuid(),
            "E:",
            SuccessCount: 1,
            FailureCount: 0,
            TotalBytesTransferred: 1_000_000_000L,
            Duration: TimeSpan.FromMilliseconds(50),
            IsDryRun: true));

        Assert.Equal("Dry Run Complete (E:)", shell.GlobalNotificationTitle);
        Assert.Contains("Dry run simulated 1 item(s)", shell.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void GameEntry_BuildAccessibleName_ComposesNameSizePriceAndFat32Warning()
    {
        GameEntry smallApp = new("7-Zip", @"C:\Apps\7zip", 2_097_152L, null, DateTime.UtcNow, HasLargeFiles: false, LibraryCategory.App);
        Assert.Equal("7-Zip, 2 MB", smallApp.AccessibleName);

        GameEntry largeGame = new("Cyberpunk 2077", @"D:\Games\CP2077", 5_368_709_120L, null, DateTime.UtcNow, HasLargeFiles: true, LibraryCategory.Game);
        string full = GameEntry.BuildAccessibleName(largeGame, "Rs. 200");
        Assert.Equal("Cyberpunk 2077, 5 GB, Rs. 200, contains files larger than 4 GB", full);
        Assert.Equal(string.Empty, GameEntry.BuildAccessibleName(null));
    }

    [Fact]
    public void ToggleActionCenterCommand_TogglesIsActionCenterOpen()
    {
        (ShellViewModel sut, _, _, _, _) = CreateShellSut();

        Assert.True(sut.IsActionCenterOpen);

        sut.ToggleActionCenterCommand.Execute(null);
        Assert.False(sut.IsActionCenterOpen);

        sut.ToggleActionCenterCommand.Execute(null);
        Assert.True(sut.IsActionCenterOpen);
    }

    [Fact]
    public void CurrentTabIndex_UpdatesAllTabVisibilityFlags()
    {
        (ShellViewModel sut, _, _, _, _) = CreateShellSut();

        Assert.True(sut.IsGamesTabActive);
        Assert.False(sut.IsAppsTabActive);
        Assert.False(sut.IsTvAndFilmsTabActive);
        Assert.False(sut.IsOsImagesTabActive);

        sut.CurrentTabIndex = (int)LibraryTabIndex.Apps;
        Assert.False(sut.IsGamesTabActive);
        Assert.True(sut.IsAppsTabActive);
        Assert.False(sut.IsTvAndFilmsTabActive);
        Assert.False(sut.IsOsImagesTabActive);

        sut.CurrentTabIndex = (int)LibraryTabIndex.TvAndFilms;
        Assert.True(sut.IsTvAndFilmsTabActive);

        sut.CurrentTabIndex = (int)LibraryTabIndex.OsImages;
        Assert.True(sut.IsOsImagesTabActive);
    }

    [Fact]
    public void LibraryTabViewModel_ToggleViewModeAndCardDensity_UpdatesFlags()
    {
        (ShellViewModel sut, _, _, _, _) = CreateShellSut();
        GamesTabViewModel gamesTab = sut.GamesTabViewModel;

        Assert.False(gamesTab.IsListView);
        Assert.True(gamesTab.IsGridView);
        Assert.False(gamesTab.IsCompactCards);

        gamesTab.ToggleCardDensityCommand.Execute(null);
        Assert.True(gamesTab.IsCompactCards);

        gamesTab.ToggleViewModeCommand.Execute(null);
        Assert.True(gamesTab.IsListView);
        Assert.False(gamesTab.IsGridView);
    }

    [Fact]
    public void SelectionSummary_AddToQueueTooltipAndFitState_EnforcesFitCheck()
    {
        (ShellViewModel sut, _, _, LibrarySelectionCoordinator selection, TransferQueueViewModel queueVm) = CreateShellSut();
        using ShellViewModel disposedShell = sut;

        Assert.Equal("Select one or more items from the library first.", sut.AddToQueueTooltip);
        Assert.False(sut.ShowFitBadge);

        GameEntry oversized = new("Massive Game", @"D:\Games\Massive", 20_000_000_000L, null, DateTime.UtcNow, false);
        selection.SetCategorySelection(LibraryCategory.Game, [oversized]);
        Assert.Equal("Insert or select a target USB drive first.", sut.AddToQueueTooltip);
        Assert.False(sut.CopySelectedGamesCommand.CanExecute(null));

        queueVm.SelectedDrive = new RemovableDrive("E:", "SMALL", "exFAT", 32_000_000_000L, 4_000_000_000L, 87.5);
        Assert.True(sut.ShowFitBadge);
        Assert.False(sut.DoesBatchFit);
        Assert.Equal("Won't fit", sut.FitBadgeText);
        Assert.False(sut.CopySelectedGamesCommand.CanExecute(null));
        Assert.Contains("Won't fit", sut.AddToQueueTooltip, StringComparison.Ordinal);

        queueVm.SelectedDrive = new RemovableDrive("F:", "LARGE", "exFAT", 128_000_000_000L, 64_000_000_000L, 50.0);
        Assert.True(sut.DoesBatchFit);
        Assert.Equal("Fits", sut.FitBadgeText);
        Assert.True(sut.CopySelectedGamesCommand.CanExecute(null));
        Assert.Equal("Add selected items to copy queue (Ctrl+Enter)", sut.AddToQueueTooltip);
    }

    [Fact]
    public async Task NotificationBars_UpdateDismissalProgressAndBatchActions_BehaveCleanly()
    {
        Mock<IUpdateService> updateMock = new();
        updateMock.SetupGet(u => u.ReleaseNotesUri).Returns(new Uri("https://github.com/asithniwantha/Easy-Copier-v2/releases/tag/v2.1.0"));
        updateMock.Setup(u => u.DownloadUpdateAsync(It.IsAny<IProgress<int>>(), It.IsAny<CancellationToken>()))
            .Returns((IProgress<int>? p, CancellationToken _) =>
            {
                p?.Report(55);
                return Task.FromResult(UpdateDownloadResult.Success);
            });

        (ShellViewModel sut, StrongReferenceMessenger messenger, _, _, _) = CreateShellSut(updateMock.Object);
        using ShellViewModel disposedShell = sut;

        sut.IsUpdateAvailable = true;
        Assert.True(sut.ShowUpdateAvailableNotification);
        Assert.EndsWith("v2.1.0", sut.UpdateReleaseNotesUri.ToString(), StringComparison.Ordinal);

        sut.DismissUpdateNotificationCommand.Execute(null);
        Assert.False(sut.ShowUpdateAvailableNotification);

        await sut.DownloadUpdateCommand.ExecuteAsync(null);
        Assert.True(sut.ShowUpdateReadyNotification);
        Assert.Equal(100, sut.UpdateDownloadProgress);
        Assert.False(sut.IsUpdateDownloading);

        messenger.Send(new TransferBatchCompletedMessage(
            Guid.NewGuid(),
            "E:",
            SuccessCount: 1,
            FailureCount: 1,
            TotalBytesTransferred: 1_000_000_000L,
            Duration: TimeSpan.FromSeconds(5),
            IsDryRun: false,
            SkippedCount: 2));

        Assert.True(sut.CanDisplayGlobalNotification);
        Assert.True(sut.NotificationCanOpenDrive);
        Assert.True(sut.NotificationCanViewHistory);
        Assert.True(sut.NotificationCanRetryFailed);
        Assert.Contains("1 copied, 1 failed, 2 skipped", sut.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void PricingToggleAndCurrencyChange_UpdateShellFormattedPrice()
    {
        AppSettings activeSettings = new() { EnablePricing = true, CurrencySymbol = "$", PriceTier1 = 50 };
        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsSync()).Returns(() => activeSettings);
        settingsMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(() => activeSettings);

        (ShellViewModel sut, StrongReferenceMessenger messenger, _, LibrarySelectionCoordinator selection, _) =
            CreateShellSut(settingsService: settingsMock.Object);
        using ShellViewModel disposedShell = sut;

        selection.SetCategorySelection(LibraryCategory.Game, [new GameEntry("Hades", @"C:\Games\Hades", 2_000_000_000L, null, DateTime.UtcNow, false)]);
        Assert.True(sut.IsPricingEnabled);
        Assert.Equal("$50", sut.FormattedSelectedGamesTotalPrice);

        activeSettings = new() { EnablePricing = false, CurrencySymbol = "$", PriceTier1 = 50 };
        messenger.Send(new SettingsChangedMessage(SourcePathsUpdated: false, PriceTiersUpdated: true));

        Assert.False(sut.IsPricingEnabled);
        Assert.Equal(string.Empty, sut.FormattedSelectedGamesTotalPrice);
    }

    [Fact]
    public void RequestAddSourceFolderMessage_And_CanStartUpdateDownload_WorkAsExpected()
    {
        (ShellViewModel sut, StrongReferenceMessenger messenger, Mock<IWindowService> windowMock, _, _) = CreateShellSut();
        using ShellViewModel disposedShell = sut;

        Assert.True(sut.CanStartUpdateDownload);
        sut.IsUpdateDownloading = true;
        Assert.False(sut.CanStartUpdateDownload);
        sut.IsUpdateDownloading = false;
        Assert.True(sut.CanStartUpdateDownload);

        messenger.Send(new RequestAddSourceFolderMessage("App"));
        windowMock.Verify(w => w.ShowWindow(AppWindowKind.Settings, SettingsOpenAction.AddAppFolder, null), Times.Once);

        messenger.Send(new RequestAddSourceFolderMessage("OsImage"));
        windowMock.Verify(w => w.ShowWindow(AppWindowKind.Settings, SettingsOpenAction.AddOsImageFolder, null), Times.Once);
    }

    [Fact]
    public void NotificationHasActions_And_BatchCompletedTargetDriveAndDryRunHistoryFlags_AreAccurate()
    {
        (ShellViewModel sut, StrongReferenceMessenger messenger, _, _, TransferQueueViewModel queueVm) = CreateShellSut();
        using ShellViewModel disposedShell = sut;

        // SelectedDrive is F:, but completed message targets E: -> banner must carry E:.
        queueVm.SelectedDrive = new RemovableDrive("F:", "OTHER", "NTFS", 64_000_000_000L, 32_000_000_000L, 50.0);

        messenger.Send(new TransferBatchCompletedMessage(
            Guid.NewGuid(),
            "E:",
            SuccessCount: 1,
            FailureCount: 0,
            TotalBytesTransferred: 1_000_000_000L,
            Duration: TimeSpan.FromSeconds(2),
            IsDryRun: true));

        Assert.Equal("E:", sut.NotificationDriveLetter);
        Assert.True(sut.NotificationCanOpenDrive);
        Assert.False(sut.NotificationCanViewHistory);
        Assert.False(sut.NotificationCanRetryFailed);
        Assert.True(sut.NotificationHasActions);

        // Even when NotificationCanOpenDrive is false, ViewHistory or RetryFailed keeps NotificationHasActions true.
        sut.ShowGlobalNotification("Notice", "History available", isSuccess: true, driveLetter: null, canOpenDrive: false, canViewHistory: true, canRetryFailed: false);
        Assert.False(sut.NotificationCanOpenDrive);
        Assert.True(sut.NotificationCanViewHistory);
        Assert.True(sut.NotificationHasActions);

        sut.ShowGlobalNotification("Info", "Plain message", isSuccess: true);
        Assert.False(sut.NotificationHasActions);
    }

    [Fact]
    public void FlyoutService_HandleOpenFolderClick_AcceptsDirectGameEntry()
    {
        Mock<IProcessService> processMock = new();
        FlyoutService flyoutService = new(processMock.Object, []);
        GameEntry entry = new("Hades", @"C:\Games\Hades", 1024, null, DateTime.UtcNow, false);

        flyoutService.HandleOpenFolderClick(entry);

        processMock.Verify(p => p.OpenInExplorer(@"C:\Games\Hades"), Times.Once);
    }

    [Fact]
    public async Task SaveSelectionAsPreset_And_ApplyPreset_PersistsAndRestoresSelection()
    {
        AppSettings settings = new();
        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsSync()).Returns(settings);
        settingsMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(() => settings);
        settingsMock.Setup(s => s.SaveSettingsAsync(It.IsAny<AppSettings>())).Callback<AppSettings>(s => settings = s).Returns(Task.CompletedTask);

        (ShellViewModel shell, _, _, LibrarySelectionCoordinator selection, _) = CreateShellSut(settingsService: settingsMock.Object);
        using ShellViewModel disposedShell = shell;

        GameEntry hades = new("Hades", @"C:\Games\Hades", 2_000_000_000L, null, DateTime.UtcNow, false);
        GameEntry doom = new("Doom", @"C:\Games\Doom", 4_000_000_000L, null, DateTime.UtcNow, false);
        shell.LibraryCatalog.Games.Add(hades);
        shell.LibraryCatalog.Games.Add(doom);

        selection.SetCategorySelection(LibraryCategory.Game, [hades, doom]);
        await shell.SaveSelectionAsPresetCommand.ExecuteAsync("Top Picks");

        OrderPreset saved = Assert.Single(shell.SavedPresets);
        Assert.Equal("Top Picks", saved.Name);
        Assert.Equal([@"C:\Games\Hades", @"C:\Games\Doom"], saved.ItemPaths);

        selection.ClearAll();
        Assert.False(shell.HasSelectedGames);

        shell.ApplyPresetCommand.Execute(saved);
        Assert.Equal(2, selection.SelectedCount);
        Assert.Equal(["Hades", "Doom"], selection.SelectedEntries.Select(e => e.Name).ToArray());

        await shell.DeletePresetCommand.ExecuteAsync(saved);
        Assert.Empty(shell.SavedPresets);
    }

    [Fact]
    public void CopySelectionReceipt_And_CopyCatalogList_FormatWhatsAppText()
    {
        Mock<IClipboardService> clipboardMock = new();
        string? captured = null;
        clipboardMock.Setup(c => c.SetText(It.IsAny<string>())).Callback<string>(t => captured = t);

        (ShellViewModel shell, _, _, LibrarySelectionCoordinator selection, TransferQueueViewModel queueVm) =
            CreateShellSut(clipboardService: clipboardMock.Object);
        using ShellViewModel disposedShell = shell;

        queueVm.SelectedDrive = new RemovableDrive("E:", "USB", "NTFS", 64_000_000_000L, 32_000_000_000L, 50.0);
        GameEntry hades = new("Hades", @"C:\Games\Hades", 2L * 1024 * 1024 * 1024, null, DateTime.UtcNow, false);
        shell.LibraryCatalog.Games.Add(hades);
        selection.SetCategorySelection(LibraryCategory.Game, [hades]);

        shell.CopySelectionReceiptCommand.Execute(null);
        Assert.NotNull(captured);
        Assert.Contains("Easy Copier Receipt", captured, StringComparison.Ordinal);
        Assert.Contains("Hades", captured, StringComparison.Ordinal);
        Assert.Contains("Drive: E:", captured, StringComparison.Ordinal);

        shell.CopyCatalogListCommand.Execute(null);
        Assert.NotNull(captured);
        Assert.Contains("Easy Copier Games Catalog", captured, StringComparison.Ordinal);
        Assert.Contains("Hades", captured, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnqueueExternalPathsAsync_ResolvesFilesAndFoldersAndSendsMessage()
    {
        Mock<IFileSystemService> fsMock = new();
        fsMock.Setup(f => f.DirectoryExists(@"C:\Drop\ModPack")).Returns(true);
        fsMock.Setup(f => f.CalculateDirectorySize(@"C:\Drop\ModPack")).Returns(5L * 1024 * 1024 * 1024);
        fsMock.Setup(f => f.EnumerateFilesRelative(@"C:\Drop\ModPack")).Returns([("big.pak", 5L * 1024 * 1024 * 1024)]);

        (ShellViewModel shell, StrongReferenceMessenger messenger, _, _, TransferQueueViewModel queueVm) =
            CreateShellSut(fileSystemService: fsMock.Object);
        using ShellViewModel disposedShell = shell;

        queueVm.SelectedDrive = new RemovableDrive("F:", "SHOP", "exFAT", 64_000_000_000L, 32_000_000_000L, 50.0);

        EnqueueTransferRequestMessage? received = null;
        messenger.Register<EnqueueTransferRequestMessage>(this, (_, msg) => received = msg);

        await shell.EnqueueExternalPathsAsync([@"C:\Drop\ModPack\"]);

        Assert.NotNull(received);
        Assert.Equal("F:", received!.TargetDriveLetter);
        TransferSourceItem queued = Assert.Single(received.Items);
        Assert.Equal("ModPack", queued.Name);
        Assert.True(queued.HasFat32OversizedFiles);
    }
}

