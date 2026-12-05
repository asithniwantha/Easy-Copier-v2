using EasyCopier.Shared.UI.Converters;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EasyCopier.Features.Shell.Contracts;

/// <summary>
/// Compact list-row control for displaying a <see cref="GameEntry"/> inside a library <see cref="ListView"/>.
/// </summary>
public sealed partial class LibraryListRowControl : UserControl
{
    private static readonly GameSizeToPriceConverter PriceConverter = new();

    public static readonly DependencyProperty EntryProperty =
        DependencyProperty.Register(
            nameof(Entry),
            typeof(GameEntry),
            typeof(LibraryListRowControl),
            new PropertyMetadata(null, OnEntryPropertyChanged));

    public static readonly DependencyProperty AccessibleRowNameProperty =
        DependencyProperty.Register(
            nameof(AccessibleRowName),
            typeof(string),
            typeof(LibraryListRowControl),
            new PropertyMetadata(string.Empty));

    /// <summary>Gets or sets the library entry displayed in this row.</summary>
    public GameEntry? Entry
    {
        get => (GameEntry?)GetValue(EntryProperty);
        set => SetValue(EntryProperty, value);
    }

    /// <summary>Gets the accessible screen-reader summary for this row.</summary>
    public string AccessibleRowName
    {
        get => (string)GetValue(AccessibleRowNameProperty);
        private set => SetValue(AccessibleRowNameProperty, value);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryListRowControl"/> class.
    /// </summary>
    public LibraryListRowControl()
    {
        InitializeComponent();

        DataContextChanged += (_, _) =>
        {
            if (DataContext is GameEntry entry)
            {
                Entry = entry;
                UpdateAccessibleName(entry);
            }
        };
    }

    private static void OnEntryPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LibraryListRowControl control)
        {
            control.UpdateAccessibleName(e.NewValue as GameEntry);
        }
    }

    private void UpdateAccessibleName(GameEntry? entry)
    {
        string? priceText = entry is not null && entry.Category == LibraryCategory.Game
            ? PriceConverter.Convert(entry.TotalBytes, typeof(string), null!, string.Empty) as string
            : null;
        AccessibleRowName = GameEntry.BuildAccessibleName(entry, priceText);
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e) =>
        OpenFolderForEntry(sender);

    private void OpenFolderMenuItem_Click(object sender, RoutedEventArgs e) =>
        OpenFolderForEntry(RowBorder);

    private async void DetailsButton_Click(object sender, RoutedEventArgs e) =>
        await FlyoutHelper.ShowDetailsFlyoutAsync(DetailsButton, Entry);

    private async void DetailsMenuItem_Click(object sender, RoutedEventArgs e) =>
        await FlyoutHelper.ShowDetailsFlyoutAsync(RowBorder, Entry);

    private void OpenFolderForEntry(object sender)
    {
        if (sender is FrameworkElement fe && fe.DataContext == null && Entry != null)
        {
            fe.DataContext = Entry;
        }

        FlyoutHelper.HandleOpenFolderClick(sender);
    }
}

