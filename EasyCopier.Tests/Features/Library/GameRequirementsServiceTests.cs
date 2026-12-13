using EasyCopier.Features.Library.Metadata;
using EasyCopier.Features.Library.Scanning;
using Moq;
using Xunit;

namespace EasyCopier.Tests.Features.Library;

public sealed class GameRequirementsServiceTests
{
    [Fact]
    public async Task GetFormattedRequirementsAsync_HandlesEmptyPathAndFormatsText()
    {
        Mock<ISourceLibraryService> sourceLibraryMock = new();
        sourceLibraryMock
            .Setup(s => s.GetSystemRequirementsAsync(@"D:\Games\Hades"))
            .ReturnsAsync("OS: Windows 10 Processor: Dual Core Graphics: 2GB Memory: 4 GB RAM");

        GameRequirementsService service = new(sourceLibraryMock.Object);

        Assert.Equal(string.Empty, await service.GetFormattedRequirementsAsync(string.Empty));
        sourceLibraryMock.Verify(s => s.GetSystemRequirementsAsync(It.IsAny<string>()), Times.Never);

        string formatted = await service.GetFormattedRequirementsAsync(@"D:\Games\Hades");
        Assert.Contains("CPU: Dual Core", formatted, StringComparison.Ordinal);
        Assert.Contains("GPU: 2GB", formatted, StringComparison.Ordinal);
        Assert.Contains("\n", formatted, StringComparison.Ordinal);
    }
}

