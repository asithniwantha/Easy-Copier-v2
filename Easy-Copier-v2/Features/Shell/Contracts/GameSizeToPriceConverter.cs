using System.Runtime.InteropServices;
using System.Text.Json;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.UI.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace EasyCopier.Features.Shell.Contracts;

/// <summary>
/// Converts a byte size into a formatted price string based on user settings or size brackets.
/// Maintains an observable pricing snapshot so cards refresh live without per-card service-locator reads.
/// </summary>
public class GameSizeToPriceConverter : IValueConverter
{
    private static readonly Lock SnapshotLock = new();
    private static AppSettings? s_cachedSettings;

    /// <summary>
    /// Raised when the cached pricing snapshot changes.
    /// </summary>
    public static event EventHandler? PricingSettingsChanged;

    /// <summary>
    /// Updates the cached pricing settings snapshot and notifies subscribers to refresh displayed prices.
    /// </summary>
    public static void UpdatePricingSnapshot(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (SnapshotLock)
        {
            s_cachedSettings = settings;
        }

        PricingSettingsChanged?.Invoke(null, EventArgs.Empty);
    }

    internal static void ResetSnapshotForTests()
    {
        lock (SnapshotLock)
        {
            s_cachedSettings = null;
        }
    }

    /// <summary>
    /// Formats the price for <paramref name="bytes"/> using the cached settings snapshot, or returns empty when pricing is disabled.
    /// </summary>
    public static string FormatPriceForBytes(long bytes)
    {
        AppSettings settings = GetOrLoadSettings();
        if (!settings.EnablePricing)
        {
            return string.Empty;
        }

        int price = FormattingHelpers.CalculatePrice(bytes, settings);
        return FormattingHelpers.FormatPrice(price, settings);
    }

    private static AppSettings GetOrLoadSettings()
    {
        lock (SnapshotLock)
        {
            if (s_cachedSettings is not null)
            {
                return s_cachedSettings;
            }
        }

        try
        {
            if (Application.Current is App app)
            {
                ISettingsService settingsService = app.Services.GetRequiredService<ISettingsService>();
                AppSettings loaded = settingsService.LoadSettingsSync();
                lock (SnapshotLock)
                {
                    s_cachedSettings = loaded;
                    return loaded;
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or IOException or UnauthorizedAccessException or JsonException)
        {
            // Fall through to default settings when Application or settings file is unavailable.
        }

        return new AppSettings();
    }

    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is long bytes ? FormatPriceForBytes(bytes) : string.Empty;

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotImplementedException();
}

