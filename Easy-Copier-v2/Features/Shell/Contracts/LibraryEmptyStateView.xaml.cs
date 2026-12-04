using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EasyCopier.Features.Shell.Contracts;

/// <summary>
/// Shared loading and empty-state overlay control displayed inside library tab views.
/// </summary>
public sealed partial class LibraryEmptyStateView : UserControl
{
    public static readonly DependencyProperty IsScanningProperty =
        DependencyProperty.Register(
            nameof(IsScanning),
            typeof(bool),
            typeof(LibraryEmptyStateView),
            new PropertyMetadata(false, OnVisualStatePropertyChanged));

    public static readonly DependencyProperty IsEmptyProperty =
        DependencyProperty.Register(
            nameof(IsEmpty),
            typeof(bool),
            typeof(LibraryEmptyStateView),
            new PropertyMetadata(false, OnVisualStatePropertyChanged));

    public static readonly DependencyProperty ScanningMessageProperty =
        DependencyProperty.Register(
            nameof(ScanningMessage),
            typeof(string),
            typeof(LibraryEmptyStateView),
            new PropertyMetadata("Scanning library..."));

    public static readonly DependencyProperty EmptyGlyphProperty =
        DependencyProperty.Register(
            nameof(EmptyGlyph),
            typeof(string),
            typeof(LibraryEmptyStateView),
            new PropertyMetadata("\uE7C3"));

    public static readonly DependencyProperty EmptyMessageProperty =
        DependencyProperty.Register(
            nameof(EmptyMessage),
            typeof(string),
            typeof(LibraryEmptyStateView),
            new PropertyMetadata("No items found."));

    /// <summary>Gets or sets a value indicating whether scanning is in progress.</summary>
    public bool IsScanning
    {
        get => (bool)GetValue(IsScanningProperty);
        set => SetValue(IsScanningProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether the filtered library list has no items.</summary>
    public bool IsEmpty
    {
        get => (bool)GetValue(IsEmptyProperty);
        set => SetValue(IsEmptyProperty, value);
    }

    /// <summary>Gets or sets the loading indicator caption.</summary>
    public string ScanningMessage
    {
        get => (string)GetValue(ScanningMessageProperty);
        set => SetValue(ScanningMessageProperty, value);
    }

    /// <summary>Gets or sets the Segoe Fluent icon glyph shown when the library is empty.</summary>
    public string EmptyGlyph
    {
        get => (string)GetValue(EmptyGlyphProperty);
        set => SetValue(EmptyGlyphProperty, value);
    }

    /// <summary>Gets or sets the message displayed when the library is empty.</summary>
    public string EmptyMessage
    {
        get => (string)GetValue(EmptyMessageProperty);
        set => SetValue(EmptyMessageProperty, value);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryEmptyStateView"/> class.
    /// </summary>
    public LibraryEmptyStateView()
    {
        InitializeComponent();
        UpdatePanelVisibility();
    }

    private static void OnVisualStatePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LibraryEmptyStateView view)
        {
            view.UpdatePanelVisibility();
        }
    }

    private void UpdatePanelVisibility()
    {
        ScanningPanel?.Visibility = IsScanning ? Visibility.Visible : Visibility.Collapsed;
        EmptyPanel?.Visibility = !IsScanning && IsEmpty ? Visibility.Visible : Visibility.Collapsed;
    }
}

