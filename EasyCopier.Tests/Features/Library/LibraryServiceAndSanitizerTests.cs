using EasyCopier.Features.Library.Metadata;
using EasyCopier.Features.Library.Models;
using EasyCopier.Features.Library.Scanning;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace EasyCopier.Tests.Features.Library;

public sealed class LibraryServiceAndSanitizerTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"EasyCopierLibTest_{Guid.NewGuid():N}");

    public LibraryServiceAndSanitizerTests()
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
    public void GameTitleSanitizer_StripsRepackTagsAndMatchesExactSequelsOnly()
    {
        string cleaned = GameTitleSanitizer.CleanTitle("Dark.Souls.II.Scholar.of.the.First.Sin.[FitGirl Repack]-CODEX");
        Assert.Contains("Dark Souls II", cleaned, StringComparison.OrdinalIgnoreCase);

        double sequelMismatch = GameTitleSanitizer.ComputeMatchScore("Dark Souls", "Dark Souls II");
        double soundtrackReject = GameTitleSanitizer.ComputeMatchScore("Elden Ring", "Elden Ring Original Soundtrack");
        double exactMatch = GameTitleSanitizer.ComputeMatchScore("Dark Souls III", "Dark Souls III");

        Assert.Equal(0.0, sequelMismatch);
        Assert.Equal(0.0, soundtrackReject);
        Assert.Equal(1.0, exactMatch);
    }

    [Fact]
    public void GameTitleSanitizer_ValidatesImageMagicBytesAndRejectsHtmlErrors()
    {
        byte[] validJpeg = new byte[2000];
        validJpeg[0] = 0xFF;
        validJpeg[1] = 0xD8;
        validJpeg[2] = 0xFF;

        byte[] htmlError = "<html lang=\"en\">404 Not Found</html>"u8.ToArray();

        Assert.True(GameTitleSanitizer.IsValidImage(validJpeg));
        Assert.False(GameTitleSanitizer.IsValidImage(htmlError));
        Assert.False(GameTitleSanitizer.IsValidImage(new byte[100]));
    }

    [Fact]
    public void SysReqFormatter_FormatsHardwareLabelsAndEntities()
    {
        string raw = "Minimum: Processor: Intel i5 Graphics: RTX 3060 Memory: 16 GB RAM OS: Windows 11 &amp; later";
        string formatted = SysReqFormatter.FormatText(raw);

        Assert.Contains("CPU:", formatted, StringComparison.Ordinal);
        Assert.Contains("GPU:", formatted, StringComparison.Ordinal);
        Assert.Contains("RAM:", formatted, StringComparison.Ordinal);
        Assert.Contains("OS:", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain("&amp;", formatted, StringComparison.Ordinal);
    }

    [Fact]
    public void LibraryFilterService_FiltersByQueryAndCategory_AndSortsTvAndFilms()
    {
        LibraryFilterService filterService = new();
        List<GameEntry> items =
        [
            new("Halo Infinite", "C:\\Games\\Halo", 100, null, new DateTime(2023, 1, 1), false, LibraryCategory.Game, [GameCategory.Shooter]),
            new("Elden Ring", "C:\\Games\\EldenRing", 200, null, new DateTime(2024, 5, 1), false, LibraryCategory.Game, [GameCategory.RPG]),
            new("Alpha Show", "C:\\Video\\Alpha", 50, null, new DateTime(2022, 1, 1), false, LibraryCategory.TvAndFilm),
            new("Zebra Film", "C:\\Video\\Zebra", 80, null, new DateTime(2025, 1, 1), false, LibraryCategory.TvAndFilm)
        ];

        List<GameEntry> rpgs = filterService.FilterEntries(items, "elden", GameCategory.RPG).ToList();
        Assert.Single(rpgs);
        Assert.Equal("Elden Ring", rpgs[0].Name);

        List<GameEntry> sortedVideos = filterService.SortTvAndFilms(
            items.Where(i => i.Category == LibraryCategory.TvAndFilm),
            TvAndFilmsSortOption.DateCreated,
            isAscending: false).ToList();
        Assert.Equal("Zebra Film", sortedVideos[0].Name);
        Assert.Equal("Alpha Show", sortedVideos[1].Name);
    }

    [Fact]
    public async Task LibraryCacheService_SaveLoadAndValidateDetectsChanges()
    {
        string gameRoot = Path.Combine(_tempRoot, "Games");
        string gameFolder = Path.Combine(gameRoot, "SampleGame");
        _ = Directory.CreateDirectory(gameFolder);
        await File.WriteAllTextAsync(Path.Combine(gameFolder, "data.bin"), "hello");

        string cachePath = Path.Combine(_tempRoot, "library_cache.json");
        LibraryCacheService cacheService = new(NullLogger<LibraryCacheService>.Instance, cachePath);

        AppSettings settings = new() { GameSourceFolders = [gameRoot] };
        GameEntry entry = new("SampleGame", gameFolder, 5, null, DateTime.UtcNow, false, LibraryCategory.Game);

        string? warning = await cacheService.CreateAndSaveSnapshotAsync([entry], settings);
        Assert.Null(warning);

        LibraryCacheSnapshot? loaded = await cacheService.LoadCacheAsync();
        Assert.NotNull(loaded);
        Assert.Single(loaded.Games);

        CacheValidationOutcome validOutcome = await cacheService.ValidateCacheAsync(loaded, settings);
        Assert.Equal(CacheValidationResult.Valid, validOutcome.Result);

        await File.WriteAllTextAsync(Path.Combine(gameFolder, "data.bin"), "hello updated content");
        CacheValidationOutcome changedOutcome = await cacheService.ValidateCacheAsync(loaded, settings);
        Assert.Equal(CacheValidationResult.ItemsChanged, changedOutcome.Result);
    }

    [Fact]
    public async Task LibraryCacheService_ValidateCacheAsync_UsesCheapTopLevelCheckAndDeepValidationDetectsNestedChanges()
    {
        string gameRoot = Path.Combine(_tempRoot, "Games");
        string gameFolder = Path.Combine(gameRoot, "DeepGame");
        string nestedDir = Path.Combine(gameFolder, "sub", "data");
        _ = Directory.CreateDirectory(nestedDir);
        string nestedFile = Path.Combine(nestedDir, "pak.bin");
        await File.WriteAllTextAsync(Path.Combine(gameFolder, "root.bin"), "root");
        await File.WriteAllTextAsync(nestedFile, "v1");

        DateTime pinnedTopTime = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(gameFolder, pinnedTopTime);

        string cachePath = Path.Combine(_tempRoot, "deep-cache.json");
        LibraryCacheService cacheService = new(NullLogger<LibraryCacheService>.Instance, cachePath);

        AppSettings settings = new() { GameSourceFolders = [gameRoot] };
        GameEntry entry = new("DeepGame", gameFolder, 6, null, DateTime.UtcNow, false, LibraryCategory.Game);
        await cacheService.CreateAndSaveSnapshotAsync([entry], settings);

        LibraryCacheSnapshot? loaded = await cacheService.LoadCacheAsync();
        Assert.NotNull(loaded);

        // Modify ONLY a nested file and preserve top-level folder timestamp/entry count/top-level bytes.
        await File.WriteAllTextAsync(nestedFile, "v2_longer_nested_payload");
        Directory.SetLastWriteTimeUtc(gameFolder, pinnedTopTime);

        // Fast startup check only inspects top-level mtime + entry count (+ top-level bytes).
        CacheValidationOutcome quickOutcome = await cacheService.ValidateCacheAsync(loaded, settings);
        Assert.Equal(CacheValidationResult.Valid, quickOutcome.Result);

        // Lazy deep validation traverses nested directories and detects the change.
        CacheValidationOutcome deepOutcome = await cacheService.ValidateCacheDeepAsync(loaded, settings);
        Assert.Equal(CacheValidationResult.ItemsChanged, deepOutcome.Result);
        Assert.Contains(deepOutcome.ChangedItems, p => p.EndsWith("DeepGame", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GameScannerService_PersistsFolderStatsCacheAcrossInstancesAndUsesConfiguredParallelism()
    {
        string gameRoot = Path.Combine(_tempRoot, "GamesStats");
        string gameFolder = Path.Combine(gameRoot, "BigGame");
        string subDir = Path.Combine(gameFolder, "sub");
        _ = Directory.CreateDirectory(subDir);
        await File.WriteAllBytesAsync(Path.Combine(gameFolder, "main.bin"), new byte[2048]);
        DateTime fixedTime = new(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(gameFolder, fixedTime);

        string statsPath = Path.Combine(_tempRoot, "folder_stats_cache.json");
        GameScannerService firstScanner = new(NullLogger<GameScannerService>.Instance, Mock.Of<IThumbnailService>(), statsPath);
        IReadOnlyList<GameEntry> scanned = await firstScanner.ScanLibraryAsync([gameRoot], LibraryCategory.Game, maxDegreeOfParallelism: 1);

        Assert.Single(scanned);
        Assert.Equal(2048L, scanned[0].TotalBytes);
        Assert.True(File.Exists(statsPath));

        // Add nested bytes while keeping top folder timestamp identical to prove second scanner hits persisted cache.
        await File.WriteAllBytesAsync(Path.Combine(subDir, "extra.bin"), new byte[1024]);
        Directory.SetLastWriteTimeUtc(gameFolder, fixedTime);

        GameScannerService secondScanner = new(NullLogger<GameScannerService>.Instance, Mock.Of<IThumbnailService>(), statsPath);
        (long cachedSize, _) = await secondScanner.GetFolderStatsAsync(gameFolder, long.MaxValue);
        Assert.Equal(2048L, cachedSize);

        // Updating folder mtime invalidates cached stats and recomputes full size.
        Directory.SetLastWriteTimeUtc(gameFolder, fixedTime.AddSeconds(10));
        (long refreshedSize, _) = await secondScanner.GetFolderStatsAsync(gameFolder, long.MaxValue);
        Assert.Equal(3072L, refreshedSize);

        Assert.Equal(1, GameScannerService.ResolveParallelism(1));
        Assert.Equal(32, GameScannerService.ResolveParallelism(99));
        Assert.InRange(GameScannerService.ResolveParallelism(0), 2, 6);
    }

    [Fact]
    public async Task ThumbnailCacheKey_IncludesPathSizeAndLastWriteTime()
    {
        string videoPath = Path.Combine(_tempRoot, "trailer.mp4");
        await File.WriteAllBytesAsync(videoPath, new byte[128]);
        DateTime initialTime = new(2025, 2, 1, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(videoPath, initialTime);

        string initialKey = ThumbnailCacheKey.ComputeForFile(videoPath);
        string sameMetaKey = ThumbnailCacheKey.ComputeKey(videoPath, 128, initialTime);
        Assert.Equal(initialKey, sameMetaKey);

        // Changing size at same path and mtime changes cache key.
        string diffSizeKey = ThumbnailCacheKey.ComputeKey(videoPath, 256, initialTime);
        Assert.NotEqual(initialKey, diffSizeKey);

        // Changing mtime at same path and size changes cache key.
        string diffTimeKey = ThumbnailCacheKey.ComputeKey(videoPath, 128, initialTime.AddMinutes(5));
        Assert.NotEqual(initialKey, diffTimeKey);

        // Updating file on disk produces a fresh cache key.
        await File.WriteAllBytesAsync(videoPath, new byte[256]);
        File.SetLastWriteTimeUtc(videoPath, initialTime.AddMinutes(5));
        string updatedFileKey = ThumbnailCacheKey.ComputeForFile(videoPath);
        Assert.NotEqual(initialKey, updatedFileKey);
        Assert.Equal(ThumbnailCacheKey.ComputeKey(videoPath, 256, initialTime.AddMinutes(5)), updatedFileKey);
    }

    [Fact]
    public async Task MetadataStorage_MigratesLegacyFilesFromSourceFolderAndReadersResolveCentralCache()
    {
        string sourceRoot = Path.Combine(_tempRoot, "GamesRoot");
        string gameFolder = Path.Combine(sourceRoot, "Hades");
        string metadataRoot = Path.Combine(_tempRoot, "MetadataCache");
        _ = Directory.CreateDirectory(gameFolder);

        // Legacy metadata inside the source folder before Step 5.1 migration.
        string legacyCover = Path.Combine(gameFolder, "cover.jpg");
        string legacyCategories = Path.Combine(gameFolder, "categories.txt");
        string legacyReqs = Path.Combine(gameFolder, "system_requirements.txt");
        await File.WriteAllBytesAsync(legacyCover, [0xFF, 0xD8, 0xFF, 0xE0]);
        await File.WriteAllLinesAsync(legacyCategories, ["RPG", "Adventure"]);
        await File.WriteAllTextAsync(legacyReqs, "Minimum:\nProcessor: Dual Core 2.4 GHz");

        GameScannerService scanner = new(
            NullLogger<GameScannerService>.Instance,
            Mock.Of<IThumbnailService>(),
            Path.Combine(_tempRoot, "stats.json"),
            metadataRoot);
        SourceLibraryService sourceLibrary = new(
            Mock.Of<EasyCopier.Shared.Platform.ISourceFolderValidator>(),
            metadataRoot);

        IReadOnlyList<GameEntry> entries = await scanner.ScanLibraryAsync([sourceRoot], LibraryCategory.Game);
        GameEntry scanned = Assert.Single(entries);
        string centralCover = GameMetadataStorage.GetCoverPath(gameFolder, metadataRoot);
        string centralCategories = GameMetadataStorage.GetCategoriesPath(gameFolder, metadataRoot);
        string centralReqs = GameMetadataStorage.GetRequirementsPath(gameFolder, metadataRoot);

        Assert.Equal(centralCover, scanned.CoverImagePath);
        Assert.Equal([GameCategory.RPG, GameCategory.Adventure], scanned.Categories);
        Assert.True(File.Exists(centralCover));
        Assert.True(File.Exists(centralCategories));
        Assert.True(File.Exists(centralReqs));

        // Migrated out of source folders so transfers never copy downloaded metadata to target drives.
        Assert.False(File.Exists(legacyCover));
        Assert.False(File.Exists(legacyCategories));
        Assert.False(File.Exists(legacyReqs));

        string reqText = await sourceLibrary.GetSystemRequirementsAsync(gameFolder);
        Assert.Contains("Dual Core", reqText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LibraryCacheService_HandlesMissingCorruptAndSchemaVersionMismatch()
    {
        string missingCachePath = Path.Combine(_tempRoot, "missing_cache.json");
        LibraryCacheService missingCache = new(NullLogger<LibraryCacheService>.Instance, missingCachePath);
        Assert.Null(await missingCache.LoadCacheAsync());

        string corruptCachePath = Path.Combine(_tempRoot, "corrupt_cache.json");
        await File.WriteAllTextAsync(corruptCachePath, "{ not valid json");
        LibraryCacheService corruptCache = new(NullLogger<LibraryCacheService>.Instance, corruptCachePath);
        Assert.Null(await corruptCache.LoadCacheAsync());

        string staleSchemaPath = Path.Combine(_tempRoot, "stale_schema_cache.json");
        await File.WriteAllTextAsync(staleSchemaPath, """
            {
              "CacheVersion": 1,
              "ScannedAtUtc": "2026-01-01T00:00:00Z",
              "ConfiguredFolders": ["D:\\Games"],
              "FolderFingerprints": [],
              "Entries": []
            }
            """);
        LibraryCacheService staleCache = new(NullLogger<LibraryCacheService>.Instance, staleSchemaPath);
        Assert.Null(await staleCache.LoadCacheAsync());
    }

    [Fact]
    public async Task NestedFileEdit_PreservingRootMtime_UpdatesSizeOnScanItemsAndInvalidateStatsCache()
    {
        string sourceRoot = Path.Combine(_tempRoot, "NestedGames");
        string gameDir = Path.Combine(sourceRoot, "NestedTitle");
        string subDir = Path.Combine(gameDir, "Data");
        _ = Directory.CreateDirectory(subDir);
        string nestedFile = Path.Combine(subDir, "pak01.bin");
        await File.WriteAllBytesAsync(nestedFile, new byte[128]);

        DateTime fixedRootMtime = new(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(gameDir, fixedRootMtime);

        string statsPath = Path.Combine(_tempRoot, "nested_stats.json");
        GameScannerService scanner = new(
            NullLogger<GameScannerService>.Instance,
            Mock.Of<IThumbnailService>(),
            statsPath);

        IReadOnlyList<GameEntry> initial = await scanner.ScanLibraryAsync([sourceRoot], LibraryCategory.Game);
        Assert.Equal(128L, Assert.Single(initial).TotalBytes);

        // Modify nested file while keeping root folder's LastWriteTimeUtc unchanged (simulating NTFS/exFAT nested edit).
        await File.WriteAllBytesAsync(nestedFile, new byte[1024]);
        Directory.SetLastWriteTimeUtc(gameDir, fixedRootMtime);

        IReadOnlyList<GameEntry> refreshed = await scanner.ScanItemsAsync([gameDir], LibraryCategory.Game);
        Assert.Equal(1024L, Assert.Single(refreshed).TotalBytes);

        // Modify again while keeping root dir mtime frozen; InvalidateStatsCache + full scan must recompute.
        await File.WriteAllBytesAsync(nestedFile, new byte[2048]);
        Directory.SetLastWriteTimeUtc(gameDir, fixedRootMtime);
        scanner.InvalidateStatsCache(null);

        IReadOnlyList<GameEntry> fullRescan = await scanner.ScanLibraryAsync([sourceRoot], LibraryCategory.Game);
        Assert.Equal(2048L, Assert.Single(fullRescan).TotalBytes);
    }

    [Fact]
    public void GroupDuplicates_SeparatesCategoriesAndGroupsGameRepacks()
    {
        DateTime now = DateTime.UtcNow;
        GameEntry[] entries =
        [
            new("Avatar", @"C:\Movies\Avatar", 4_000_000_000L, null, now, false, LibraryCategory.TvAndFilm),
            new("Avatar", @"D:\Games\Avatar", 8_000_000_000L, null, now, false, LibraryCategory.Game),
            new("Cyberpunk 2077 [FitGirl Repack]", @"C:\Games\CP_FG", 60_000_000_000L, null, now, true, LibraryCategory.Game),
            new("Cyberpunk 2077 - DODI", @"D:\Games\CP_DODI", 65_000_000_000L, null, now, true, LibraryCategory.Game)
        ];

        IReadOnlyList<EasyCopier.Features.Library.Models.DuplicateGroup> groups = LibraryScannerService.GroupDuplicates(entries);

        EasyCopier.Features.Library.Models.DuplicateGroup repackGroup = Assert.Single(groups);
        Assert.Equal("Cyberpunk 2077", repackGroup.ItemName);
        Assert.Equal(2, repackGroup.Entries.Count);
    }

    [Fact]
    public async Task SaveImageAtomically_WritesValidJpegWithoutLeavingTempFiles()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string cacheDir = Path.Combine(_tempRoot, "ThumbOut");
        string targetPath = Path.Combine(cacheDir, "sample.jpg");

        byte[] bgraPixels = new byte[4 * 4 * 4];
        for (int i = 0; i < bgraPixels.Length; i += 4)
        {
            bgraPixels[i] = 0x40;     // B
            bgraPixels[i + 1] = 0x80; // G
            bgraPixels[i + 2] = 0xC0; // R
            bgraPixels[i + 3] = 0xFF; // A
        }

        await ThumbnailService.SaveBgraPixelsAsJpegAtomicallyAsync(bgraPixels, 4, 4, targetPath);

        Assert.True(File.Exists(targetPath));
        byte[] written = await File.ReadAllBytesAsync(targetPath);
        Assert.True(written.Length > 3);
        Assert.Equal(0xFF, written[0]);
        Assert.Equal(0xD8, written[1]);
        Assert.Equal(0xFF, written[2]);
        Assert.Empty(Directory.GetFiles(cacheDir, "*.tmp"));
    }

    [Fact]
    public async Task ResolveExecutableOnPath_FindsExistingExecutableAndReturnsNullWhenMissing()
    {
        string binDir = Path.Combine(_tempRoot, "FakeBin");
        _ = Directory.CreateDirectory(binDir);
        string exePath = Path.Combine(binDir, "ffmpeg.exe");
        await File.WriteAllTextAsync(exePath, string.Empty);

        string? found = ThumbnailService.ResolveExecutableOnPath("ffmpeg.exe", $"invalid|dir{Path.PathSeparator}{binDir}");
        string? missing = ThumbnailService.ResolveExecutableOnPath("ffmpeg.exe", Path.Combine(_tempRoot, "NonExistentDir"));

        Assert.Equal(exePath, found);
        Assert.Null(missing);
    }

    [Fact]
    public async Task GameScannerService_ScansRootFilesInParallelAndDiscoversSeasonSubfolderThumbnail()
    {
        string tvRoot = Path.Combine(_tempRoot, "TvRoot");
        string showDir = Path.Combine(tvRoot, "Severance");
        string seasonDir = Path.Combine(showDir, "Season 1");
        _ = Directory.CreateDirectory(seasonDir);

        string[] rootMovies =
        [
            Path.Combine(tvRoot, "MovieA.mp4"),
            Path.Combine(tvRoot, "MovieB.mp4"),
            Path.Combine(tvRoot, "MovieC.mp4"),
            Path.Combine(tvRoot, "MovieD.mp4")
        ];
        foreach (string movie in rootMovies)
        {
            await File.WriteAllTextAsync(movie, "video");
        }

        string episodeFile = Path.Combine(seasonDir, "S01E01.mkv");
        await File.WriteAllTextAsync(episodeFile, "episode");

        int active = 0;
        int maxActive = 0;
        Mock<IThumbnailService> thumbMock = new();
        thumbMock
            .Setup(t => t.ExtractThumbnailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string src, string cacheDir, CancellationToken ct) =>
            {
                _ = cacheDir;
                int current = Interlocked.Increment(ref active);
                int prev;
                while (current > (prev = Volatile.Read(ref maxActive)))
                {
                    _ = Interlocked.CompareExchange(ref maxActive, current, prev);
                }

                try
                {
                    await Task.Delay(50, ct);
                    return src + ".jpg";
                }
                finally
                {
                    _ = Interlocked.Decrement(ref active);
                }
            });

        GameScannerService scanner = new(NullLogger<GameScannerService>.Instance, thumbMock.Object);
        IReadOnlyList<GameEntry> entries = await scanner.ScanLibraryAsync(
            [tvRoot],
            LibraryCategory.TvAndFilm,
            videoExtensions: ".mp4,.mkv",
            maxDegreeOfParallelism: 4);

        Assert.True(maxActive >= 2, $"Expected parallel root file scans >= 2, observed {maxActive}.");
        GameEntry? showEntry = entries.FirstOrDefault(e => e.Name == "Severance");
        Assert.NotNull(showEntry);
        Assert.Equal(episodeFile + ".jpg", showEntry.CoverImagePath);
    }
}

