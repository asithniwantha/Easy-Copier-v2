using EasyCopier.Features.Settings.About;
using EasyCopier.Shared.Platform;
using Moq;
using Xunit;

namespace EasyCopier.Tests.Features.Settings;

public sealed class AboutViewModelTests
{
    [Fact]
    public async Task Commands_OpenExpectedLinksAndCopyVersionInfo_WithAutoReset()
    {
        Mock<IProcessService> processMock = new();
        Mock<IClipboardService> clipboardMock = new();

        using AboutViewModel vm = new(processMock.Object, clipboardMock.Object)
        {
            CopyResetDelay = TimeSpan.FromMilliseconds(35)
        };

        vm.OpenGitHubRepoCommand.Execute(null);
        vm.OpenGitHubIssuesCommand.Execute(null);

        TaskCompletionSource resetTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AboutViewModel.IsCopied) && !vm.IsCopied)
            {
                _ = resetTcs.TrySetResult();
            }
        };

        vm.CopyVersionInfoCommand.Execute(null);

        processMock.Verify(p => p.OpenInExplorer("https://github.com/asithniwantha/Easy-Copier-v2"), Times.Once);
        processMock.Verify(p => p.OpenInExplorer("https://github.com/asithniwantha/Easy-Copier-v2/issues"), Times.Once);
        clipboardMock.Verify(c => c.SetText(It.Is<string>(s => s.Contains("Easy Copier v", StringComparison.Ordinal))), Times.Once);
        Assert.True(vm.IsCopied);
        Assert.Equal("Copied!", vm.CopyButtonText);
        Assert.Equal("Asith Niwantha", vm.DeveloperInfo);
        Assert.False(string.IsNullOrWhiteSpace(vm.AppVersion));

        await resetTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(vm.IsCopied);
        Assert.Equal("Copy Version Details", vm.CopyButtonText);
    }
}

