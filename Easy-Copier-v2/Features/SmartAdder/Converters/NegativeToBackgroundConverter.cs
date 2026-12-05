using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace EasyCopier.Features.SmartAdder.Converters;

/// <summary>
/// Converts a boolean indicating negative value status to a theme-aware critical background brush.
/// </summary>
public sealed class NegativeToBackgroundConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is bool isNegative && isNegative)
        {
            if (Application.Current?.Resources is { } resources
                && resources.TryGetValue("SystemFillColorCriticalBackgroundBrush", out object? resource)
                && resource is Brush brush)
            {
                return brush;
            }

            return new SolidColorBrush(ColorHelper.FromArgb(40, 232, 17, 35));
        }

        return DependencyProperty.UnsetValue;
    }

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotImplementedException();
}
