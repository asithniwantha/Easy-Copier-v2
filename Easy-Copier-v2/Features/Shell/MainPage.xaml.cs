using EasyCopier.Features.Shell.Contracts;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;

namespace EasyCopier.Features.Shell;

/// <summary>
/// The main content page housing library tabs, the Action Center queue panel, and SmartAdder overlay.
/// </summary>
public sealed partial class MainPage : Page
{
    /// <summary>Gets the <see cref="ShellViewModel"/> bound to this page.</summary>
    public ShellViewModel ViewModel { get; private set; } = null!;

    /// <summary>Initializes a new instance of the <see cref="MainPage"/> class.</summary>
    public MainPage()
    {
        InitializeComponent();

        // Register Ctrl+, programmatically because comma does not map to a named VirtualKey XAML attribute.
        KeyboardAccelerator settingsAccelerator = new()
        {
            Key = (VirtualKey)188,
            Modifiers = VirtualKeyModifiers.Control
        };
        settingsAccelerator.Invoked += OpenSettingsAccelerator_Invoked;
        KeyboardAccelerators.Add(settingsAccelerator);
    }

    private void GlobalNotification_CloseButtonClick(InfoBar sender, object args)
    {
        if (ViewModel is not null)
        {
            ViewModel.IsGlobalNotificationVisible = false;
        }
    }

    private void FocusSearchAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (LibraryPivot.SelectedItem is PivotItem { Content: ILibraryTabView activeTab })
        {
            activeTab.FocusSearchBox();
            args.Handled = true;
        }
    }

    private void ScanLibraryAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel?.ScanLibraryCommand.CanExecute(null) == true)
        {
            ViewModel.ScanLibraryCommand.Execute(null);
            args.Handled = true;
        }
    }

    private void AddToQueueAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel?.CopySelectedGamesCommand.CanExecute(null) == true)
        {
            ViewModel.CopySelectedGamesCommand.Execute(null);
            args.Handled = true;
        }
    }

    private void DeselectAllAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel?.ClearSelectionCommand.CanExecute(null) == true)
        {
            ViewModel.ClearSelectionCommand.Execute(null);
            args.Handled = true;
        }
    }

    private void OpenHistoryAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel?.OpenHistoryCommand.CanExecute(null) == true)
        {
            ViewModel.OpenHistoryCommand.Execute(null);
            args.Handled = true;
        }
    }

    private void OpenSettingsAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel?.OpenSettingsCommand.CanExecute(null) == true)
        {
            ViewModel.OpenSettingsCommand.Execute(null);
            args.Handled = true;
        }
    }

    private void SwitchTab1Accelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        SwitchTab(LibraryTabIndex.Games, args);

    private void SwitchTab2Accelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        SwitchTab(LibraryTabIndex.Apps, args);

    private void SwitchTab3Accelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        SwitchTab(LibraryTabIndex.TvAndFilms, args);

    private void SwitchTab4Accelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        SwitchTab(LibraryTabIndex.OsImages, args);

    private void SwitchTab(LibraryTabIndex tab, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel is not null)
        {
            ViewModel.CurrentTabIndex = (int)tab;
            args.Handled = true;
        }
    }

    /// <inheritdoc />
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);

        base.OnNavigatedTo(e);
        if (e.Parameter is ShellViewModel viewModel)
        {
            ViewModel = viewModel;
            DataContext = ViewModel;
            Bindings.Update();

            _ = ViewModel.InitializeAsync();
        }
    }
}
