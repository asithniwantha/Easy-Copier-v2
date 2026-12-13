using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.Library;
using EasyCopier.Features.Library.Details;
using EasyCopier.Features.Library.Duplicates;
using EasyCopier.Features.Library.Models;
using EasyCopier.Features.Library.Scanning;
using EasyCopier.Features.Library.Tabs;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Platform;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace EasyCopier.Tests.Features.Library;

public sealed class LibraryCatalogAndViewModelsTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"EasyCopierCatalogTest_{Guid.NewGuid():N}");

    public LibraryCatalogAndViewModelsTests()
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
    public async Task LibraryCatalogAndTabViewModels_ScanFilterAndReactToSettingsChangedMessage()
    {
        string gameRoot = Path.Combine(_tempRoot, "Games");
        _ = Directory.CreateDirectory(Path.Combine(gameRoot, "Cyberpunk"));
        _ = Directory.CreateDirectory(Path.Combine(gameRoot, "Forza"));

        AppSettings settings = new()
        {
            AutoScanOnStartup = true,
            GameSourceFolders = [gameRoot]
        };

        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(settings);
        settingsMock.Setup(s => s.LoadSettingsSync()).Returns(settings);
        settingsMock.Setup(s => s.SaveSettingsAsync(It.IsAny<AppSettings>())).Returns(Task.CompletedTask);

        WeakReferenceMessenger messenger = new();
        GameScannerService gameScanner = new(NullLogger<GameScannerService>.Instance, Mock.Of<IThumbnailService>());
        LibraryScannerService scannerService = new(gameScanner);
        LibraryCacheService cacheService = new(NullLogger<LibraryCacheService>.Instance, Path.Combine(_tempRoot, "cache.json"));

        using LibraryCatalogService catalog = new(
            settingsMock.Object,
            scannerService,
            cacheService,
            new LibraryFilterService(),
            CreateSyncDispatcher(),
            messenger,
            NullLogger<LibraryCatalogService>.Instance);

        ILibrarySelectionCoordinator coordinator = new LibrarySelectionCoordinator(settingsMock.Object, messenger);
        using GamesTabViewModel gamesTab = new(coordinator, catalog);
        using AppsTabViewModel appsTab = new(coordinator, catalog);
        using TvAndFilmsTabViewModel tvTab = new(coordinator, catalog);

        await catalog.InitializeAsync();
        Assert.Equal(2, gamesTab.Games.Count);

        gamesTab.SearchText = "Cyber";
        Assert.Single(gamesTab.Games);
        Assert.Equal("Cyberpunk", gamesTab.Games[0].Name);
        Assert.Single(gamesTab.GetSuggestions("Cyber"));

        gamesTab.SearchText = string.Empty;
        _ = Directory.CreateDirectory(Path.Combine(gameRoot, "Hades"));

        TaskCompletionSource threeGamesTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource scanFinishedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        System.Collections.Specialized.NotifyCollectionChangedEventHandler onGamesChanged = (_, _) =>
        {
            if (gamesTab.Games.Count >= 3)
            {
                _ = threeGamesTcs.TrySetResult();
            }
        };
        System.ComponentModel.PropertyChangedEventHandler onScanChanged = (_, e) =>
        {
            if (e.PropertyName == nameof(AppsTabViewModel.IsScanning) && !appsTab.IsScanning)
            {
                _ = scanFinishedTcs.TrySetResult();
            }
        };
        gamesTab.Games.CollectionChanged += onGamesChanged;
        appsTab.PropertyChanged += onScanChanged;
        try
        {
            messenger.Send(new SettingsChangedMessage(SourcePathsUpdated: true, PriceTiersUpdated: false));
            await threeGamesTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (appsTab.IsScanning)
            {
                await scanFinishedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            gamesTab.Games.CollectionChanged -= onGamesChanged;
            appsTab.PropertyChanged -= onScanChanged;
        }

        Assert.Equal(3, gamesTab.Games.Count);
        Assert.False(appsTab.IsScanning);
        Assert.True(tvTab.IsTvAndFilmsEmpty);
    }

    [Fact]
    public async Task LibraryCatalog_ScanLibrary_ShowsEntriesBeforeScanCompletes()
    {
        AppSettings settings = new() { GameSourceFolders = [_tempRoot] };
        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(settings);
        settingsMock.Setup(s => s.SaveSettingsAsync(It.IsAny<AppSettings>())).Returns(Task.CompletedTask);

        GameEntry first = new("Alpha", Path.Combine(_tempRoot, "Alpha"), 10, null, DateTime.UtcNow, false, LibraryCategory.Game);
        GameEntry second = new("Beta", Path.Combine(_tempRoot, "Beta"), 20, null, DateTime.UtcNow, false, LibraryCategory.Game);
        TaskCompletionSource releaseScan = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Mock<ILibraryScannerService> scannerMock = new();
        scannerMock
            .Setup(s => s.ScanCoreLibrariesAsync(It.IsAny<AppSettings>(), It.IsAny<IProgress<string>?>(), It.IsAny<Action<GameEntry>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (AppSettings _, IProgress<string>? _, Action<GameEntry>? onEntry, CancellationToken _) =>
            {
                onEntry?.Invoke(first);
                onEntry?.Invoke(second);
                await releaseScan.Task;
                return (
                    Games: (IReadOnlyList<GameEntry>)[first, second],
                    Apps: (IReadOnlyList<GameEntry>)[],
                    TvAndFilms: (IReadOnlyList<GameEntry>)[]);
            });

        using LibraryCatalogService catalog = new(
            settingsMock.Object,
            scannerMock.Object,
            new LibraryCacheService(NullLogger<LibraryCacheService>.Instance, Path.Combine(_tempRoot, "stream-cache.json")),
            new LibraryFilterService(),
            CreateSyncDispatcher(),
            new WeakReferenceMessenger(),
            NullLogger<LibraryCatalogService>.Instance);

        TaskCompletionSource streamedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        System.Collections.Specialized.NotifyCollectionChangedEventHandler onStreamChanged = (_, _) =>
        {
            if (catalog.Games.Count >= 2)
            {
                _ = streamedTcs.TrySetResult();
            }
        };
        catalog.Games.CollectionChanged += onStreamChanged;
        Task scanTask;
        try
        {
            scanTask = catalog.ScanLibraryAsync();
            await streamedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            catalog.Games.CollectionChanged -= onStreamChanged;
        }

        Assert.Equal(2, catalog.Games.Count);
        Assert.True(catalog.IsScanning);
        Assert.False(scanTask.IsCompleted);

        releaseScan.SetResult();
        await scanTask;

        Assert.Equal(2, catalog.Games.Count);
        Assert.False(catalog.IsScanning);
    }

    [Fact]
    public async Task DuplicateManagerViewModel_GroupsAndRecyclesSelectedDuplicates()
    {
        DuplicateGroup group = new("SharedGame",
        [
            new DuplicateItemEntry("SharedGame", "D:\\Games\\SharedGame", LibraryCategory.Game, 1024, new DateTime(2024, 1, 1)),
            new DuplicateItemEntry("SharedGame", "E:\\Games\\SharedGame", LibraryCategory.Game, 1024, new DateTime(2025, 1, 1))
        ]);

        Mock<ILibraryScannerService> scannerMock = new();
        scannerMock.Setup(s => s.GetDuplicateGroupsAsync(It.IsAny<AppSettings>(), It.IsAny<IProgress<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([group]);

        Mock<ISafeDeletionService> deletionMock = new();
        deletionMock.Setup(d => d.BatchDeleteToRecycleBinAsync(
                It.IsAny<IReadOnlyList<(string Path, long Bytes)>>(),
                It.IsAny<IProgress<double>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SafeDeletionResult(1, 0, 1024, []));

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
        Assert.Single(vm.DuplicateGroups);

        vm.SelectOlderCopies();
        Assert.Equal(1, vm.MarkedForDeletionCount);
        Assert.Equal(1024, vm.TotalRecoverableBytes);

        await vm.DeleteSelectedAsync();
        Assert.Empty(vm.DuplicateGroups);
        Assert.Equal(0, vm.MarkedForDeletionCount);
    }

    [Fact]
    public async Task VideoDetailsViewModel_EnumeratesFilesRelativeAndSetsSummary()
    {
        string showDir = Path.Combine(_tempRoot, "ShowFolder");
        _ = Directory.CreateDirectory(showDir);
        await File.WriteAllBytesAsync(Path.Combine(showDir, "Episode1.mkv"), new byte[128]);

        VideoDetailsViewModel vm = new(new FileSystemService());
        await vm.InitializeAsync("ShowFolder", showDir);

        Assert.False(vm.IsStatusVisible);
        Assert.Single(vm.Files);
        Assert.Equal("Episode1.mkv", vm.Files[0].Name);
        Assert.Contains("1 file(s)", vm.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LibraryCatalog_InitializeWithChangedItems_PreservesUiAndRescansOnlyChangedItems()
    {
        string gameRoot = Path.Combine(_tempRoot, "Games");
        string unchanged = Path.Combine(gameRoot, "UnchangedGame");
        string modified = Path.Combine(gameRoot, "ModifiedGame");
        string removed = Path.Combine(gameRoot, "RemovedGame");
        _ = Directory.CreateDirectory(unchanged);
        _ = Directory.CreateDirectory(modified);
        _ = Directory.CreateDirectory(removed);
        await File.WriteAllBytesAsync(Path.Combine(unchanged, "u.bin"), new byte[16]);
        await File.WriteAllBytesAsync(Path.Combine(modified, "m.bin"), new byte[16]);
        await File.WriteAllBytesAsync(Path.Combine(removed, "r.bin"), new byte[16]);

        AppSettings settings = new()
        {
            AutoScanOnStartup = true,
            GameSourceFolders = [gameRoot]
        };

        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(settings);
        settingsMock.Setup(s => s.LoadSettingsSync()).Returns(settings);
        settingsMock.Setup(s => s.SaveSettingsAsync(It.IsAny<AppSettings>())).Returns(Task.CompletedTask);

        string cachePath = Path.Combine(_tempRoot, "incremental-cache.json");
        string statsPath = Path.Combine(_tempRoot, "folder-stats.json");
        GameScannerService initialScanner = new(NullLogger<GameScannerService>.Instance, Mock.Of<IThumbnailService>(), statsPath);
        LibraryScannerService initialLibraryScanner = new(initialScanner);
        LibraryCacheService initialCache = new(NullLogger<LibraryCacheService>.Instance, cachePath);

        using (LibraryCatalogService firstCatalog = new(
            settingsMock.Object,
            initialLibraryScanner,
            initialCache,
            new LibraryFilterService(),
            CreateSyncDispatcher(),
            new WeakReferenceMessenger(),
            NullLogger<LibraryCatalogService>.Instance))
        {
            await firstCatalog.InitializeAsync();
            Assert.Equal(3, firstCatalog.Games.Count);
        }

        // Modify one, remove one, add one; leave UnchangedGame untouched.
        await File.WriteAllBytesAsync(Path.Combine(modified, "patch.bin"), new byte[64]);
        Directory.Delete(removed, recursive: true);
        string added = Path.Combine(gameRoot, "AddedGame");
        _ = Directory.CreateDirectory(added);
        await File.WriteAllBytesAsync(Path.Combine(added, "a.bin"), new byte[32]);

        int fullScanCount = 0;
        List<string> rescannedItemPaths = [];
        GameScannerService realScanner = new(NullLogger<GameScannerService>.Instance, Mock.Of<IThumbnailService>(), statsPath);
        LibraryScannerService realLibraryScanner = new(realScanner);

        Mock<ILibraryScannerService> spyScanner = new();
        spyScanner
            .Setup(s => s.ScanCoreLibrariesAsync(It.IsAny<AppSettings>(), It.IsAny<IProgress<string>?>(), It.IsAny<Action<GameEntry>?>(), It.IsAny<CancellationToken>()))
            .Callback(() => fullScanCount++)
            .Returns((AppSettings s, IProgress<string>? p, Action<GameEntry>? cb, CancellationToken ct) =>
                realLibraryScanner.ScanCoreLibrariesAsync(s, p, cb, ct));
        spyScanner
            .Setup(s => s.ScanItemsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<LibraryCategory>(), It.IsAny<AppSettings>(), It.IsAny<IProgress<string>?>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<string> paths, LibraryCategory category, AppSettings s, IProgress<string>? p, CancellationToken ct) =>
            {
                List<string> list = paths.ToList();
                rescannedItemPaths.AddRange(list);
                return realLibraryScanner.ScanItemsAsync(list, category, s, p, ct);
            });

        LibraryCacheService secondCache = new(NullLogger<LibraryCacheService>.Instance, cachePath);
        using LibraryCatalogService secondCatalog = new(
            settingsMock.Object,
            spyScanner.Object,
            secondCache,
            new LibraryFilterService(),
            CreateSyncDispatcher(),
            new WeakReferenceMessenger(),
            NullLogger<LibraryCatalogService>.Instance);

        bool clearedToEmptyAfterLoad = false;
        bool hadInitialItems = false;
        secondCatalog.Games.CollectionChanged += (_, _) =>
        {
            if (secondCatalog.Games.Count > 0)
            {
                hadInitialItems = true;
            }
            else if (hadInitialItems)
            {
                clearedToEmptyAfterLoad = true;
            }
        };

        await secondCatalog.InitializeAsync();

        Assert.Equal(0, fullScanCount);
        Assert.False(clearedToEmptyAfterLoad);
        Assert.DoesNotContain(unchanged, rescannedItemPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(modified, rescannedItemPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(added, rescannedItemPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(3, secondCatalog.Games.Count);
        Assert.Contains(secondCatalog.Games, g => g.Name == "UnchangedGame");
        Assert.Contains(secondCatalog.Games, g => g.Name == "ModifiedGame" && g.TotalBytes == 80);
        Assert.Contains(secondCatalog.Games, g => g.Name == "AddedGame" && g.TotalBytes == 32);
        Assert.DoesNotContain(secondCatalog.Games, g => g.Name == "RemovedGame");
    }

    [Fact]
    public async Task ScanLibraryAsync_CancelsInFlightValidationAndPreservesMidScanSettingsEdits()
    {
        AppSettings initialSettings = new()
        {
            GameSourceFolders = [@"C:\Games"],
            CurrencySymbol = "Rs."
        };
        AppSettings updatedSettings = new()
        {
            GameSourceFolders = [@"C:\Games"],
            CurrencySymbol = "$",
            EnablePricing = false
        };

        int loadCount = 0;
        AppSettings? savedSettings = null;
        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(() => Interlocked.Increment(ref loadCount) >= 3 ? updatedSettings : initialSettings);
        settingsMock.Setup(s => s.SaveSettingsAsync(It.IsAny<AppSettings>()))
            .Callback<AppSettings>(s => savedSettings = s)
            .Returns(Task.CompletedTask);

        TaskCompletionSource validationStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool validationWasCancelled = false;
        Mock<ILibraryCacheService> cacheMock = new();
        cacheMock.Setup(c => c.LoadCacheAsync()).ReturnsAsync(new EasyCopier.Features.Library.Models.LibraryCacheSnapshot(
            EasyCopier.Features.Library.Models.LibraryCacheSnapshot.CurrentSchemaVersion,
            [], [], [], [], [@"C:\Games"], [], [], [], DateTime.Now, []));
        cacheMock.Setup(c => c.ValidateCacheAsync(It.IsAny<EasyCopier.Features.Library.Models.LibraryCacheSnapshot>(), It.IsAny<AppSettings>(), It.IsAny<CancellationToken>()))
            .Returns(async (EasyCopier.Features.Library.Models.LibraryCacheSnapshot _, AppSettings _, CancellationToken ct) =>
            {
                validationStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    validationWasCancelled = true;
                    throw;
                }

                return new EasyCopier.Features.Library.Models.CacheValidationOutcome(EasyCopier.Features.Library.Models.CacheValidationResult.Valid, []);
            });
        cacheMock.Setup(c => c.CreateAndSaveSnapshotAsync(
                It.IsAny<IEnumerable<GameEntry>>(),
                It.IsAny<AppSettings>(),
                It.IsAny<IReadOnlyDictionary<string, EasyCopier.Features.Library.Models.ItemFingerprint>?>(),
                It.IsAny<IReadOnlyCollection<string>?>()))
            .ReturnsAsync((string?)null);

        Mock<ILibraryScannerService> scannerMock = new();
        scannerMock.Setup(s => s.ScanCoreLibrariesAsync(It.IsAny<AppSettings>(), It.IsAny<IProgress<string>?>(), It.IsAny<Action<GameEntry>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(([new GameEntry("Hades", @"C:\Games\Hades", 1024, null, DateTime.UtcNow, false)], [], []));

        using LibraryCatalogService catalog = new(
            settingsMock.Object,
            scannerMock.Object,
            cacheMock.Object,
            new LibraryFilterService(),
            CreateSyncDispatcher(),
            new WeakReferenceMessenger(),
            NullLogger<LibraryCatalogService>.Instance);

        Task initTask = catalog.InitializeAsync();
        await validationStarted.Task;
        await catalog.ScanLibraryAsync();
        await initTask;

        Assert.True(validationWasCancelled);
        Assert.NotNull(savedSettings);
        Assert.Equal("$", savedSettings!.CurrencySymbol);
        Assert.False(savedSettings.EnablePricing);
    }

    [Fact]
    public async Task SelectedCategory_FiltersGamesOnlyAndNeverHidesAppsOrTvAndFilms()
    {
        AppSettings settings = new()
        {
            AutoScanOnStartup = true,
            GameSourceFolders = [@"C:\Games"],
            AppSourceFolders = [@"C:\Apps"],
            TvAndFilmSourceFolders = [@"C:\Videos"]
        };

        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(settings);
        settingsMock.Setup(s => s.SaveSettingsAsync(It.IsAny<AppSettings>())).Returns(Task.CompletedTask);

        Mock<ILibraryScannerService> scannerMock = new();
        scannerMock.Setup(s => s.ScanCoreLibrariesAsync(It.IsAny<AppSettings>(), It.IsAny<IProgress<string>?>(), It.IsAny<Action<GameEntry>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((
                [
                    new GameEntry("Baldur", @"C:\Games\Baldur", 100, null, DateTime.UtcNow, false, LibraryCategory.Game, [GameCategory.RPG]),
                    new GameEntry("Doom", @"C:\Games\Doom", 100, null, DateTime.UtcNow, false, LibraryCategory.Game, [GameCategory.Shooter])
                ],
                [new GameEntry("7-Zip", @"C:\Apps\7zip", 50, null, DateTime.UtcNow, false, LibraryCategory.App, [])],
                [new GameEntry("Dune", @"C:\Videos\Dune.mkv", 500, null, DateTime.UtcNow, false, LibraryCategory.TvAndFilm, [])]));

        Mock<ILibraryCacheService> cacheMock = new();
        cacheMock.Setup(c => c.LoadCacheAsync()).ReturnsAsync((EasyCopier.Features.Library.Models.LibraryCacheSnapshot?)null);

        using LibraryCatalogService catalog = new(
            settingsMock.Object,
            scannerMock.Object,
            cacheMock.Object,
            new LibraryFilterService(),
            CreateSyncDispatcher(),
            new WeakReferenceMessenger(),
            NullLogger<LibraryCatalogService>.Instance);

        await catalog.ScanLibraryAsync();
        catalog.SelectedCategory = GameCategory.RPG;

        Assert.Equal("Baldur", Assert.Single(catalog.Games).Name);
        Assert.Equal("7-Zip", Assert.Single(catalog.Apps).Name);
        Assert.Equal("Dune", Assert.Single(catalog.TvAndFilms).Name);
    }

    [Fact]
    public async Task VideoDetailsViewModel_SingleFileVideo_PopulatesFileEntryWithoutError()
    {
        Mock<IFileSystemService> fsMock = new();
        fsMock.Setup(f => f.FileExists(@"C:\Videos\Inception.mkv")).Returns(true);
        fsMock.Setup(f => f.GetFileLength(@"C:\Videos\Inception.mkv")).Returns(5_368_709_120L);

        EasyCopier.Features.Library.Details.VideoDetailsViewModel vm = new(
            fsMock.Object,
            Mock.Of<IProcessService>());

        GameEntry singleVideo = new("Inception", @"C:\Videos\Inception.mkv", 5_368_709_120L, null, DateTime.UtcNow, true, LibraryCategory.TvAndFilm);
        await vm.InitializeAsync(singleVideo);

        Assert.False(vm.IsStatusVisible);
        EasyCopier.Features.Library.Details.VideoFileInfo info = Assert.Single(vm.Files);
        Assert.Equal("Inception.mkv", info.Name);
        Assert.True(info.IsLarge);
    }

    [Fact]
    public async Task GameDetailsViewModel_LoadFolderContentsAsync_BoundsConcurrencyAndSupportsCancellation()
    {
        string gameRoot = @"C:\Games\LargeGame";
        string[] subDirs = Enumerable.Range(1, 8).Select(i => Path.Combine(gameRoot, $"Pack{i:00}")).ToArray();

        int activeSizeCalls = 0;
        int maxObservedConcurrency = 0;
        TaskCompletionSource firstBatchStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Mock<IFileSystemService> fsMock = new();
        fsMock.Setup(f => f.DirectoryExists(gameRoot)).Returns(true);
        fsMock.Setup(f => f.GetDirectories(gameRoot)).Returns(subDirs);
        fsMock.Setup(f => f.GetFiles(gameRoot)).Returns([Path.Combine(gameRoot, "game.exe")]);
        fsMock.Setup(f => f.CalculateDirectorySize(It.IsAny<string>())).Returns(() =>
        {
            int concurrent = Interlocked.Increment(ref activeSizeCalls);
            int prev;
            while (concurrent > (prev = Volatile.Read(ref maxObservedConcurrency)))
            {
                _ = Interlocked.CompareExchange(ref maxObservedConcurrency, concurrent, prev);
            }

            _ = firstBatchStarted.TrySetResult();
            Thread.Sleep(40);
            _ = Interlocked.Decrement(ref activeSizeCalls);
            return 1024L;
        });

        using GameDetailsViewModel vm = new(CreateSyncDispatcher(), fsMock.Object);
        await vm.LoadFolderContentsAsync(gameRoot);

        Assert.InRange(maxObservedConcurrency, 1, 4);
        Assert.Equal(9, vm.FolderContents.Count);
        Assert.All(vm.FolderContents.Where(i => i.IsFolder), item => Assert.NotEqual("Calculating...", item.SizeFormatted));

        // Verify explicit cancellation interrupts subsequent long-running load cleanly.
        Mock<IFileSystemService> cancelFsMock = new();
        cancelFsMock.Setup(f => f.DirectoryExists(gameRoot)).Returns(true);
        cancelFsMock.Setup(f => f.GetDirectories(gameRoot)).Returns(subDirs);
        cancelFsMock.Setup(f => f.GetFiles(gameRoot)).Returns([]);
        cancelFsMock.Setup(f => f.CalculateDirectorySize(It.IsAny<string>())).Returns(() =>
        {
            Thread.Sleep(50);
            return 100L;
        });

        using GameDetailsViewModel cancelVm = new(CreateSyncDispatcher(), cancelFsMock.Object);
        using CancellationTokenSource cts = new();
        Task loadTask = cancelVm.LoadFolderContentsAsync(gameRoot, cts.Token);
        cancelVm.CancelFolderLoad();
        await loadTask;

        Assert.False(cancelVm.IsFolderStatusVisible);
    }

    [Fact]
    public async Task GameDetailsViewModel_EditCoverAndCategory_UpdatesFilesAndLiveCatalog()
    {
        string gameFolder = Path.Combine(_tempRoot, "Games", "Hades");
        string customSourceCover = Path.Combine(_tempRoot, "custom-cover.jpg");
        string customMetaRoot = Path.Combine(_tempRoot, "metadata");
        _ = Directory.CreateDirectory(gameFolder);
        await File.WriteAllBytesAsync(customSourceCover, [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10]);

        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(new AppSettings { GameSourceFolders = [Path.Combine(_tempRoot, "Games")] });
        settingsMock.Setup(s => s.LoadSettingsSync()).Returns(new AppSettings());

        GameEntry initialEntry = new("Hades", gameFolder, 5_000_000_000L, null, DateTime.UtcNow, true, LibraryCategory.Game, [GameCategory.Uncategorized]);
        Mock<ILibraryScannerService> scannerMock = new();
        scannerMock.Setup(s => s.ScanCoreLibrariesAsync(It.IsAny<AppSettings>(), It.IsAny<IProgress<string>?>(), It.IsAny<Action<GameEntry>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(([initialEntry], Array.Empty<GameEntry>(), Array.Empty<GameEntry>()));

        Mock<ILibraryCacheService> cacheMock = new();
        cacheMock.Setup(c => c.LoadCacheAsync()).ReturnsAsync((LibraryCacheSnapshot?)null);
        cacheMock.Setup(c => c.CreateAndSaveSnapshotAsync(It.IsAny<IEnumerable<GameEntry>>(), It.IsAny<AppSettings>(), It.IsAny<IReadOnlyDictionary<string, ItemFingerprint>?>(), It.IsAny<IReadOnlyCollection<string>?>()))
            .ReturnsAsync((string?)null);

        using LibraryCatalogService catalog = new(
            settingsMock.Object,
            scannerMock.Object,
            cacheMock.Object,
            new LibraryFilterService(),
            CreateSyncDispatcher(),
            new WeakReferenceMessenger(),
            NullLogger<LibraryCatalogService>.Instance);

        await catalog.ScanLibraryAsync();

        Mock<IFilePickerService> pickerMock = new();
        pickerMock.Setup(p => p.PickOpenFileAsync(It.IsAny<IList<string>>())).ReturnsAsync(customSourceCover);

        using GameDetailsViewModel detailsVm = new(
            CreateSyncDispatcher(),
            new FileSystemService(),
            settingsMock.Object,
            Mock.Of<IProcessService>(),
            new WeakReferenceMessenger(),
            pickerMock.Object,
            catalog,
            customMetaRoot);

        detailsVm.Initialize(initialEntry);
        await detailsVm.PickCustomCoverCommand.ExecuteAsync(null);
        detailsVm.SelectedEditableCategory = GameCategory.RPG;
        await detailsVm.SaveCategoryCommand.ExecuteAsync(null);

        string expectedCoverPath = GameMetadataStorage.GetCoverPath(gameFolder, customMetaRoot);
        Assert.True(File.Exists(expectedCoverPath));
        Assert.Equal("RPG", detailsVm.CategoryText);

        GameEntry live = Assert.Single(catalog.Games);
        Assert.Equal(expectedCoverPath, live.CoverImagePath);
        Assert.Equal([GameCategory.RPG], live.Categories);
    }

    [Fact]
    public async Task GameMetadataStorage_CleanOrphanedCaches_RemovesOnlyOrphanedFoldersAndThumbnails()
    {
        string activeGameDir = Path.Combine(_tempRoot, "Games", "Active");
        string orphanGameDir = Path.Combine(_tempRoot, "Games", "Orphan");
        string activeVideo = Path.Combine(_tempRoot, "Videos", "Active.mp4");
        string orphanVideo = Path.Combine(_tempRoot, "Videos", "Orphan.mp4");
        string metaRoot = Path.Combine(_tempRoot, "MetaRoot");
        string thumbRoot = Path.Combine(_tempRoot, "ThumbRoot");

        _ = Directory.CreateDirectory(activeGameDir);
        _ = Directory.CreateDirectory(orphanGameDir);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(activeVideo)!);
        _ = Directory.CreateDirectory(metaRoot);
        _ = Directory.CreateDirectory(thumbRoot);
        await File.WriteAllBytesAsync(activeVideo, [1, 2, 3]);
        await File.WriteAllBytesAsync(orphanVideo, [4, 5, 6, 7]);

        string activeMetaCover = GameMetadataStorage.GetCoverPath(activeGameDir, metaRoot);
        string orphanMetaCover = GameMetadataStorage.GetCoverPath(orphanGameDir, metaRoot);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(activeMetaCover)!);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(orphanMetaCover)!);
        await File.WriteAllBytesAsync(activeMetaCover, new byte[10]);
        await File.WriteAllBytesAsync(orphanMetaCover, new byte[25]);
        await File.WriteAllTextAsync(Path.Combine(metaRoot, "negative_cache.json"), "{}");

        string activeThumb = Path.Combine(thumbRoot, $"{ThumbnailCacheKey.ComputeForFile(activeVideo)}.jpg");
        string orphanThumb = Path.Combine(thumbRoot, $"{ThumbnailCacheKey.ComputeForFile(orphanVideo)}.jpg");
        await File.WriteAllBytesAsync(activeThumb, new byte[12]);
        await File.WriteAllBytesAsync(orphanThumb, new byte[30]);

        LibraryCacheCleanupResult result = GameMetadataStorage.CleanOrphanedCaches(
            [activeGameDir, activeVideo],
            metadataRootPath: metaRoot,
            thumbnailsRootPath: thumbRoot);

        Assert.Equal(1, result.DeletedMetadataFolders);
        Assert.Equal(1, result.DeletedThumbnailFiles);
        Assert.Equal(55L, result.ReclaimedBytes);
        Assert.True(File.Exists(activeMetaCover));
        Assert.True(File.Exists(activeThumb));
        Assert.True(File.Exists(Path.Combine(metaRoot, "negative_cache.json")));
        Assert.False(Directory.Exists(Path.GetDirectoryName(orphanMetaCover)!));
        Assert.False(File.Exists(orphanThumb));
    }

    [Fact]
    public void LibraryFilterService_FilterByRecentlyAdded_Filters7And30DayWindows()
    {
        LibraryFilterService filterService = new();
        DateTime now = new(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        GameEntry recent = new("Recent", @"C:\Games\Recent", 100, null, now.AddDays(-2), false);
        GameEntry twoWeeks = new("TwoWeeks", @"C:\Games\TwoWeeks", 100, null, now.AddDays(-14), false);
        GameEntry old = new("Old", @"C:\Games\Old", 100, null, now.AddDays(-45), false);
        GameEntry[] all = [recent, twoWeeks, old];

        Assert.Equal(3, filterService.FilterByRecentlyAdded(all, RecentlyAddedFilter.All, now).Count());
        Assert.Equal(["Recent"], filterService.FilterByRecentlyAdded(all, RecentlyAddedFilter.Last7Days, now).Select(e => e.Name).ToArray());
        Assert.Equal(["Recent", "TwoWeeks"], filterService.FilterByRecentlyAdded(all, RecentlyAddedFilter.Last30Days, now).Select(e => e.Name).ToArray());
    }
}
