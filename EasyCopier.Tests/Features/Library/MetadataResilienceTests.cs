using System.Collections.Concurrent;
using System.Net;
using System.Text;
using EasyCopier.Features.Library.Metadata;
using EasyCopier.Features.Library.Scanning;
using EasyCopier.Shared.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace EasyCopier.Tests.Features.Library;

public sealed class MetadataResilienceTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(Path.GetTempPath(), $"EasyCopierMetaRes_{Guid.NewGuid():N}");
    private readonly List<HttpClient> _clients = [];

    public MetadataResilienceTests()
    {
        _ = Directory.CreateDirectory(_testRoot);
    }

    public void Dispose()
    {
        foreach (HttpClient client in _clients)
        {
            client.Dispose();
        }

        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    private string MetadataRoot => Path.Combine(_testRoot, "metadata");

    private static byte[] CreateValidJpeg()
    {
        byte[] bytes = new byte[2500];
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        bytes[2] = 0xFF;
        return bytes;
    }

    private GameInfoDownloadService CreateService(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder,
        AppSettings? settings = null,
        TimeProvider? timeProvider = null,
        TimeSpan? minHostInterval = null,
        TimeSpan? negativeCacheTtl = null,
        int maxParallelism = 3)
    {
        #pragma warning disable CA2000 // Disposed when test disposes HttpClient.
        HttpClient client = new(new AsyncStubHandler(responder));
#pragma warning restore CA2000
        _clients.Add(client);

        Mock<ISettingsService> settingsMock = new();
        AppSettings effective = settings ?? new AppSettings();
        settingsMock.Setup(s => s.LoadSettingsAsync()).ReturnsAsync(effective);
        settingsMock.Setup(s => s.LoadSettingsSync()).Returns(effective);

        return new GameInfoDownloadService(
            NullLogger<GameInfoDownloadService>.Instance,
            client,
            MetadataRoot,
            settingsMock.Object,
            timeProvider,
            minHostInterval ?? TimeSpan.Zero,
            negativeCacheTtl,
            maxParallelism);
    }

    [Fact]
    public async Task DownloadCover_RespectsSourceToggles_SkippingDisabledHosts()
    {
        string gameFolder = Path.Combine(_testRoot, "Games", "Hollow Knight");
        _ = Directory.CreateDirectory(gameFolder);

        ConcurrentQueue<string> requestedHosts = new();
        byte[] jpeg = CreateValidJpeg();

        AppSettings gogOnlySettings = new()
        {
            UseSteamMetadataSource = false,
            UseCheapSharkMetadataSource = false,
            UseGogMetadataSource = true,
            UsePcGamingWikiMetadataSource = false,
            UseWikipediaMetadataSource = false,
            UseOpenCriticMetadataSource = false,
            UseLutrisMetadataSource = false,
            UseGameSystemRequirementsMetadataSource = false
        };

        using GameInfoDownloadService service = CreateService((req, _) =>
        {
            Uri uri = req.RequestUri!;
            requestedHosts.Enqueue(uri.Host);

            if (uri.Host.Equals("catalog.gog.com", StringComparison.OrdinalIgnoreCase))
            {
                const string json = """
                    {"products":[{"title":"Hollow Knight","coverVertical":"https://images.gog-statics.com/cover_{formatter}.{ext}"}]}
                    """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }

            if (uri.Host.Equals("images.gog-statics.com", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(jpeg)
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }, gogOnlySettings);

        bool downloaded = await service.DownloadCoverForGameAsync(gameFolder, overwrite: true, CancellationToken.None);

        Assert.True(downloaded);
        Assert.Contains("catalog.gog.com", requestedHosts, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(requestedHosts, h =>
            h.Contains("steam", StringComparison.OrdinalIgnoreCase)
            || h.Contains("cheapshark", StringComparison.OrdinalIgnoreCase)
            || h.Contains("wikipedia", StringComparison.OrdinalIgnoreCase)
            || h.Contains("pcgamingwiki", StringComparison.OrdinalIgnoreCase)
            || h.Contains("opencritic", StringComparison.OrdinalIgnoreCase)
            || h.Contains("lutris", StringComparison.OrdinalIgnoreCase)
            || h.Contains("gamesystemrequirements", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DownloadCover_NegativeCache_SkipsRepeatedLookupsUntilTtlExpiresAndAllowsOverwrite()
    {
        string gameFolder = Path.Combine(_testRoot, "Games", "Unknown Obscure Indie");
        _ = Directory.CreateDirectory(gameFolder);

        MutableTimeProvider clock = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        int requestCount = 0;

        Task<HttpResponseMessage> NotFoundHandler(HttpRequestMessage request, CancellationToken ct)
        {
            _ = request;
            _ = ct;
            _ = Interlocked.Increment(ref requestCount);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        // Only enable one source so negative miss runs quickly and deterministically.
        AppSettings oneSource = new()
        {
            UseSteamMetadataSource = false,
            UseCheapSharkMetadataSource = false,
            UseGogMetadataSource = true,
            UsePcGamingWikiMetadataSource = false,
            UseWikipediaMetadataSource = false,
            UseOpenCriticMetadataSource = false,
            UseLutrisMetadataSource = false,
            UseGameSystemRequirementsMetadataSource = false
        };

        using (GameInfoDownloadService first = CreateService(NotFoundHandler, oneSource, clock, negativeCacheTtl: TimeSpan.FromMinutes(10)))
        {
            Assert.False(await first.DownloadCoverForGameAsync(gameFolder, overwrite: false, CancellationToken.None));
            Assert.True(requestCount > 0);
        }

        int afterFirstMiss = requestCount;

        // Second instance reading persisted negative cache within TTL must make 0 HTTP calls when overwrite=false.
        clock.Advance(TimeSpan.FromMinutes(4));
        using (GameInfoDownloadService second = CreateService(NotFoundHandler, oneSource, clock, negativeCacheTtl: TimeSpan.FromMinutes(10)))
        {
            Assert.False(await second.DownloadCoverForGameAsync(gameFolder, overwrite: false, CancellationToken.None));
            Assert.Equal(afterFirstMiss, requestCount);

            // Explicit overwrite bypasses negative cache.
            Assert.False(await second.DownloadCoverForGameAsync(gameFolder, overwrite: true, CancellationToken.None));
            Assert.True(requestCount > afterFirstMiss);
        }

        int afterOverwrite = requestCount;

        // Past TTL expiration, overwrite=false retries normally.
        clock.Advance(TimeSpan.FromMinutes(15));
        using GameInfoDownloadService third = CreateService(NotFoundHandler, oneSource, clock, negativeCacheTtl: TimeSpan.FromMinutes(10));
        Assert.False(await third.DownloadCoverForGameAsync(gameFolder, overwrite: false, CancellationToken.None));
        Assert.True(requestCount > afterOverwrite);
    }

    [Fact]
    public async Task DownloadGameInfo_LimitsParallelismAndThrottlesPerHost()
    {
        string gamesRoot = Path.Combine(_testRoot, "BatchGames");
        string[] names = ["GameOne", "GameTwo", "GameThree", "GameFour"];
        foreach (string name in names)
        {
            _ = Directory.CreateDirectory(Path.Combine(gamesRoot, name));
        }

        AppSettings oneSource = new()
        {
            UseSteamMetadataSource = false,
            UseCheapSharkMetadataSource = false,
            UseGogMetadataSource = true,
            UsePcGamingWikiMetadataSource = false,
            UseWikipediaMetadataSource = false,
            UseOpenCriticMetadataSource = false,
            UseLutrisMetadataSource = false,
            UseGameSystemRequirementsMetadataSource = false
        };

        int activeDownloads = 0;
        int maxObservedActive = 0;
        ConcurrentQueue<long> gogRequestTimestampsMs = new();

        using GameInfoDownloadService service = CreateService(async (req, ct) =>
        {
            int concurrent = Interlocked.Increment(ref activeDownloads);
            int currentMax;
            while (concurrent > (currentMax = Volatile.Read(ref maxObservedActive)))
            {
                _ = Interlocked.CompareExchange(ref maxObservedActive, concurrent, currentMax);
            }

            try
            {
                if (req.RequestUri!.Host.Equals("catalog.gog.com", StringComparison.OrdinalIgnoreCase))
                {
                    gogRequestTimestampsMs.Enqueue(Environment.TickCount64);
                    await Task.Delay(25, ct);
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            finally
            {
                _ = Interlocked.Decrement(ref activeDownloads);
            }
        },
        oneSource,
        minHostInterval: TimeSpan.FromMilliseconds(70),
        maxParallelism: 2);

        await service.DownloadGameInfoAsync([gamesRoot], overwriteExistingCovers: false, cancellationToken: CancellationToken.None);

        Assert.InRange(maxObservedActive, 1, 2);

        long[] timestamps = gogRequestTimestampsMs.ToArray();
        Assert.True(timestamps.Length >= 4);
        for (int i = 1; i < timestamps.Length; i++)
        {
            Assert.True(timestamps[i] - timestamps[i - 1] >= 50, $"Expected per-host throttling >= 50ms but observed {timestamps[i] - timestamps[i - 1]}ms.");
        }
    }

    [Fact]
    public async Task DownloadGameInfo_ParsesSteamRequirementsAndGenresAndHandlesMalformedPayloads()
    {
        string gamesRoot = Path.Combine(_testRoot, "GamesParsing");
        string parsedGameDir = Path.Combine(gamesRoot, "Doom Eternal");
        string fallbackGameDir = Path.Combine(gamesRoot, "Unknown Racing Title");
        _ = Directory.CreateDirectory(parsedGameDir);
        _ = Directory.CreateDirectory(fallbackGameDir);

        AppSettings steamOnly = new()
        {
            UseSteamMetadataSource = true,
            UseCheapSharkMetadataSource = false,
            UseGogMetadataSource = false,
            UsePcGamingWikiMetadataSource = false,
            UseWikipediaMetadataSource = false,
            UseOpenCriticMetadataSource = false,
            UseLutrisMetadataSource = false,
            UseGameSystemRequirementsMetadataSource = false
        };

        using GameInfoDownloadService service = CreateService((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("storesearch/?term=Doom", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"items":[{"id":782330,"name":"DOOM Eternal","tiny_image":"https://cdn.example.com/doom.jpg"}]}""")
                });
            }

            if (url.Contains("appdetails?appids=782330", StringComparison.OrdinalIgnoreCase))
            {
                string payload = """
                    {
                      "782330": {
                        "success": true,
                        "data": {
                          "genres": [
                            {"description": "Action"},
                            {"description": "FPS"}
                          ],
                          "pc_requirements": {
                            "minimum": "<ul>\n<li><strong>Processor:</strong> Intel Core i5 @ 3.3 GHz</li>\n<li><strong>Graphics:</strong> GTX 1050Ti</li>\n<li><strong>Memory:</strong> 8 GB RAM</li>\n<li><strong>Storage:</strong> 80 GB available space</li>\n</ul>",
                            "recommended": "<ul>\n<li><strong>Processor:</strong> Intel Core i7-6700K</li>\n<li><strong>Graphics:</strong> RTX 2060</li>\n<li><strong>Memory:</strong> 16 GB RAM</li>\n<li><strong>Storage:</strong> 80 GB SSD</li>\n</ul>"
                          }
                        }
                      }
                    }
                    """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
            }

            if (url.Contains("doom.jpg", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(CreateValidJpeg()) });
            }

            if (url.Contains("storesearch/?term=Unknown", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{ invalid json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }, steamOnly);

        await service.DownloadGameInfoAsync([gamesRoot], overwriteExistingCovers: false, cancellationToken: CancellationToken.None);

        string parsedReqs = await File.ReadAllTextAsync(GameMetadataStorage.GetRequirementsPath(parsedGameDir, MetadataRoot));
        string parsedCats = await File.ReadAllTextAsync(GameMetadataStorage.GetCategoriesPath(parsedGameDir, MetadataRoot));
        string fallbackCats = await File.ReadAllTextAsync(GameMetadataStorage.GetCategoriesPath(fallbackGameDir, MetadataRoot));

        Assert.Contains("MINIMUM REQUIREMENTS:", parsedReqs, StringComparison.Ordinal);
        Assert.Contains("RECOMMENDED REQUIREMENTS:", parsedReqs, StringComparison.Ordinal);
        Assert.Contains("GTX 1050Ti", parsedReqs, StringComparison.Ordinal);
        Assert.Contains("RTX 2060", parsedReqs, StringComparison.Ordinal);
        Assert.Contains("Shooter", parsedCats, StringComparison.Ordinal);
        Assert.Contains("Racing", fallbackCats, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ParseSteamRequirements_HandlesRealHtmlWithoutDirectXOrStorageOverwrites_AndEmptyArrayPayloads()
    {
        string rawHtml =
            "<strong>Minimum:</strong><br>" +
            "<ul class=\"bb_ul\">" +
            "<li><strong>Processor:</strong> Intel Core i5-8400 / AMD Ryzen 5 2600</li>" +
            "<li><strong>Memory:</strong> 16 GB RAM</li>" +
            "<li><strong>Graphics:</strong> NVIDIA GeForce RTX 3060</li>" +
            "<li><strong>DirectX:</strong> Version 12</li>" +
            "<li><strong>Storage:</strong> 70 GB available space</li>" +
            "</ul>";

        Dictionary<string, string> parsed = GameInfoDownloadService.ParseSteamRequirements(rawHtml);

        Assert.Equal("Intel Core i5-8400 / AMD Ryzen 5 2600", parsed["CPU"]);
        Assert.Equal("NVIDIA GeForce RTX 3060", parsed["GPU"]);
        Assert.Equal("16 GB RAM", parsed["RAM"]);
        Assert.Equal("70 GB available space", parsed["Storage"]);

        string gamesRoot = Path.Combine(_testRoot, "EmptyArrayReq");
        string gameDir = Path.Combine(gamesRoot, "Hollow Knight");
        _ = Directory.CreateDirectory(gameDir);

        AppSettings steamOnly = new()
        {
            UseSteamMetadataSource = true,
            UseCheapSharkMetadataSource = false,
            UseGogMetadataSource = false,
            UsePcGamingWikiMetadataSource = false,
            UseWikipediaMetadataSource = false,
            UseOpenCriticMetadataSource = false,
            UseLutrisMetadataSource = false,
            UseGameSystemRequirementsMetadataSource = false
        };

        using GameInfoDownloadService service = CreateService((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("SearchApps", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""[{"appid":"367520","name":"Hollow Knight"}]""")
                });
            }

            if (url.Contains("appdetails?appids=367520", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"367520":{"success":true,"data":{"pc_requirements":[],"genres":[{"description":"Indie"}]}}}""")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }, steamOnly);

        await service.DownloadGameInfoAsync([gamesRoot], overwriteExistingCovers: false, cancellationToken: CancellationToken.None);

        Assert.False(File.Exists(GameMetadataStorage.GetRequirementsPath(gameDir, MetadataRoot)));
        Assert.True(File.Exists(GameMetadataStorage.GetCategoriesPath(gameDir, MetadataRoot)));
    }

    [Fact]
    public async Task DownloadGameInfo_DeduplicatesSteamCalls_SkipsExcludedFolders_AndBatchesNegativeCacheWrites()
    {
        string gamesRoot = Path.Combine(_testRoot, "DedupeBatch");
        string validGameDir = Path.Combine(gamesRoot, "Hollow Knight");
        string missOneDir = Path.Combine(gamesRoot, "ZyxUnknownOne");
        string missTwoDir = Path.Combine(gamesRoot, "ZyxUnknownTwo");
        string recycleDir = Path.Combine(gamesRoot, "$RECYCLE.BIN");
        string sysVolDir = Path.Combine(gamesRoot, "System Volume Information");
        _ = Directory.CreateDirectory(validGameDir);
        _ = Directory.CreateDirectory(missOneDir);
        _ = Directory.CreateDirectory(missTwoDir);
        _ = Directory.CreateDirectory(recycleDir);
        _ = Directory.CreateDirectory(sysVolDir);

        int searchAppsCallsForHollow = 0;
        int appDetailsCallsForHollow = 0;
        ConcurrentQueue<string> requestedUrls = new();

        AppSettings steamOnly = new()
        {
            UseSteamMetadataSource = true,
            UseCheapSharkMetadataSource = false,
            UseGogMetadataSource = false,
            UsePcGamingWikiMetadataSource = false,
            UseWikipediaMetadataSource = false,
            UseOpenCriticMetadataSource = false,
            UseLutrisMetadataSource = false,
            UseGameSystemRequirementsMetadataSource = false
        };

        using GameInfoDownloadService service = CreateService((req, ct) =>
        {
            _ = ct;
            string url = req.RequestUri!.AbsoluteUri;
            requestedUrls.Enqueue(url);

            if (url.Contains("SearchApps/Hollow", StringComparison.OrdinalIgnoreCase))
            {
                _ = Interlocked.Increment(ref searchAppsCallsForHollow);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""[{"appid":"367520","name":"Hollow Knight"}]""")
                });
            }

            if (url.Contains("appdetails?appids=367520", StringComparison.OrdinalIgnoreCase))
            {
                _ = Interlocked.Increment(ref appDetailsCallsForHollow);
                const string payload = """
                    {"367520":{"success":true,"data":{"genres":[{"description":"Action"}],"pc_requirements":{"minimum":"<strong>Processor:</strong> Core 2 Duo"}}}}
                    """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
            }

            if (url.Contains("steamcdn-a.akamaihd.net/steam/apps/367520/library_600x900_2x.jpg", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(CreateValidJpeg()) });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }, steamOnly, maxParallelism: 1);

        await service.DownloadGameInfoAsync([gamesRoot], overwriteExistingCovers: false, cancellationToken: CancellationToken.None);

        Assert.Equal(1, searchAppsCallsForHollow);
        Assert.Equal(1, appDetailsCallsForHollow);
        Assert.DoesNotContain(requestedUrls, u =>
            u.Contains("RECYCLE", StringComparison.OrdinalIgnoreCase)
            || u.Contains("System%20Volume", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, service.NegativeCacheWriteCount);
    }

    [Fact]
    public async Task DownloadGameInfo_SkipsWritingUncategorizedWhenSteamFailsOverNetwork()
    {
        string gamesRoot = Path.Combine(_testRoot, "NetworkFailCats");
        string gameDir = Path.Combine(gamesRoot, "Hollow Knight");
        _ = Directory.CreateDirectory(gameDir);

        AppSettings steamOnly = new()
        {
            UseSteamMetadataSource = true,
            UseCheapSharkMetadataSource = false,
            UseGogMetadataSource = false,
            UsePcGamingWikiMetadataSource = false,
            UseWikipediaMetadataSource = false,
            UseOpenCriticMetadataSource = false,
            UseLutrisMetadataSource = false,
            UseGameSystemRequirementsMetadataSource = false
        };

        using GameInfoDownloadService service = CreateService((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("SearchApps", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""[{"appid":"367520","name":"Hollow Knight"}]""")
                });
            }

            if (url.Contains("appdetails", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }, steamOnly);

        await service.DownloadGameInfoAsync([gamesRoot], overwriteExistingCovers: false, cancellationToken: CancellationToken.None);

        Assert.False(File.Exists(GameMetadataStorage.GetCategoriesPath(gameDir, MetadataRoot)));
    }

    private sealed class AsyncStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}

