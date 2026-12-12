using EasyCopier.Shared.UI.Converters;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EasyCopier.Features.Shell.Contracts;

/// <summary>
/// Compact list-row control for displaying a <see cref="GameEntry"/> inside a library <see cref="ListView"/>.
/// </summary>
public sealed partial class LibraryListRowControl : UserControl
{
    private bool _pricingSubscribed;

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

    public static readonly DependencyProperty FormattedPriceProperty =
        DependencyProperty.Register(
            nameof(FormattedPrice),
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

    /// <summary>Gets the formatted price text for this row.</summary>
    public string FormattedPrice
    {
        get => (string)GetValue(FormattedPriceProperty);
        private set => SetValue(FormattedPriceProperty, value);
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
                if (!ReferenceEquals(Entry, entry))
                {
                    Entry = entry;
                }

                RefreshPricing(entry);
            }
        };

        Loaded += (_, _) =>
        {
            if (!_pricingSubscribed)
            {
                GameSizeToPriceConverter.PricingSettingsChanged += OnPricingSettingsChanged;
                _pricingSubscribed = true;
            }

            RefreshPricing(Entry);
        };

        Unloaded += (_, _) =>
        {
            if (_pricingSubscribed)
            {
                GameSizeToPriceConverter.PricingSettingsChanged -= OnPricingSettingsChanged;
                _pricingSubscribed = false;
            }
        };
    }

    private static void OnEntryPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LibraryListRowControl control)
        {
            GameEntry? entry = e.NewValue as GameEntry;
            control.ResetRowCoverFallback(entry);
            control.RefreshPricing(entry);
        }
    }

    private void OnPricingSettingsChanged(object? sender, EventArgs e) => RefreshPricing(Entry);

    private void RefreshPricing(GameEntry? entry)
    {
        string priceText = entry is not null && entry.Category == LibraryCategory.Game
            ? GameSizeToPriceConverter.FormatPriceForBytes(entry.TotalBytes)
            : string.Empty;
        FormattedPrice = priceText;
        AccessibleRowName = GameEntry.BuildAccessibleName(entry, string.IsNullOrEmpty(priceText) ? null : priceText);
    }

    private void ResetRowCoverFallback(GameEntry? entry)
    {
        bool hasCover = entry?.HasCover == true;
        if (CoverImage is not null)
        {
            CoverImage.Visibility = hasCover ? Visibility.Visible : Visibility.Collapsed;
        }

        if (FallbackIcon is not null)
        {
            FallbackIcon.Visibility = hasCover ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void CoverImage_ImageOpened(object sender, RoutedEventArgs e)
    {
        if (CoverImage is not null)
        {
            CoverImage.Visibility = Visibility.Visible;
        }

        if (FallbackIcon is not null)
        {
            FallbackIcon.Visibility = Visibility.Collapsed;
        }
    }

    private void CoverImage_ImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (CoverImage is not null)
        {
            CoverImage.Visibility = Visibility.Collapsed;
        }

        if (FallbackIcon is not null)
        {
            FallbackIcon.Visibility = Visibility.Visible;
        }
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

