using System.Runtime.InteropServices;
using EasyCopier.Shared.UI.Converters;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace EasyCopier.Features.Shell.Contracts;

/// <summary>
/// Reusable card control for displaying a library entry (game, application, TV/film, or OS image)
/// within grid views, encapsulating thumbnail presentation, metadata badges, hover video previews,
/// and accessible contextual/flyout interactions.
/// </summary>
public sealed partial class LibraryCardControl : UserControl
{
    private const int PreviewDelayMs = 500;
    private const double NormalCardWidth = 200;
    private const double NormalCardHeight = 280;
    private const double CompactCardWidth = 164;
    private const double CompactCardHeight = 230;

    private static readonly HashSet<string> PreviewExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".m4v", ".webm"
    };

    private readonly LibraryCoverPresentationState _coverState = new();
    private CancellationTokenSource? _previewCts;
    private MediaPlayerElement? _previewElement;
    private bool _pricingSubscribed;

    public static readonly DependencyProperty EntryProperty =
        DependencyProperty.Register(
            nameof(Entry),
            typeof(GameEntry),
            typeof(LibraryCardControl),
            new PropertyMetadata(null, OnEntryPropertyChanged));

    public static readonly DependencyProperty AccessibleCardNameProperty =
        DependencyProperty.Register(
            nameof(AccessibleCardName),
            typeof(string),
            typeof(LibraryCardControl),
            new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty FormattedPriceProperty =
        DependencyProperty.Register(
            nameof(FormattedPrice),
            typeof(string),
            typeof(LibraryCardControl),
            new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty IsCompactProperty =
        DependencyProperty.Register(
            nameof(IsCompact),
            typeof(bool),
            typeof(LibraryCardControl),
            new PropertyMetadata(false, OnIsCompactPropertyChanged));

    public GameEntry? Entry
    {
        get => (GameEntry?)GetValue(EntryProperty);
        set => SetValue(EntryProperty, value);
    }

    public string AccessibleCardName
    {
        get => (string)GetValue(AccessibleCardNameProperty);
        private set => SetValue(AccessibleCardNameProperty, value);
    }

    public string FormattedPrice
    {
        get => (string)GetValue(FormattedPriceProperty);
        private set => SetValue(FormattedPriceProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether the card uses compact sizing.</summary>
    public bool IsCompact
    {
        get => (bool)GetValue(IsCompactProperty);
        set => SetValue(IsCompactProperty, value);
    }

    public LibraryCardControl()
    {
        InitializeComponent();

        if (CoverImage is not null)
        {
            _ = CoverImage.RegisterPropertyChangedCallback(Image.SourceProperty, (_, _) => ReconcileCoverSource());
        }

        DataContextChanged += (_, _) =>
        {
            if (DataContext is GameEntry entry)
            {
                if (_coverState.OnCoverPathAssigned(entry.CoverImagePath))
                {
                    ApplyCoverVisualState();
                }

                if (!ReferenceEquals(Entry, entry))
                {
                    Entry = entry;
                }

                RefreshPricing(entry);
                if (IsLoaded)
                {
                    ReconcileCoverSource();
                }
            }
        };

        Loaded += (_, _) =>
        {
            if (!_pricingSubscribed)
            {
                GameSizeToPriceConverter.PricingSettingsChanged += OnPricingSettingsChanged;
                _pricingSubscribed = true;
            }

            ApplyCardDensity();
            RefreshPricing(Entry);
            ReconcileCoverSource();
        };
        Unloaded += (_, _) =>
        {
            if (_pricingSubscribed)
            {
                GameSizeToPriceConverter.PricingSettingsChanged -= OnPricingSettingsChanged;
                _pricingSubscribed = false;
            }

            StopPreview();
        };
    }

    private static void OnEntryPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LibraryCardControl control)
        {
            GameEntry? entry = e.NewValue as GameEntry;
            if (control._coverState.OnCoverPathAssigned(entry?.CoverImagePath))
            {
                control.ApplyCoverVisualState();
            }

            control.RefreshPricing(entry);
            if (control.IsLoaded)
            {
                control.ReconcileCoverSource();
            }
        }
    }

    private static void OnIsCompactPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LibraryCardControl control)
        {
            control.ApplyCardDensity();
        }
    }

    private void ApplyCardDensity()
    {
        if (CardBorder is null)
        {
            return;
        }

        CardBorder.Width = IsCompact ? CompactCardWidth : NormalCardWidth;
        CardBorder.Height = IsCompact ? CompactCardHeight : NormalCardHeight;
    }

    private void OnPricingSettingsChanged(object? sender, EventArgs e) => RefreshPricing(Entry);

    private void RefreshPricing(GameEntry? entry)
    {
        string priceText = entry is not null && entry.Category == LibraryCategory.Game
            ? GameSizeToPriceConverter.FormatPriceForBytes(entry.TotalBytes)
            : string.Empty;
        FormattedPrice = priceText;
        AccessibleCardName = GameEntry.BuildAccessibleName(entry, string.IsNullOrEmpty(priceText) ? null : priceText);
    }

    private void Card_PointerEntered(object sender, PointerRoutedEventArgs e)
        => _ = VisualStateManager.GoToState(this, "PointerOver", useTransitions: true);

    private void Card_PointerExited(object sender, PointerRoutedEventArgs e)
        => _ = VisualStateManager.GoToState(this, "Normal", useTransitions: true);

    private void Card_GotFocus(object sender, RoutedEventArgs e)
        => _ = VisualStateManager.GoToState(this, "PointerOver", useTransitions: true);

    private void Card_LostFocus(object sender, RoutedEventArgs e)
        => _ = VisualStateManager.GoToState(this, "Normal", useTransitions: true);

    private void CoverImage_ImageOpened(object sender, RoutedEventArgs e)
    {
        _coverState.OnImageOpened();
        ApplyCoverVisualState();
    }

    private void CoverImage_ImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        _coverState.OnImageFailed();
        ApplyCoverVisualState();
    }

    private void ReconcileCoverSource()
    {
        bool hasSource = CoverImage?.Source is not null;
        bool isAlreadyDecoded = CoverImage?.Source is BitmapImage { PixelWidth: > 0 };
        _coverState.ReconcileSourceAfterBind(hasSource, isAlreadyDecoded);
        ApplyCoverVisualState();
    }

    private void ApplyCoverVisualState()
    {
        if (CoverImage is not null)
        {
            CoverImage.Opacity = _coverState.ImageOpacity;
        }

        if (CoverSkeleton is not null)
        {
            CoverSkeleton.Visibility = _coverState.Phase == LibraryCoverVisualPhase.FallbackIcon
                ? Visibility.Collapsed
                : Visibility.Visible;
            CoverSkeleton.Opacity = _coverState.SkeletonOpacity;
        }

        if (FallbackIcon is not null)
        {
            FallbackIcon.Visibility = _coverState.ShowFallbackIcon
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e) =>
        OpenFolderForEntry(sender);

    private void OpenFolderMenuItem_Click(object sender, RoutedEventArgs e) =>
        OpenFolderForEntry(CardBorder);

    private async void DetailsButton_Click(object sender, RoutedEventArgs e) =>
        await ShowDetailsAsync(DetailsButton);

    private async void DetailsMenuItem_Click(object sender, RoutedEventArgs e) =>
        await ShowDetailsAsync(CardBorder);

    private void OpenFolderForEntry(object sender)
    {
        if (sender is FrameworkElement fe && fe.DataContext == null && Entry != null)
        {
            fe.DataContext = Entry;
        }

        FlyoutHelper.HandleOpenFolderClick(sender);
    }

    private Task ShowDetailsAsync(FrameworkElement anchor) =>
        FlyoutHelper.ShowDetailsFlyoutAsync(anchor, Entry);

    private async void CoverArea_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (Entry?.Category != LibraryCategory.TvAndFilm ||
            e.Pointer.PointerDeviceType != PointerDeviceType.Mouse)
        {
            return;
        }

        StopPreview();
        CancellationTokenSource cts = new();
        _previewCts = cts;

        MediaPlayer? player = null;
        try
        {
            await Task.Delay(PreviewDelayMs, cts.Token);
            string? folderPath = Entry.FolderPath;
            if (string.IsNullOrEmpty(folderPath))
            {
                return;
            }

            string? videoPath = await Task.Run(() => FindPreviewVideo(folderPath), cts.Token);
            if (videoPath is null || cts.IsCancellationRequested)
            {
                return;
            }

            player = new MediaPlayer
            {
                IsMuted = true,
                IsLoopingEnabled = true,
                AutoPlay = true,
                Source = MediaSource.CreateFromUri(new Uri(videoPath))
            };

            player.MediaOpened += (s, _) =>
            {
                TimeSpan duration = s.PlaybackSession.NaturalDuration;
                if (duration > TimeSpan.FromSeconds(60))
                {
                    s.PlaybackSession.Position = duration * 0.2;
                }
            };

            if (cts.IsCancellationRequested)
            {
                return;
            }

            MediaPlayerElement element = new()
            {
                Stretch = Stretch.Uniform,
                Background = new SolidColorBrush(Colors.Black),
                AreTransportControlsEnabled = false,
                IsHitTestVisible = false
            };
            element.SetMediaPlayer(player);

            CoverAreaGrid.Children.Insert(Math.Min(2, CoverAreaGrid.Children.Count), element);
            _previewElement = element;
            player = null;
        }
        catch (OperationCanceledException)
        {
            // Pointer left before preview initialization completed
        }
        catch (Exception ex) when (ex is COMException or UriFormatException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            System.Diagnostics.Debug.WriteLine($"Hover video preview failed: {ex.Message}");
        }
        finally
        {
            player?.Dispose();
        }
    }

    private void CoverArea_PointerExited(object sender, PointerRoutedEventArgs e) => StopPreview();

    private void StopPreview()
    {
        if (_previewCts is not null)
        {
            _previewCts.Cancel();
            _previewCts.Dispose();
            _previewCts = null;
        }

        if (_previewElement is not null)
        {
            _ = CoverAreaGrid.Children.Remove(_previewElement);
            _previewElement.MediaPlayer?.Dispose();
            _previewElement.SetMediaPlayer(null);
            _previewElement = null;
        }
    }

    private static string? FindPreviewVideo(string path)
    {
        try
        {
            return File.Exists(path)
                ? PreviewExtensions.Contains(Path.GetExtension(path)) ? path : null
                : !Directory.Exists(path)
                ? null
                : Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                    .Where(f => PreviewExtensions.Contains(Path.GetExtension(f)))
                    .OrderByDescending(f => new FileInfo(f).Length)
                    .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
