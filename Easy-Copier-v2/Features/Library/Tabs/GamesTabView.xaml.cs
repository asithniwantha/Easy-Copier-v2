using System.ComponentModel;
using EasyCopier.Features.Shell.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EasyCopier.Features.Library.Tabs;

/// <summary>
/// UserControl representing the Games tab in the library view.
/// </summary>
public sealed partial class GamesTabView : UserControl, ILibraryTabView
{
    private bool _isSyncingSelection;

    /// <summary>Identifies the <see cref="ViewModel"/> dependency property.</summary>
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel),
            typeof(GamesTabViewModel),
            typeof(GamesTabView),
            new PropertyMetadata(null, OnViewModelPropertyChanged));

    /// <summary>Gets or sets the <see cref="GamesTabViewModel"/> for this control.</summary>
    public GamesTabViewModel? ViewModel
    {
        get => (GamesTabViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    /// <summary>Event raised when the selection in the games view changes.</summary>
    public event SelectionChangedEventHandler? SelectionChanged;

    /// <summary>Gets the selected items from the active games collection control.</summary>
    public IList<object> SelectedItems => GetActiveListView().SelectedItems;

    /// <inheritdoc />
    public bool IsOsImagesTab => false;

    /// <summary>
    /// Initializes a new instance of the <see cref="GamesTabView"/> class.
    /// </summary>
    public GamesTabView()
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
            GamesGridView.ClearMultiSelection();
            GamesListView.ClearMultiSelection();
        }
        finally
        {
            _isSyncingSelection = false;
        }

        ViewModel?.UpdateSelection([]);
    }

    /// <inheritdoc />
    public void FocusSearchBox() => Toolbar.FocusSearchBox();

    private ListViewBase GetActiveListView() => ViewModel?.IsListView == true ? GamesListView : GamesGridView;

    private static void OnViewModelPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is GamesTabView view)
        {
            if (e.OldValue is GamesTabViewModel oldVm)
            {
                oldVm.ClearSelectionRequested -= view.OnClearSelectionRequested;
                oldVm.PropertyChanged -= view.OnViewModelInnerPropertyChanged;
            }

            if (e.NewValue is GamesTabViewModel newVm)
            {
                newVm.ClearSelectionRequested += view.OnClearSelectionRequested;
                newVm.PropertyChanged += view.OnViewModelInnerPropertyChanged;
                view.GamesGridView.ApplyCompactCardTemplate(newVm.IsCompactCards);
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
            GamesGridView.ApplyCompactCardTemplate(ViewModel.IsCompactCards);
        }
        else if (e.PropertyName == nameof(LibraryTabViewModelBase.IsListView))
        {
            _isSyncingSelection = true;
            try
            {
                ListViewBase source = ViewModel.IsListView ? GamesGridView : GamesListView;
                ListViewBase target = ViewModel.IsListView ? GamesListView : GamesGridView;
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

    private void GamesGridView_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        HandleSelectionChanged(GamesGridView, e);

    private void GamesListView_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        HandleSelectionChanged(GamesListView, e);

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

