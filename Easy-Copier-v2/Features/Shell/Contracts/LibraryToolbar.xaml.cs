using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EasyCopier.Features.Shell.Contracts;

/// <summary>
/// Unified single-row library toolbar shared across library tabs, hosting search, tab-specific filters/sorting,
/// select-all, card density toggle, and grid/list view-mode toggle controls.
/// </summary>
public sealed partial class LibraryToolbar : UserControl
{
    public static readonly DependencyProperty SearchTextProperty =
        DependencyProperty.Register(
            nameof(SearchText),
            typeof(string),
            typeof(LibraryToolbar),
            new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty SearchPlaceholderTextProperty =
        DependencyProperty.Register(
            nameof(SearchPlaceholderText),
            typeof(string),
            typeof(LibraryToolbar),
            new PropertyMetadata("Search..."));

    public static readonly DependencyProperty SearchAutomationNameProperty =
        DependencyProperty.Register(
            nameof(SearchAutomationName),
            typeof(string),
            typeof(LibraryToolbar),
            new PropertyMetadata("Search library items"));

    public static readonly DependencyProperty SearchableViewModelProperty =
        DependencyProperty.Register(
            nameof(SearchableViewModel),
            typeof(ISearchableTabViewModel),
            typeof(LibraryToolbar),
            new PropertyMetadata(null));

    public static readonly DependencyProperty FilterContentProperty =
        DependencyProperty.Register(
            nameof(FilterContent),
            typeof(object),
            typeof(LibraryToolbar),
            new PropertyMetadata(null));

    public static readonly DependencyProperty IsCompactCardsProperty =
        DependencyProperty.Register(
            nameof(IsCompactCards),
            typeof(bool),
            typeof(LibraryToolbar),
            new PropertyMetadata(false));

    public static readonly DependencyProperty IsListViewProperty =
        DependencyProperty.Register(
            nameof(IsListView),
            typeof(bool),
            typeof(LibraryToolbar),
            new PropertyMetadata(false, OnIsListViewPropertyChanged));

    public static readonly DependencyProperty CanSelectAllProperty =
        DependencyProperty.Register(
            nameof(CanSelectAll),
            typeof(bool),
            typeof(LibraryToolbar),
            new PropertyMetadata(true));

    /// <summary>Occurs when the user activates the Select All visible items button.</summary>
    public event EventHandler? SelectAllClicked;

    /// <summary>Gets or sets the two-way bound search query text.</summary>
    public string SearchText
    {
        get => (string)GetValue(SearchTextProperty);
        set => SetValue(SearchTextProperty, value);
    }

    /// <summary>Gets or sets the placeholder text displayed in the search box.</summary>
    public string SearchPlaceholderText
    {
        get => (string)GetValue(SearchPlaceholderTextProperty);
        set => SetValue(SearchPlaceholderTextProperty, value);
    }

    /// <summary>Gets or sets the accessible name for the search box.</summary>
    public string SearchAutomationName
    {
        get => (string)GetValue(SearchAutomationNameProperty);
        set => SetValue(SearchAutomationNameProperty, value);
    }

    /// <summary>Gets or sets the active tab ViewModel powering autocomplete suggestions.</summary>
    public ISearchableTabViewModel? SearchableViewModel
    {
        get => (ISearchableTabViewModel?)GetValue(SearchableViewModelProperty);
        set => SetValue(SearchableViewModelProperty, value);
    }

    /// <summary>Gets or sets tab-specific filter and sort controls rendered in the right toolbar cluster.</summary>
    public object? FilterContent
    {
        get => GetValue(FilterContentProperty);
        set => SetValue(FilterContentProperty, value);
    }

    /// <summary>Gets or sets whether grid cards render at compact dimensions.</summary>
    public bool IsCompactCards
    {
        get => (bool)GetValue(IsCompactCardsProperty);
        set => SetValue(IsCompactCardsProperty, value);
    }

    /// <summary>Gets or sets whether items render in compact list mode instead of cards.</summary>
    public bool IsListView
    {
        get => (bool)GetValue(IsListViewProperty);
        set => SetValue(IsListViewProperty, value);
    }

    /// <summary>Gets or sets whether the Select All button is enabled.</summary>
    public bool CanSelectAll
    {
        get => (bool)GetValue(CanSelectAllProperty);
        set => SetValue(CanSelectAllProperty, value);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryToolbar"/> class.
    /// </summary>
    public LibraryToolbar()
    {
        InitializeComponent();
        UpdateDensityButtonState();
    }

    /// <summary>Moves keyboard focus into the toolbar search input.</summary>
    public void FocusSearchBox() => SearchBox.Focus(FocusState.Keyboard);

    private static void OnIsListViewPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LibraryToolbar toolbar)
        {
            toolbar.UpdateDensityButtonState();
        }
    }

    private void UpdateDensityButtonState()
    {
        if (CardDensityToggle is not null)
        {
            CardDensityToggle.IsEnabled = !IsListView;
        }
    }

    private void SelectAllButton_Click(object sender, RoutedEventArgs e) =>
        SelectAllClicked?.Invoke(this, EventArgs.Empty);
}

