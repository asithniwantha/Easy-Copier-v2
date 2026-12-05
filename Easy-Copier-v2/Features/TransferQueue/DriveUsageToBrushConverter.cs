using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Converts a drive used-capacity percentage into a status-aware progress bar brush.
/// </summary>
public sealed class DriveUsageToBrushConverter : IValueConverter
{
    private const double CriticalUsageThreshold = 95.0;
    private const double WarningUsageThreshold = 85.0;

    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        double usedPercent = value is double pct ? pct : 0.0;
        return usedPercent switch
        {
            >= CriticalUsageThreshold => ResolveThemeBrush("AppErrorBrush", "SystemFillColorCriticalBrush", Colors.IndianRed),
            >= WarningUsageThreshold => ResolveThemeBrush("AppWarningBrush", "SystemFillColorCautionBrush", Colors.Goldenrod),
            _ => ResolveThemeBrush("AccentFillColorDefaultBrush", "AccentFillColorDefaultBrush", Colors.DodgerBlue)
        };
    }

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotImplementedException();

    private static Brush ResolveThemeBrush(string primaryKey, string fallbackKey, Windows.UI.Color fallbackColor)
    {
        ResourceDictionary? resources = Application.Current?.Resources;
        if (resources is not null)
        {
            if (resources.TryGetValue(primaryKey, out object? primary) && primary is Brush primaryBrush)
            {
                return primaryBrush;
            }

            if (resources.TryGetValue(fallbackKey, out object? secondary) && secondary is Brush secondaryBrush)
            {
                return secondaryBrush;
            }
        }

        return new SolidColorBrush(fallbackColor);
    }
}

