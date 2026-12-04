using System.Runtime.InteropServices;
using System.Text.Json;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.UI.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace EasyCopier.Shared.UI.Converters;

/// <summary>
/// Converts a byte size into a formatted price string based on user settings or size brackets.
/// </summary>
public class GameSizeToPriceConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is long bytes)
        {
            try
            {
                AppSettings settings = new();

                if (Application.Current is App app)
                {
                    ISettingsService settingsService = app.Services.GetRequiredService<ISettingsService>();
                    settings = settingsService.LoadSettingsSync();
                }

                if (!settings.EnablePricing)
                {
                    return string.Empty;
                }

                int price = FormattingHelpers.CalculatePrice(bytes, settings);
                return FormattingHelpers.FormatPrice(price, settings);
            }
            catch (Exception ex) when (ex is InvalidOperationException or COMException or IOException or UnauthorizedAccessException or JsonException)
            {
                AppSettings fallback = new();
                return FormattingHelpers.FormatPrice(FormattingHelpers.CalculatePrice(bytes, fallback), fallback);
            }
        }

        return string.Empty;
    }

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotImplementedException();
}

