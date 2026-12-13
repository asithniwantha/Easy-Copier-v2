using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.History;
using EasyCopier.Features.Library;
using EasyCopier.Features.Library.Details;
using EasyCopier.Features.OsImageLauncher;
using EasyCopier.Features.Settings;
using EasyCopier.Features.Shell;
using EasyCopier.Features.SmartAdder;
using EasyCopier.Features.TransferQueue;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Platform;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EasyCopier.Tests.Shared;

public sealed class CompositionRootTests
{
    [Fact]
    public void ConfigureServices_ResolvesCoreServicesAndViewModels()
    {
        IServiceProvider provider = CompositionRoot.ConfigureServices();
        try
        {
            using IServiceScope scope = provider.CreateScope();
            IServiceProvider sp = scope.ServiceProvider;

            Assert.NotNull(sp.GetRequiredService<ISettingsService>());
            Assert.NotNull(sp.GetRequiredService<IMessenger>());
            Assert.NotNull(sp.GetRequiredService<ILocalizationService>());
            Assert.NotNull(sp.GetRequiredService<IClipboardService>());
            Assert.NotNull(sp.GetRequiredService<ILibraryCatalogService>());
            Assert.NotNull(sp.GetRequiredService<ITransferQueueService>());
            Assert.NotNull(sp.GetRequiredService<ICopyHistoryService>());
            Assert.NotNull(sp.GetRequiredService<IBatchNotificationService>());
            Assert.NotNull(sp.GetRequiredService<ShellViewModel>());
            Assert.NotNull(sp.GetRequiredService<SmartAdderViewModel>());
            Assert.NotNull(sp.GetRequiredService<HistoryViewModel>());
            Assert.NotNull(sp.GetRequiredService<SettingsViewModel>());
            Assert.NotNull(sp.GetRequiredService<GameDetailsViewModel>());
            Assert.NotNull(sp.GetRequiredService<VideoDetailsViewModel>());
            Assert.NotNull(sp.GetRequiredService<OsImageDetailsViewModel>());
        }
        finally
        {
            if (provider is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }
}

