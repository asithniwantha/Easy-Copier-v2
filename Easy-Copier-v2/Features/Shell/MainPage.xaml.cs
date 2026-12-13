using System.ComponentModel;
using EasyCopier.Features.Shell.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;

namespace EasyCopier.Features.Shell;

/// <summary>
/// The main content page housing library tabs, the Action Center queue panel, and SmartAdder overlay.
/// </summary>
public sealed partial class MainPage : Page
{
    private bool _isSyncingTab;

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

    private void UpdateNotification_CloseButtonClick(InfoBar sender, object args)
    {
        ViewModel?.DismissUpdateNotificationCommand.Execute(null);
    }

    private void FocusSearchAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        GetActiveTabView().FocusSearchBox();
        args.Handled = true;
    }

    private ILibraryTabView GetActiveTabView() => ViewModel?.CurrentTabIndex switch
    {
        (int)LibraryTabIndex.Apps => AppsTab,
        (int)LibraryTabIndex.TvAndFilms => TvAndFilmsTab,
        (int)LibraryTabIndex.OsImages => OsImagesTab,
        _ => GamesTab
    };

    private void LibrarySelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_isSyncingTab || ViewModel is null || sender.SelectedItem is not SelectorBarItem selectedItem)
        {
            return;
        }

        if (selectedItem.Tag is string tagText && int.TryParse(tagText, out int tabIndex))
        {
            ViewModel.CurrentTabIndex = tabIndex;
        }
    }

    private void SyncSelectorBarToCurrentTab()
    {
        if (ViewModel is null || LibrarySelectorBar is null)
        {
            return;
        }

        _isSyncingTab = true;
        try
        {
            SelectorBarItem targetItem = ViewModel.CurrentTabIndex switch
            {
                (int)LibraryTabIndex.Apps => AppsSelectorItem,
                (int)LibraryTabIndex.TvAndFilms => TvAndFilmsSelectorItem,
                (int)LibraryTabIndex.OsImages => OsImagesSelectorItem,
                _ => GamesSelectorItem
            };

            if (!ReferenceEquals(LibrarySelectorBar.SelectedItem, targetItem))
            {
                LibrarySelectorBar.SelectedItem = targetItem;
            }
        }
        finally
        {
            _isSyncingTab = false;
        }
    }

    private void OnShellViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.CurrentTabIndex))
        {
            SyncSelectorBarToCurrentTab();
        }
    }

    private void LayoutVisualStateGroup_CurrentStateChanged(object sender, VisualStateChangedEventArgs e)
    {
        if (ViewModel is null)
        {
            return;
        }

        if (e.NewState?.Name == nameof(CompactLayout) && e.OldState?.Name != nameof(CompactLayout))
        {
            ViewModel.IsActionCenterOpen = false;
        }
        else if (e.NewState?.Name is nameof(MediumLayout) or nameof(WideLayout) &&
                 e.OldState?.Name == nameof(CompactLayout))
        {
            ViewModel.IsActionCenterOpen = true;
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

    private void ToggleSmartAdderAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel?.SmartAdderViewModel.ToggleOpenCommand.CanExecute(null) == true)
        {
            ViewModel.SmartAdderViewModel.ToggleOpenCommand.Execute(null);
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
            if (ViewModel is not null)
            {
                ViewModel.PropertyChanged -= OnShellViewModelPropertyChanged;
            }

            ViewModel = viewModel;
            ViewModel.PropertyChanged += OnShellViewModelPropertyChanged;
            DataContext = ViewModel;
            Bindings.Update();

            SyncSelectorBarToCurrentTab();
            if (LayoutVisualStateGroup.CurrentState?.Name == nameof(CompactLayout))
            {
                ViewModel.IsActionCenterOpen = false;
            }

            _ = ViewModel.InitializeAsync();
        }
    }

    private void ActionCenter_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.Handled = true;
        }
    }

    private async void ActionCenter_Drop(object sender, DragEventArgs e)
    {
        if (ViewModel is null || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        e.Handled = true;
        IReadOnlyList<IStorageItem> storageItems = await e.DataView.GetStorageItemsAsync();
        List<string> paths = storageItems
            .Select(item => item.Path)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToList();

        if (paths.Count > 0)
        {
            await ViewModel.EnqueueExternalPathsAsync(paths);
        }
    }
}
