using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace EasyCopier.Features.Shell.Contracts;

/// <summary>
/// Encapsulates shared flyout and card interaction behaviors for library item views, delegating to <see cref="IFlyoutService"/>.
/// </summary>
public static class FlyoutHelper
{
    private static IFlyoutService? s_flyoutService;

    /// <summary>Configures the static helper with an <see cref="IFlyoutService"/> instance.</summary>
    public static void Initialize(IFlyoutService flyoutService) => s_flyoutService = flyoutService;

    /// <summary>Handles the click event for opening an item's folder in File Explorer.</summary>
    public static void HandleOpenFolderClick(object sender) => s_flyoutService?.HandleOpenFolderClick(sender);

    /// <summary>Displays the appropriate item details flyout based on the entry's category.</summary>
    public static Task ShowDetailsFlyoutAsync(object sender, RightTappedRoutedEventArgs e, GameEntry? entry = null)
    {
        Point? position = sender is FrameworkElement target && e != null ? e.GetPosition(target) : null;
        return ShowDetailsFlyoutCoreAsync(sender, position, entry);
    }

    /// <summary>Displays the appropriate item details flyout anchored directly to <paramref name="sender"/> for keyboard and button activation.</summary>
    public static Task ShowDetailsFlyoutAsync(object sender, GameEntry? entry = null) =>
        ShowDetailsFlyoutCoreAsync(sender, position: null, entry);

    private static async Task ShowDetailsFlyoutCoreAsync(object sender, Point? position, GameEntry? entry)
    {
        entry ??= (sender as FrameworkElement)?.DataContext as GameEntry;
        if (entry == null)
        {
            return;
        }

        if (sender is FrameworkElement fe && fe.DataContext == null)
        {
            fe.DataContext = entry;
        }

        if (s_flyoutService != null)
        {
            await s_flyoutService.ShowDetailsFlyoutAsync(sender, position, entry);
        }
    }
}

