using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;

namespace EasyCopier.Features.Shell.Contracts;

/// <summary>
/// Abstract base ViewModel for tab-specific ViewModels, coordinating selection and autocomplete suggestions without cross-slice coupling.
/// </summary>
public abstract partial class LibraryTabViewModelBase : ObservableRecipient, IDisposable
{
    private bool _isDisposed;

    /// <summary>Gets the shared selection coordinator across library tabs.</summary>
    protected ILibrarySelectionCoordinator SelectionCoordinator { get; }

    /// <summary>Gets the <see cref="LibraryCategory"/> represented by this tab.</summary>
    public abstract LibraryCategory Category { get; }

    /// <summary>Occurs when an external action requests clearing the active selection in this tab.</summary>
    public event EventHandler? ClearSelectionRequested;

    /// <summary>Gets or sets a value indicating whether library scanning is active for this tab.</summary>
    [ObservableProperty]
    public partial bool IsScanning { get; set; }

    /// <summary>Gets or sets the live count of items discovered during the current scan.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScanningStatusText))]
    public partial int ScannedItemsCount { get; set; }

    /// <summary>Gets or sets a value indicating whether the active tab currently displays one or more items.</summary>
    [ObservableProperty]
    public partial bool HasItems { get; set; }

    /// <summary>Gets or sets a value indicating whether at least one source folder is configured for this tab.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyActionLabel))]
    public partial bool HasConfiguredFolders { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether a search query or category filter is active on this tab.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyActionLabel))]
    public partial bool HasActiveFilter { get; set; }

    /// <summary>Gets the progress caption shown while scanning this library tab.</summary>
    public string ScanningStatusText => ScannedItemsCount > 0
        ? $"Scanning\u2026 {ScannedItemsCount} found"
        : "Scanning library\u2026";

    /// <summary>Gets the contextual primary action label for the empty state button.</summary>
    public virtual string EmptyActionLabel => HasActiveFilter ? "Clear filters" : "Add folder";

    /// <summary>Executes the contextual empty state action (clearing active filters or opening folder setup).</summary>
    [RelayCommand]
    private void ExecuteEmptyAction() => OnExecuteEmptyAction();

    /// <summary>Handles the contextual empty-state action in derived tab ViewModels.</summary>
    protected virtual void OnExecuteEmptyAction()
    {
    }

    /// <summary>Gets or sets a value indicating whether items are displayed in compact list rows instead of cards.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGridView))]
    public partial bool IsListView { get; set; }

    /// <summary>Gets a value indicating whether items are displayed in a card grid.</summary>
    public bool IsGridView => !IsListView;

    /// <summary>Gets or sets a value indicating whether cards use compact sizing.</summary>
    [ObservableProperty]
    public partial bool IsCompactCards { get; set; }

    /// <summary>Toggles between grid card view and compact list view.</summary>
    [RelayCommand]
    private void ToggleViewMode() => IsListView = !IsListView;

    /// <summary>Toggles between normal and compact card sizes.</summary>
    [RelayCommand]
    private void ToggleCardDensity() => IsCompactCards = !IsCompactCards;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryTabViewModelBase"/> class.
    /// </summary>
    protected LibraryTabViewModelBase(ILibrarySelectionCoordinator selectionCoordinator)
    {
        SelectionCoordinator = selectionCoordinator ?? throw new ArgumentNullException(nameof(selectionCoordinator));
        SelectionCoordinator.ClearRequested += OnCoordinatorClearRequested;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryTabViewModelBase"/> class using an explicit messenger instance.
    /// </summary>
    protected LibraryTabViewModelBase(ILibrarySelectionCoordinator selectionCoordinator, IMessenger messenger)
        : base(messenger)
    {
        SelectionCoordinator = selectionCoordinator ?? throw new ArgumentNullException(nameof(selectionCoordinator));
        SelectionCoordinator.ClearRequested += OnCoordinatorClearRequested;
    }

    /// <summary>Updates the selection coordinator with the selected entries for this tab category.</summary>
    public void UpdateSelection(IEnumerable<GameEntry> entries)
    {
        SelectionCoordinator.SetCategorySelection(Category, entries);
    }

    /// <summary>Requests this tab view to clear its item selection.</summary>
    public void RequestClearSelection()
    {
        ClearSelectionRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Filters item entries to generate a distinct list of up to 10 autocomplete suggestions matching the query string.
    /// </summary>
    public static IEnumerable<string> GetSuggestionsFromEntries(IEnumerable<GameEntry> entries, string query)
    {
        return string.IsNullOrWhiteSpace(query)
            ? []
            : entries
                .Select(i => i.Name)
                .Where(n => n.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Distinct()
                .Take(10);
    }

    private void OnCoordinatorClearRequested(object? sender, EventArgs e) => RequestClearSelection();

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_isDisposed)
        {
            return;
        }

        if (disposing)
        {
            IsActive = false;
            SelectionCoordinator.ClearRequested -= OnCoordinatorClearRequested;
        }

        _isDisposed = true;
    }
}

