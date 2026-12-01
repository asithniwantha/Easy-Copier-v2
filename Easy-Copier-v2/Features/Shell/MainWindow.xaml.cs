using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Interop;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Platform;
using Microsoft.Extensions.Logging;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace EasyCopier.Features.Shell;

/// <summary>
/// Primary top-level application window hosting <see cref="MainPage"/> and managing system tray minimize-on-close behavior.
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly ISystemTrayService _systemTrayService;
    private readonly ITransferActivityMonitor _transferActivityMonitor;
    private readonly ISettingsService _settingsService;
    private readonly IDialogService _dialogService;
    private readonly ILogger<MainWindow> _logger;
    private readonly IMessenger? _messenger;
    private bool? _cachedMinimizeToTrayOnClose;
    private bool _exitConfirmed;
    private bool _exitPromptOpen;

    /// <summary>
    /// Initializes a new instance of the <see cref="MainWindow"/> class.
    /// </summary>
    public MainWindow(
        ShellViewModel viewModel,
        ISystemTrayService systemTrayService,
        ITransferActivityMonitor transferActivityMonitor,
        ISettingsService settingsService,
        IDialogService dialogService,
        ILogger<MainWindow> logger,
        IMessenger? messenger = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _systemTrayService = systemTrayService ?? throw new ArgumentNullException(nameof(systemTrayService));
        _transferActivityMonitor = transferActivityMonitor ?? throw new ArgumentNullException(nameof(transferActivityMonitor));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _messenger = messenger;

        _messenger?.Register<MainWindow, SettingsChangedMessage>(
            this,
            static (recipient, message) =>
            {
                _ = recipient.RefreshMinimizeToTrayPreferenceAsync();
            });

        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        NativeWindowHelper.InitializeWindow(this, 1400, 900);
        NativeWindowHelper.SetMinimumSize(this, 960, 640);
        MaximizeWindow();

        _systemTrayService.Initialize(this);
        ConfigureWindowLifecycle();
        _ = RefreshMinimizeToTrayPreferenceAsync();

        _ = RootFrame.Navigate(typeof(MainPage), viewModel);
    }

    private void MaximizeWindow()
    {
        nint hwnd = WindowNative.GetWindowHandle(this);
        WindowId windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        AppWindow appWindow = AppWindow.GetFromWindowId(windowId);

        if (appWindow?.Presenter is OverlappedPresenter presenter)
        {
            presenter.Maximize();
        }
    }

    private void ConfigureWindowLifecycle()
    {
        nint hwnd = WindowNative.GetWindowHandle(this);
        WindowId windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        AppWindow appWindow = AppWindow.GetFromWindowId(windowId);

        _systemTrayService.ExitRequested += (_, _) => _ = ConfirmExitAsync(allowMinimize: false);

        Closed += (_, _) => _messenger?.UnregisterAll(this);

        appWindow?.Closing += (sender, args) =>
            {
                if (_exitConfirmed || !_transferActivityMonitor.HasActiveTransfers)
                {
                    _systemTrayService.RemoveTrayIcon();
                    return;
                }

                args.Cancel = true;
                bool minimizeToTray = _cachedMinimizeToTrayOnClose ?? _settingsService.LoadSettingsSync().MinimizeToTrayOnClose;
                if (minimizeToTray)
                {
                    _systemTrayService.MinimizeToTray();
                    return;
                }

                _ = ConfirmExitAsync(allowMinimize: true);
            };
    }

    private async Task RefreshMinimizeToTrayPreferenceAsync()
    {
        try
        {
            AppSettings settings = await _settingsService.LoadSettingsAsync().ConfigureAwait(false);
            _cachedMinimizeToTrayOnClose = settings.MinimizeToTrayOnClose;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Failed to pre-warm MinimizeToTrayOnClose setting.");
        }
    }

    private async Task ConfirmExitAsync(bool allowMinimize)
    {
        if (_exitPromptOpen)
        {
            return;
        }

        _exitPromptOpen = true;
        try
        {
            int count = _transferActivityMonitor.ActiveTransferCount;
            string message = $"{count} transfer(s) are still queued or running. Exiting now cancels them and removes any partial copies.";
            DialogOutcome outcome = await _dialogService.ShowCustomContentDialogAsync(
                "Transfers in progress",
                message,
                "Cancel transfers and exit",
                allowMinimize ? "Minimize to tray" : null,
                "Keep running");

            if (outcome == DialogOutcome.Primary)
            {
                _transferActivityMonitor.CancelAllActiveTransfers();
                await WaitForTransfersToStopAsync(TimeSpan.FromSeconds(10));
                _exitConfirmed = true;
                Close();
            }
            else if (outcome == DialogOutcome.Secondary)
            {
                _systemTrayService.MinimizeToTray();
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            _logger.LogError(ex, "The exit confirmation failed; keeping the application open.");
        }
        finally
        {
            _exitPromptOpen = false;
        }
    }

    // Gives workers time to clean up partial copies before the process goes away.
    private async Task WaitForTransfersToStopAsync(TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (_transferActivityMonitor.HasActiveTransfers && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
        }
    }
}
