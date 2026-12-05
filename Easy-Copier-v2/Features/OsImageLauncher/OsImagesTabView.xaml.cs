using System.ComponentModel;
using EasyCopier.Features.Shell.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EasyCopier.Features.OsImageLauncher;

/// <summary>
/// UserControl representing the OS Images tab in the library view.
/// </summary>
public sealed partial class OsImagesTabView : UserControl, ILibraryTabView
{
    private bool _isSyncingSelection;

    /// <summary>
    /// Identifies the <see cref="ViewModel"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel),
            typeof(OsImagesTabViewModel),
            typeof(OsImagesTabView),
            new PropertyMetadata(null, OnViewModelPropertyChanged));

    /// <summary>
    /// Gets or sets the <see cref="OsImagesTabViewModel"/> for this control.
    /// </summary>
    public OsImagesTabViewModel? ViewModel
    {
        get => (OsImagesTabViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    /// <summary>
    /// Event raised when the selection in the OS Images view changes.
    /// </summary>
    public event SelectionChangedEventHandler? SelectionChanged;

    /// <summary>
    /// Gets the selected items from the active OS Images collection control.
    /// </summary>
    public IList<object> SelectedItems => GetActiveListView().SelectedItems;

    /// <inheritdoc />
    public bool IsOsImagesTab => true;

    /// <summary>
    /// Initializes a new instance of the <see cref="OsImagesTabView"/> class.
    /// </summary>
    public OsImagesTabView()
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
            OsImagesGridView.ClearSingleSelection();
            OsImagesListView.ClearSingleSelection();
        }
        finally
        {
            _isSyncingSelection = false;
        }

        ViewModel?.UpdateSelection([]);
    }

    /// <inheritdoc />
    public void FocusSearchBox() => Toolbar.FocusSearchBox();

    private ListViewBase GetActiveListView() => ViewModel?.IsListView == true ? OsImagesListView : OsImagesGridView;

    private static void OnViewModelPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is OsImagesTabView view)
        {
            if (e.OldValue is OsImagesTabViewModel oldVm)
            {
                oldVm.ClearSelectionRequested -= view.OnClearSelectionRequested;
                oldVm.PropertyChanged -= view.OnViewModelInnerPropertyChanged;
            }

            if (e.NewValue is OsImagesTabViewModel newVm)
            {
                newVm.ClearSelectionRequested += view.OnClearSelectionRequested;
                newVm.PropertyChanged += view.OnViewModelInnerPropertyChanged;
                view.OsImagesGridView.ApplyCompactCardTemplate(newVm.IsCompactCards);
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
            OsImagesGridView.ApplyCompactCardTemplate(ViewModel.IsCompactCards);
        }
        else if (e.PropertyName == nameof(LibraryTabViewModelBase.IsListView))
        {
            _isSyncingSelection = true;
            try
            {
                ListViewBase source = ViewModel.IsListView ? OsImagesGridView : OsImagesListView;
                ListViewBase target = ViewModel.IsListView ? OsImagesListView : OsImagesGridView;
                source.SyncSelectionTo(target, isMultiSelect: false);
            }
            finally
            {
                _isSyncingSelection = false;
            }
        }
    }

    private void OnClearSelectionRequested(object? sender, EventArgs e) => ClearSelection();

    private void OsImagesGridView_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        HandleSelectionChanged(OsImagesGridView, e);

    private void OsImagesListView_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        HandleSelectionChanged(OsImagesListView, e);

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

