using System.Net;
using System.Text;
using EasyCopier.Features.Library.Metadata;
using EasyCopier.Features.Library.Scanning;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EasyCopier.Tests.Features.Library;

public sealed class CoverDownloadTests : IDisposable
{
    private readonly string _testRoot;
    private readonly string _gamesRoot;
    private readonly string _gameFolder;
    private readonly string _metadataRoot;
    private readonly List<HttpClient> _clients = [];

    public CoverDownloadTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), $"EasyCopierCoverTest_{Guid.NewGuid():N}");
        _gamesRoot = Path.Combine(_testRoot, "Games");
        _gameFolder = Path.Combine(_gamesRoot, "Portal");
        _metadataRoot = Path.Combine(_testRoot, "metadata");
        _ = Directory.CreateDirectory(_gameFolder);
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

    private string CoverPath => GameMetadataStorage.GetCoverPath(_gameFolder, _metadataRoot);

    private string LegacyCoverPath => Path.Combine(_gameFolder, "cover.jpg");

    private static byte[] CreateJpeg(byte fill)
    {
        byte[] bytes = new byte[2500];
        Array.Fill(bytes, fill);
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        bytes[2] = 0xFF;
        return bytes;
    }

    private static HttpResponseMessage SteamSearchResponse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("[{\"name\":\"Portal\",\"appid\":\"400\"}]", Encoding.UTF8, "application/json")
    };

    private GameInfoDownloadService CreateService(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        #pragma warning disable CA2000 // The client owns the handler and is disposed in Dispose().
        HttpClient client = new(new StubHandler(responder));
#pragma warning restore CA2000
        _clients.Add(client);
        return new GameInfoDownloadService(NullLogger<GameInfoDownloadService>.Instance, client, _metadataRoot);
    }

    [Fact]
    public async Task DownloadCover_RetriesTransientFailureThenSavesCover()
    {
        byte[] jpeg = CreateJpeg(1);
        int imageAttempts = 0;
        using GameInfoDownloadService service = CreateService(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("SearchApps", StringComparison.Ordinal))
            {
                return SteamSearchResponse();
            }

            if (url.EndsWith("/400/library_600x900_2x.jpg", StringComparison.Ordinal))
            {
                return Interlocked.Increment(ref imageAttempts) == 1
                    ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jpeg) };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        bool result = await service.DownloadCoverForGameAsync(_gameFolder, overwrite: true, CancellationToken.None);

        Assert.True(result);
        Assert.Equal(2, imageAttempts);
        Assert.Equal(jpeg, await File.ReadAllBytesAsync(CoverPath, CancellationToken.None));
        Assert.False(File.Exists(CoverPath + ".tmp"));
        Assert.False(File.Exists(LegacyCoverPath));
    }

    [Fact]
    public async Task DownloadCover_OverwriteReplacesExistingCover()
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(CoverPath)!);
        await File.WriteAllBytesAsync(CoverPath, CreateJpeg(1), CancellationToken.None);
        byte[] newJpeg = CreateJpeg(2);
        using GameInfoDownloadService service = CreateService(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("SearchApps", StringComparison.Ordinal))
            {
                return SteamSearchResponse();
            }

            return url.EndsWith("/400/library_600x900_2x.jpg", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(newJpeg) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        bool result = await service.DownloadCoverForGameAsync(_gameFolder, overwrite: true, CancellationToken.None);

        Assert.True(result);
        Assert.Equal(newJpeg, await File.ReadAllBytesAsync(CoverPath, CancellationToken.None));
        Assert.False(File.Exists(LegacyCoverPath));
    }

    [Fact]
    public async Task DownloadCover_FailedRefreshKeepsExistingCover()
    {
        byte[] original = CreateJpeg(1);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(CoverPath)!);
        await File.WriteAllBytesAsync(CoverPath, original, CancellationToken.None);
        using GameInfoDownloadService service = CreateService(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        bool result = await service.DownloadCoverForGameAsync(_gameFolder, overwrite: true, CancellationToken.None);

        Assert.True(result);
        Assert.Equal(original, await File.ReadAllBytesAsync(CoverPath, CancellationToken.None));
    }

    [Fact]
    public async Task DownloadCover_MigratesLegacySourceCoverOutOfSourceFolder()
    {
        byte[] legacyJpeg = CreateJpeg(7);
        await File.WriteAllBytesAsync(LegacyCoverPath, legacyJpeg, CancellationToken.None);
        using GameInfoDownloadService service = CreateService(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        bool result = await service.DownloadCoverForGameAsync(_gameFolder, overwrite: false, CancellationToken.None);

        Assert.True(result);
        Assert.True(File.Exists(CoverPath));
        Assert.Equal(legacyJpeg, await File.ReadAllBytesAsync(CoverPath, CancellationToken.None));
        Assert.False(File.Exists(LegacyCoverPath));
    }

    [Fact]
    public async Task DownloadCover_RejectsOversizedImages()
    {
        using GameInfoDownloadService service = CreateService(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("SearchApps", StringComparison.Ordinal))
            {
                return SteamSearchResponse();
            }

            if (!url.Contains("steam", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new ByteArrayContent(CreateJpeg(1)) };
            response.Content.Headers.ContentLength = 50L * 1024 * 1024;
            return response;
        });

        bool result = await service.DownloadCoverForGameAsync(_gameFolder, overwrite: true, CancellationToken.None);

        Assert.False(result);
        Assert.False(File.Exists(CoverPath));
    }

    [Fact]
    public async Task DownloadGameInfo_StoresRequirementsAndCategoriesInCentralCacheNotSourceFolder()
    {
        byte[] jpeg = CreateJpeg(3);
        using GameInfoDownloadService service = CreateService(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("SearchApps", StringComparison.Ordinal))
            {
                return SteamSearchResponse();
            }

            if (url.Contains("appdetails", StringComparison.Ordinal))
            {
                const string json = """
                    {"400":{"success":true,"data":{"pc_requirements":{"minimum":"<b>Processor:</b> Dual Core 2.0 GHz<br><b>Memory:</b> 2 GB RAM"},"genres":[{"description":"Puzzle"}]}}}
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }

            if (url.EndsWith("/400/library_600x900_2x.jpg", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jpeg) };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        await service.DownloadGameInfoAsync([_gamesRoot], overwriteExistingCovers: true, cancellationToken: CancellationToken.None);

        string centralCover = GameMetadataStorage.GetCoverPath(_gameFolder, _metadataRoot);
        string centralReqs = GameMetadataStorage.GetRequirementsPath(_gameFolder, _metadataRoot);
        string centralCats = GameMetadataStorage.GetCategoriesPath(_gameFolder, _metadataRoot);

        Assert.True(File.Exists(centralCover));
        Assert.True(File.Exists(centralReqs));
        Assert.True(File.Exists(centralCats));

        Assert.False(File.Exists(Path.Combine(_gameFolder, "cover.jpg")));
        Assert.False(File.Exists(Path.Combine(_gameFolder, "system_requirements.txt")));
        Assert.False(File.Exists(Path.Combine(_gameFolder, "categories.txt")));

        Assert.Contains("Dual Core 2.0 GHz", await File.ReadAllTextAsync(centralReqs), StringComparison.Ordinal);
        Assert.Contains("Puzzle", await File.ReadAllTextAsync(centralCats), StringComparison.Ordinal);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
