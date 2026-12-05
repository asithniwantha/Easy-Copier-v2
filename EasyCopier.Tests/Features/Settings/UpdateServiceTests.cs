using System.ComponentModel;
using EasyCopier.Features.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Velopack.Exceptions;
using Xunit;

namespace EasyCopier.Tests.Features.Settings;

public sealed class UpdateServiceTests
{
    [Fact]
    public async Task CheckForUpdatesAsync_WhenNotInstalledOrNullClient_ReturnsFalseWithoutCallingCheck()
    {
        UpdateService uninitializedService = new(NullLogger<UpdateService>.Instance, updateClient: null);
        Assert.False(await uninitializedService.CheckForUpdatesAsync());

        FakeUpdateClient client = new() { IsInstalled = false };
        UpdateService uninstalledService = new(NullLogger<UpdateService>.Instance, client);

        Assert.False(await uninstalledService.CheckForUpdatesAsync());
        Assert.Equal(0, client.CheckCallCount);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_HandlesAvailableNoUpdateAndTransientErrors()
    {
        Queue<Func<UpdateCheckMatch?>> outcomes = new();
        outcomes.Enqueue(() => new UpdateCheckMatch("2.1.0"));
        outcomes.Enqueue(() => null);
        outcomes.Enqueue(() => throw new HttpRequestException("offline"));

        FakeUpdateClient client = new()
        {
            IsInstalled = true,
            CurrentVersion = "2.0.0",
            OnCheck = () => outcomes.Dequeue().Invoke()
        };

        UpdateService service = new(NullLogger<UpdateService>.Instance, client);

        Assert.True(await service.CheckForUpdatesAsync());
        Assert.False(await service.CheckForUpdatesAsync());
        Assert.False(await service.CheckForUpdatesAsync());
        Assert.Equal(3, client.CheckCallCount);
    }

    [Fact]
    public async Task DownloadUpdateAsync_WhenNoPendingUpdate_ReturnsFailure()
    {
        FakeUpdateClient client = new() { IsInstalled = true };
        UpdateService service = new(NullLogger<UpdateService>.Instance, client);

        UpdateDownloadResult result = await service.DownloadUpdateAsync();

        Assert.False(result.Succeeded);
        Assert.Contains("No update", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DownloadUpdateAsync_ReportsProgressAndHandlesChecksumAndNetworkErrors()
    {
        FakeUpdateClient client = new()
        {
            IsInstalled = true,
            CurrentVersion = "2.0.0",
            OnCheck = () => new UpdateCheckMatch("2.2.0")
        };

        UpdateService service = new(NullLogger<UpdateService>.Instance, client);
        Assert.True(await service.CheckForUpdatesAsync());

        client.OnDownload = (_, progress) =>
        {
            progress?.Invoke(25);
            progress?.Invoke(100);
        };

        List<int> reported = [];
        UpdateDownloadResult successResult = await service.DownloadUpdateAsync(new Progress<int>(p => reported.Add(p)));

        Assert.True(successResult.Succeeded);
        Assert.Null(successResult.ErrorMessage);

        client.OnDownload = (_, _) => throw new ChecksumFailedException("bad-sha256");
        UpdateDownloadResult checksumResult = await service.DownloadUpdateAsync();
        Assert.False(checksumResult.Succeeded);
        Assert.Contains("integrity check", checksumResult.ErrorMessage, StringComparison.Ordinal);

        client.OnDownload = (_, _) => throw new HttpRequestException("timeout");
        UpdateDownloadResult networkResult = await service.DownloadUpdateAsync();
        Assert.False(networkResult.Succeeded);
        Assert.Contains("Check your connection", networkResult.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RestartAndApplyUpdate_AppliesPendingUpdateAndCatchesWin32Exceptions()
    {
        FakeUpdateClient client = new()
        {
            IsInstalled = true,
            OnCheck = () => new UpdateCheckMatch("2.3.0")
        };

        UpdateService service = new(NullLogger<UpdateService>.Instance, client);
        service.RestartAndApplyUpdate();
        Assert.Empty(client.AppliedVersions);

        Assert.True(await service.CheckForUpdatesAsync());
        service.RestartAndApplyUpdate();
        Assert.Equal(["2.3.0"], client.AppliedVersions);

        client.ApplyException = new Win32Exception("UAC cancelled");
        service.RestartAndApplyUpdate();
    }

    private sealed class FakeUpdateClient : IUpdateClient
    {
        public bool IsInstalled { get; set; }

        public string? CurrentVersion { get; set; }

        public int CheckCallCount { get; private set; }

        public List<string> AppliedVersions { get; } = [];

        public Func<UpdateCheckMatch?>? OnCheck { get; set; }

        public Action<UpdateCheckMatch, Action<int>?>? OnDownload { get; set; }

        public Exception? ApplyException { get; set; }

        public Task<UpdateCheckMatch?> CheckForUpdatesAsync()
        {
            CheckCallCount++;
            return Task.FromResult(OnCheck?.Invoke());
        }

        public Task DownloadUpdatesAsync(UpdateCheckMatch update, Action<int>? progress, CancellationToken cancellationToken)
        {
            OnDownload?.Invoke(update, progress);
            return Task.CompletedTask;
        }

        public void ApplyUpdatesAndRestart(UpdateCheckMatch update)
        {
            if (ApplyException is not null)
            {
                throw ApplyException;
            }

            AppliedVersions.Add(update.TargetVersion);
        }
    }
}
