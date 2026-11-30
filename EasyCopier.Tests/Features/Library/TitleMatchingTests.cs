using System.Net;
using System.Text;
using EasyCopier.Features.Library.Metadata;
using EasyCopier.Features.Library.Scanning;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EasyCopier.Tests.Features.Library;

public sealed class TitleMatchingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"EasyCopierTitleTest_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData("Half-Life", "Half-Life: Alyx")]
    [InlineData("Half-Life: Alyx", "Half-Life")]
    [InlineData("Doom", "Doom Eternal")]
    [InlineData("Tomb Raider", "Rise of the Tomb Raider")]
    [InlineData("Far Cry", "Far Cry Primal")]
    public void ComputeMatchScore_RejectsTitlesThatOnlyExtendTheOther(string target, string candidate)
    {
        Assert.True(GameTitleSanitizer.ComputeMatchScore(target, candidate) < 0.5);
    }

    [Theory]
    [InlineData("Witcher 3", "The Witcher 3: Wild Hunt")]
    [InlineData("The Witcher 3: Wild Hunt - Game of the Year Edition", "The Witcher 3: Wild Hunt")]
    [InlineData("Dark Souls Remastered", "Dark Souls: Prepare to Die Edition")]
    [InlineData("Doom (2016)", "Doom (2016 video game)")]
    [InlineData("Cyberpunk 2077", "Cyberpunk 2077")]
    public void ComputeMatchScore_AcceptsSameGameDespiteEditionsYearsAndSubtitles(string target, string candidate)
    {
        Assert.True(GameTitleSanitizer.ComputeMatchScore(target, candidate) >= 0.55);
    }

    [Theory]
    [InlineData("Doom (2016)", "Doom (1993 video game)")]
    [InlineData("Doom", "Doom (franchise)")]
    [InlineData("Football Manager 2024", "Football Manager 2023")]
    public void ComputeMatchScore_RejectsDifferentYearsAndNonGamePages(string target, string candidate)
    {
        Assert.Equal(0.0, GameTitleSanitizer.ComputeMatchScore(target, candidate));
    }

    [Fact]
    public void ExtractSequelNumber_IgnoresVideoGameQualifierAndNonYearNumbers()
    {
        Assert.Equal(3, GameTitleSanitizer.ExtractSequelNumber("Doom 3 (video game)"));
        Assert.Null(GameTitleSanitizer.ExtractSequelNumber("Cyberpunk 2077"));
    }

    [Fact]
    public async Task DownloadCover_DoesNotUseFirstReleaseCoverForSpinOff()
    {
        string gameFolder = Path.Combine(_root, "Half-Life Alyx");
        _ = Directory.CreateDirectory(gameFolder);
        byte[] jpeg = new byte[2500];
        jpeg[0] = 0xFF;
        jpeg[1] = 0xD8;
        jpeg[2] = 0xFF;

        // Only the first game exists in the catalogue and its images are available.
#pragma warning disable CA2000 // The client owns the handler and is disposed below.
        using HttpClient client = new(new StubHandler(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("SearchApps", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[{\"name\":\"Half-Life\",\"appid\":\"70\"}]", Encoding.UTF8, "application/json")
                };
            }

            return url.Contains("/apps/70/", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jpeg) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
#pragma warning restore CA2000
        using GameInfoDownloadService service = new(NullLogger<GameInfoDownloadService>.Instance, client);

        bool result = await service.DownloadCoverForGameAsync(gameFolder, overwrite: true, CancellationToken.None);

        Assert.False(result);
        Assert.False(File.Exists(Path.Combine(gameFolder, "cover.jpg")));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
