using EasyCopier.Features.Shell.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EasyCopier.Features.OsImageLauncher;

/// <summary>
/// Supplies <see cref="OsImageDetailsFlyout"/> instances to the unified shell <see cref="IFlyoutService"/>
/// for <see cref="LibraryCategory.OsImage"/> items.
/// </summary>
public sealed class OsImageFlyoutContentProvider : IFlyoutContentProvider
{
    private readonly IServiceProvider _serviceProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="OsImageFlyoutContentProvider"/> class.
    /// </summary>
    public OsImageFlyoutContentProvider(IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        _serviceProvider = serviceProvider;
    }

    /// <inheritdoc />
    public bool CanHandle(LibraryCategory category) => category == LibraryCategory.OsImage;

    /// <inheritdoc />
    public Task<(UIElement Content, Style? PresenterStyle)?> CreateContentAsync(GameEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        OsImageDetailsViewModel vm = _serviceProvider.GetRequiredService<OsImageDetailsViewModel>();
        vm.Initialize(entry);
        OsImageDetailsFlyout flyout = new(vm);

        Style flyoutStyle = new(typeof(FlyoutPresenter));
        flyoutStyle.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, double.PositiveInfinity));

        return Task.FromResult<(UIElement Content, Style? PresenterStyle)?>((flyout, flyoutStyle));
    }
}

