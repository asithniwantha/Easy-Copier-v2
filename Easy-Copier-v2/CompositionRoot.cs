using EasyCopier.Features.History;
using EasyCopier.Features.Library;
using EasyCopier.Features.OsImageLauncher;
using EasyCopier.Features.Settings;
using EasyCopier.Features.Shell;
using EasyCopier.Features.SmartAdder;
using EasyCopier.Features.TransferQueue;
using EasyCopier.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace EasyCopier;

/// <summary>
/// Configures the application's dependency injection container across shared foundation and feature slices.
/// </summary>
public static class CompositionRoot
{
    public static IServiceProvider ConfigureServices()
    {
        return CreateServiceCollection().BuildServiceProvider();
    }

    internal static ServiceCollection CreateServiceCollection()
    {
        var services = new ServiceCollection();

        services.AddSharedFoundation();
        services.AddShellSlice();
        services.AddSmartAdderSlice();
        services.AddSettingsSlice();
        services.AddOsImageLauncherSlice();
        services.AddTransferQueueSlice();
        services.AddLibrarySlice();
        services.AddHistorySlice();

        return services;
    }
}
