using System.ComponentModel;
using EasyCopier.Features.Shell.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EasyCopier.Features.Library.Tabs;

/// <summary>
/// UserControl representing the Applications tab in the library view.
/// </summary>
public sealed partial class AppsTabView : UserControl, ILibraryTabView
{
    private bool _isSyncingSelection;

    /// <summary>Identifies the <see cref="ViewModel"/> dependency property.</summary>
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel),
            typeof(AppsTabViewModel),
            typeof(AppsTabView),
            new PropertyMetadata(null, OnViewModelPropertyChanged));

    /// <summary>Gets or sets the <see cref="AppsTabViewModel"/> for this control.</summary>
    public AppsTabViewModel? ViewModel
    {
        get => (AppsTabViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    /// <summary>Event raised when the selection in the apps view changes.</summary>
    public event SelectionChangedEventHandler? SelectionChanged;

    /// <summary>Gets the selected items from the active apps collection control.</summary>
    public IList<object> SelectedItems => GetActiveListView().SelectedItems;

    /// <inheritdoc />
    public bool IsOsImagesTab => false;

    /// <summary>
    /// Initializes a new instance of the <see cref="AppsTabView"/> class.
    /// </summary>
    public AppsTabView()
    {
        InitializeComponent();
    }

    /// <inheritdoc />
    public IEnumerable<GameEntry> GetSelectedEntries() => GetActiveListView().GetSelectedEntries();

    /// <inheritdoc />
    public void ClearSelection()
    {
        _isSyncingSelection = true;
        try
        {
            AppsGridView.ClearMultiSelection();
            AppsListView.ClearMultiSelection();
        }
        finally
        {
            _isSyncingSelection = false;
        }

        ViewModel?.UpdateSelection([]);
    }

    /// <inheritdoc />
    public void FocusSearchBox() => Toolbar.FocusSearchBox();

    private ListViewBase GetActiveListView() => ViewModel?.IsListView == true ? AppsListView : AppsGridView;

    private static void OnViewModelPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AppsTabView view)
        {
            if (e.OldValue is AppsTabViewModel oldVm)
            {
                oldVm.ClearSelectionRequested -= view.OnClearSelectionRequested;
                oldVm.PropertyChanged -= view.OnViewModelInnerPropertyChanged;
            }

            if (e.NewValue is AppsTabViewModel newVm)
            {
                newVm.ClearSelectionRequested += view.OnClearSelectionRequested;
                newVm.PropertyChanged += view.OnViewModelInnerPropertyChanged;
                view.AppsGridView.ApplyCompactCardTemplate(newVm.IsCompactCards);
            }
        }
    }

    private void OnViewModelInnerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ViewModel is null)
        {
            return;
        }

        if (e.PropertyName == nameof(LibraryTabViewModelBase.IsCompactCards))
        {
            AppsGridView.ApplyCompactCardTemplate(ViewModel.IsCompactCards);
        }
        else if (e.PropertyName == nameof(LibraryTabViewModelBase.IsListView))
        {
            _isSyncingSelection = true;
            try
            {
                ListViewBase source = ViewModel.IsListView ? AppsGridView : AppsListView;
                ListViewBase target = ViewModel.IsListView ? AppsListView : AppsGridView;
                source.SyncSelectionTo(target, isMultiSelect: true);
            }
            finally
            {
                _isSyncingSelection = false;
            }
        }
    }

    private void OnClearSelectionRequested(object? sender, EventArgs e) => ClearSelection();

    private void Toolbar_SelectAllClicked(object? sender, EventArgs e) => GetActiveListView().SelectAllItems();

    private void AppsGridView_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        HandleSelectionChanged(AppsGridView, e);

    private void AppsListView_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        HandleSelectionChanged(AppsListView, e);

    private void HandleSelectionChanged(ListViewBase sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingSelection || !ReferenceEquals(sender, GetActiveListView()))
        {
            return;
        }

        ViewModel?.UpdateSelection(sender.GetSelectedEntries());
        SelectionChanged?.Invoke(this, e);
    }
}

