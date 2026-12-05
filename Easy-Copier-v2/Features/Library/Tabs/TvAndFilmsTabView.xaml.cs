using System.ComponentModel;
using EasyCopier.Features.Shell.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EasyCopier.Features.Library.Tabs;

/// <summary>
/// UserControl representing the Films &amp; TV series tab in the library view.
/// </summary>
public sealed partial class TvAndFilmsTabView : UserControl, ILibraryTabView
{
    private bool _isSyncingSelection;

    /// <summary>Identifies the <see cref="ViewModel"/> dependency property.</summary>
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel),
            typeof(TvAndFilmsTabViewModel),
            typeof(TvAndFilmsTabView),
            new PropertyMetadata(null, OnViewModelPropertyChanged));

    /// <summary>Gets or sets the <see cref="TvAndFilmsTabViewModel"/> for this control.</summary>
    public TvAndFilmsTabViewModel? ViewModel
    {
        get => (TvAndFilmsTabViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    /// <summary>Event raised when the selection in the TV and films view changes.</summary>
    public event SelectionChangedEventHandler? SelectionChanged;

    /// <summary>Gets the selected items from the active TV and films collection control.</summary>
    public IList<object> SelectedItems => GetActiveListView().SelectedItems;

    /// <inheritdoc />
    public bool IsOsImagesTab => false;

    /// <summary>
    /// Initializes a new instance of the <see cref="TvAndFilmsTabView"/> class.
    /// </summary>
    public TvAndFilmsTabView()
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
            TvAndFilmsGridView.ClearMultiSelection();
            TvAndFilmsListView.ClearMultiSelection();
        }
        finally
        {
            _isSyncingSelection = false;
        }

        ViewModel?.UpdateSelection([]);
    }

    /// <inheritdoc />
    public void FocusSearchBox() => Toolbar.FocusSearchBox();

    private ListViewBase GetActiveListView() => ViewModel?.IsListView == true ? TvAndFilmsListView : TvAndFilmsGridView;

    private static void OnViewModelPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TvAndFilmsTabView view)
        {
            if (e.OldValue is TvAndFilmsTabViewModel oldVm)
            {
                oldVm.ClearSelectionRequested -= view.OnClearSelectionRequested;
                oldVm.PropertyChanged -= view.OnViewModelInnerPropertyChanged;
            }

            if (e.NewValue is TvAndFilmsTabViewModel newVm)
            {
                newVm.ClearSelectionRequested += view.OnClearSelectionRequested;
                newVm.PropertyChanged += view.OnViewModelInnerPropertyChanged;
                view.TvAndFilmsGridView.ApplyCompactCardTemplate(newVm.IsCompactCards);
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
            TvAndFilmsGridView.ApplyCompactCardTemplate(ViewModel.IsCompactCards);
        }
        else if (e.PropertyName == nameof(LibraryTabViewModelBase.IsListView))
        {
            _isSyncingSelection = true;
            try
            {
                ListViewBase source = ViewModel.IsListView ? TvAndFilmsGridView : TvAndFilmsListView;
                ListViewBase target = ViewModel.IsListView ? TvAndFilmsListView : TvAndFilmsGridView;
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

    private void TvAndFilmsGridView_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        HandleSelectionChanged(TvAndFilmsGridView, e);

    private void TvAndFilmsListView_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        HandleSelectionChanged(TvAndFilmsListView, e);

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

