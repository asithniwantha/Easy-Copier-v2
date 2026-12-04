using EasyCopier.Features.Shell.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EasyCopier.Features.OsImageLauncher;

/// <summary>
/// UserControl representing the OS Images tab in the library view.
/// </summary>
public sealed partial class OsImagesTabView : UserControl, ILibraryTabView
{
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
    /// Event raised when the selection in the OS Images grid changes.
    /// </summary>
    public event SelectionChangedEventHandler? SelectionChanged;

    /// <summary>
    /// Gets the selected items from the OS Images grid.
    /// </summary>
    public IList<object> SelectedItems => OsImagesGridView.SelectedItems;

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
    public IEnumerable<GameEntry> GetSelectedEntries() => OsImagesGridView.GetSelectedEntries();

    /// <inheritdoc />
    public void ClearSelection() => OsImagesGridView.ClearSingleSelection();

    /// <inheritdoc />
    public void FocusSearchBox() => _ = SearchBox.Focus(FocusState.Programmatic);

    private static void OnViewModelPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is OsImagesTabView view)
        {
            if (e.OldValue is OsImagesTabViewModel oldVm)
            {
                oldVm.ClearSelectionRequested -= view.OnClearSelectionRequested;
            }

            if (e.NewValue is OsImagesTabViewModel newVm)
            {
                newVm.ClearSelectionRequested += view.OnClearSelectionRequested;
            }
        }
    }

    private void OnClearSelectionRequested(object? sender, EventArgs e) => ClearSelection();

    private void OsImagesGridView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ViewModel?.UpdateSelection(OsImagesGridView.GetSelectedEntries());
        SelectionChanged?.Invoke(this, e);
    }
}

