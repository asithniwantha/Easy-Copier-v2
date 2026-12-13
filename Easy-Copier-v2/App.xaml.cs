using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.History;
using EasyCopier.Features.Shell;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Features.SmartAdder;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Persistence;
using EasyCopier.Shared.Platform;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppNotifications;
using Serilog;

namespace EasyCopier;

/// <summary>
/// Provides application-specific startup, unhandled exception capture, notification registration, and DI lifecycle management.
/// </summary>
public partial class App : Application
{
    private Window? _window;
    private IServiceProvider? _serviceProvider;
    private bool _servicesDisposed;
    private bool _notificationsRegistered;
    private int _errorDialogOpen;

    /// <summary>Gets the current <see cref="App"/> instance.</summary>
    public static new App Current => (App)Application.Current;

    /// <summary>Gets the primary application <see cref="Window"/> instance.</summary>
    public Window? MainWindow { get; private set; }

    /// <summary>Gets the configured dependency injection <see cref="IServiceProvider"/>.</summary>
    public IServiceProvider Services => _serviceProvider ?? throw new InvalidOperationException("Services not initialized");

    /// <summary>
    /// Initializes the singleton application object, configures DI services, and wires global exception handlers.
    /// </summary>
    public App()
    {
        InitializeComponent();
        _serviceProvider = CompositionRoot.ConfigureServices();

        UnhandledException += App_UnhandledException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
    }

    private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        if (_serviceProvider is not null)
        {
            ILogger<App> logger = _serviceProvider.GetRequiredService<ILogger<App>>();
            logger.LogCritical(e.Exception, "A fatal XAML exception occurred.");
        }

        // Corrupted-state style failures cannot be recovered from; let the process terminate so state is not silently damaged.
        if (e.Exception is OutOfMemoryException or AccessViolationException or InvalidProgramException or BadImageFormatException)
        {
            return;
        }

        e.Handled = true;
        _ = ReportUnexpectedErrorAsync(e.Exception);
    }

    private async Task ReportUnexpectedErrorAsync(Exception exception)
    {
        if (Interlocked.Exchange(ref _errorDialogOpen, 1) != 0 || _serviceProvider is null)
        {
            return;
        }

        try
        {
            IDialogService dialogService = _serviceProvider.GetRequiredService<IDialogService>();
            DialogOutcome outcome = await dialogService.ShowCustomContentDialogAsync(
                "Something went wrong",
                $"Easy Copier hit an unexpected error and kept running, but some actions may not have completed.\n\n{exception.GetType().Name}: {exception.Message}",
                "Open log folder",
                null,
                "Close");

            if (outcome == DialogOutcome.Primary)
            {
                string logFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "EasyCopier",
                    "Logs");
                if (Directory.Exists(logFolder))
                {
                    _serviceProvider.GetRequiredService<IProcessService>().OpenInExplorer(logFolder);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or ObjectDisposedException or IOException)
        {
            System.Diagnostics.Trace.TraceError("Could not show the unexpected-error dialog: {0}", ex);
        }
        finally
        {
            _ = Interlocked.Exchange(ref _errorDialogOpen, 0);
        }
    }

    private void CurrentDomain_UnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        if (_serviceProvider is not null && e.ExceptionObject is Exception ex)
        {
            ILogger<App> logger = _serviceProvider.GetRequiredService<ILogger<App>>();
            logger.LogCritical(ex, "A fatal application domain exception occurred.");
        }
    }

    private void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        if (e.Exception.InnerExceptions.Any(ex => ex is TaskCanceledException or OperationCanceledException))
        {
            e.SetObserved();
            return;
        }

        if (_serviceProvider is not null)
        {
            ILogger<App> logger = _serviceProvider.GetRequiredService<ILogger<App>>();
            logger.LogWarning(e.Exception, "An unobserved task exception occurred.");
        }

        e.SetObserved();
    }

    /// <summary>Invoked when the application is launched.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Top-level async void OnLaunched startup boundary logs fatal errors instead of letting them escape and crash the process.")]
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        ILogger<App>? logger = null;
        try
        {
            logger = Services.GetRequiredService<ILogger<App>>();

            bool isToastSupported = AppNotificationManager.IsSupported();
            if (isToastSupported)
            {
                logger.LogInformation("AppNotificationManager is supported. Registering...");
                try
                {
                    AppNotificationManager.Default.NotificationInvoked += AppNotificationManager_NotificationInvoked;
                    AppNotificationManager.Default.Register();
                    _notificationsRegistered = true;
                }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException or PlatformNotSupportedException or IOException)
                {
                    logger.LogWarning(ex, "Failed to register AppNotificationManager during startup.");
                }
            }
            else
            {
                logger.LogWarning("AppNotificationManager.IsSupported() returned false. Toast notifications will not be displayed.");
            }

            logger.LogInformation("Easy Copier application starting up.");

            IFlyoutService flyoutService = Services.GetRequiredService<IFlyoutService>();
            FlyoutHelper.Initialize(flyoutService);

            ISettingsService settingsService = Services.GetRequiredService<ISettingsService>();
            GameSizeToPriceConverter.UpdatePricingSnapshot(settingsService.LoadSettingsSync());
            IMessenger messenger = Services.GetRequiredService<IMessenger>();
            IDispatcherService dispatcher = Services.GetRequiredService<IDispatcherService>();
            messenger.Register<App, SettingsChangedMessage>(this, (_, _) =>
            {
                AppSettings updated = settingsService.LoadSettingsSync();
                _ = dispatcher.TryEnqueue(() => GameSizeToPriceConverter.UpdatePricingSnapshot(updated));
            });

            ShellViewModel shellViewModel = Services.GetRequiredService<ShellViewModel>();
            if (!isToastSupported || !_notificationsRegistered)
            {
                shellViewModel.ShowGlobalNotification(
                    "Desktop Notifications Disabled",
                    "Windows desktop toast notifications are unavailable (running elevated or missing Windows App SDK components). In-app notifications will be used instead.",
                    isSuccess: false);
            }

            ISystemTrayService systemTrayService = Services.GetRequiredService<ISystemTrayService>();

            ICopyHistoryService copyHistoryService = Services.GetRequiredService<ICopyHistoryService>();
            ISmartAdderHistoryService smartAdderHistoryService = Services.GetRequiredService<ISmartAdderHistoryService>();

            // Database schema setup runs in the background so the main window appears without waiting on SQLite I/O.
            Task historyInitialization = InitializeHistoryDatabasesAsync(copyHistoryService, smartAdderHistoryService);

            _window = Services.GetRequiredService<MainWindow>();
            MainWindow = _window;

            EventHandler secondInstanceHandler = (_, _) => systemTrayService.RestoreMainWindow();
            Program.SecondInstanceActivated += secondInstanceHandler;

            _window.Closed += (_, _) =>
            {
                logger.LogInformation("Easy Copier application shutting down.");
                Program.SecondInstanceActivated -= secondInstanceHandler;
                messenger.UnregisterAll(this);
                systemTrayService.Dispose();

                if (_notificationsRegistered && AppNotificationManager.IsSupported())
                {
                    AppNotificationManager.Default.Unregister();
                    AppNotificationManager.Default.NotificationInvoked -= AppNotificationManager_NotificationInvoked;
                    _notificationsRegistered = false;
                }

                DisposeServices();
            };

            _window.Activate();

            try
            {
                await historyInitialization;
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                logger.LogError(ex, "History database initialization failed; copy history will be unavailable this session.");
                shellViewModel.ShowGlobalNotification(
                    "History Unavailable",
                    "The history database could not be opened, so copy history will not be saved this session. See the log for details.",
                    isSuccess: false);
            }
        }
        catch (Exception ex)
        {
            if (logger is not null)
            {
                logger.LogCritical(ex, "Fatal error occurred during application startup sequence.");
            }
            else
            {
                System.Diagnostics.Trace.TraceError("Fatal error during OnLaunched before logger was acquired: {0}", ex);
            }
        }
    }

    private static async Task InitializeHistoryDatabasesAsync(
        ICopyHistoryService copyHistoryService,
        ISmartAdderHistoryService smartAdderHistoryService)
    {
        // Sequential on purpose: both services share the same SQLite file.
        await copyHistoryService.InitializeAsync().ConfigureAwait(false);
        await smartAdderHistoryService.InitializeAsync().ConfigureAwait(false);
    }

    private void AppNotificationManager_NotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        if (_serviceProvider is null)
        {
            return;
        }

        ILogger<App> logger = _serviceProvider.GetRequiredService<ILogger<App>>();
        logger.LogInformation("App notification invoked: {Arguments}", args.Argument);

        if (!args.Arguments.TryGetValue("action", out string? action))
        {
            return;
        }

        switch (action)
        {
            case "openDrive" when args.Arguments.TryGetValue("drive", out string? driveLetter) && !string.IsNullOrWhiteSpace(driveLetter):
                _serviceProvider.GetRequiredService<IProcessService>().OpenInExplorer($"{driveLetter.Trim().TrimEnd('\\')}\\");
                break;

            case "viewHistory":
                _ = _serviceProvider.GetRequiredService<IDispatcherService>().TryEnqueue(() =>
                    _serviceProvider.GetRequiredService<IWindowService>().ShowWindow(AppWindowKind.History));
                break;

            case "retryFailed":
                args.Arguments.TryGetValue("drive", out string? retryDrive);
                _ = _serviceProvider.GetRequiredService<IDispatcherService>().TryEnqueue(() =>
                    _serviceProvider.GetRequiredService<ShellViewModel>().RetryFailedForDrive(retryDrive));
                break;
        }
    }

    /// <summary>Disposes the dependency injection service provider and flushes pending log sinks.</summary>
    public void DisposeServices()
    {
        if (_servicesDisposed)
        {
            return;
        }

        _servicesDisposed = true;
        MainWindow = null;

        if (_serviceProvider is not null)
        {
            _serviceProvider.GetService<IMessenger>()?.UnregisterAll(this);
            _serviceProvider.GetService<ISqliteConnectionFactory>()?.CheckpointWal();
        }

        if (_serviceProvider is IDisposable disposable)
        {
            _serviceProvider = null;
            disposable.Dispose();
        }

        Log.CloseAndFlush();
    }
}
