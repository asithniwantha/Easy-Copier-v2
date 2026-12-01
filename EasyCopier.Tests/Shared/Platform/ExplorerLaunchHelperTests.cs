using System.Diagnostics;
using EasyCopier.Shared.Platform;
using Xunit;

namespace EasyCopier.Tests.Shared.Platform;

public sealed class ExplorerLaunchHelperTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"EasyCopierExplorerTest_{Guid.NewGuid():N}");

    public ExplorerLaunchHelperTests()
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

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void BuildOpenInExplorerStartInfo_ReturnsNullForBlankPaths(string? path)
    {
        ProcessStartInfo? info = ExplorerLaunchHelper.BuildOpenInExplorerStartInfo(path);
        Assert.Null(info);
    }

    [Fact]
    public void BuildOpenInExplorerStartInfo_QuotesFilePathWithSelectFlag()
    {
        string folderWithSpaces = Path.Combine(_tempRoot, "OS Images");
        _ = Directory.CreateDirectory(folderWithSpaces);
        string filePath = Path.Combine(folderWithSpaces, "Windows 11 x64.iso");
        File.WriteAllText(filePath, "iso");

        ProcessStartInfo? info = ExplorerLaunchHelper.BuildOpenInExplorerStartInfo(filePath);

        Assert.NotNull(info);
        Assert.Equal("explorer.exe", info.FileName);
        Assert.Equal($"/select,\"{filePath}\"", info.Arguments);
        Assert.True(info.UseShellExecute);
    }

    [Fact]
    public void BuildOpenInExplorerStartInfo_OpensDirectoryDirectlyWithShellExecute()
    {
        string folderWithSpaces = Path.Combine(_tempRoot, "My Games");
        _ = Directory.CreateDirectory(folderWithSpaces);

        ProcessStartInfo? info = ExplorerLaunchHelper.BuildOpenInExplorerStartInfo($"  {folderWithSpaces}  ");

        Assert.NotNull(info);
        Assert.Equal(folderWithSpaces, info.FileName);
        Assert.Equal(string.Empty, info.Arguments);
        Assert.True(info.UseShellExecute);
    }

    [Fact]
    public void BuildOpenInExplorerStartInfo_OpensHttpUrlDirectly()
    {
        const string url = "https://github.com/asithniwantha/Easy-Copier-v2";

        ProcessStartInfo? info = ExplorerLaunchHelper.BuildOpenInExplorerStartInfo(url);

        Assert.NotNull(info);
        Assert.Equal(url, info.FileName);
        Assert.Equal(string.Empty, info.Arguments);
        Assert.True(info.UseShellExecute);
    }
}

