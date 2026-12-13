using System.Globalization;
using EasyCopier.Shared.Configuration;

namespace EasyCopier.Shared.UI.Helpers;

/// <summary>
/// Provides formatting and calculation helper utilities.
/// </summary>
public static class FormattingHelpers
{
    /// <summary>
    /// Maximum single-file size supported by the FAT32 file system (4 GiB minus 1 byte).
    /// </summary>
    public const long Fat32MaxFileSizeBytes = 4_294_967_295L;

    /// <summary>
    /// Formats a byte size into a human-readable string with units (e.g., KB, MB, GB, TB).
    /// </summary>
    /// <param name="bytes">The size in bytes to format.</param>
    /// <returns>A formatted string representation of the byte size.</returns>
    public static string FormatBytes(long bytes)
    {
        string[] sizes = ["B", "KB", "MB", "GB", "TB"];
        int order = 0;
        double len = bytes;
        while (len >= 1024 && order < sizes.Length - 1)
        {
            order++;
            len /= 1024;
        }

        return $"{len:0.##} {sizes[order]}";
    }

    /// <summary>
    /// Calculates the price based on size in gigabytes, per-GB rate, and configured pricing tiers.
    /// </summary>
    /// <param name="bytes">The size of the game or file in bytes.</param>
    /// <param name="settings">The application settings containing pricing configuration.</param>
    /// <returns>The calculated price amount, or <c>0</c> when pricing is disabled.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="settings"/> is <c>null</c>.</exception>
    public static int CalculatePrice(long bytes, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.EnablePricing)
        {
            return 0;
        }

        double gb = Math.Max(0L, bytes) / (1024.0 * 1024.0 * 1024.0);
        if (settings.PricePerGb > 0)
        {
            return bytes <= 0 ? 0 : (int)Math.Ceiling(gb * settings.PricePerGb);
        }

        return gb switch
        {
            <= 5.0 => settings.PriceTier1,
            <= 10.0 => settings.PriceTier2,
            < 16.0 => settings.PriceTier3,
            _ => settings.PriceTier4
        };
    }

    /// <summary>
    /// Formats a price amount with the configured currency symbol, or returns empty string when pricing is disabled.
    /// </summary>
    /// <param name="amount">The integer price amount to format.</param>
    /// <param name="settings">Optional application settings specifying currency symbol and visibility.</param>
    /// <returns>A formatted currency string (e.g. "Rs. 200", "$200"), or empty when disabled.</returns>
    public static string FormatPrice(int amount, AppSettings? settings = null)
    {
        if (settings is not null && !settings.EnablePricing)
        {
            return string.Empty;
        }

        string symbol = string.IsNullOrWhiteSpace(settings?.CurrencySymbol)
            ? "Rs."
            : settings.CurrencySymbol.Trim();

        bool compactSymbol = symbol.Length == 1 && !char.IsLetter(symbol[0]);
        return compactSymbol
            ? string.Create(CultureInfo.InvariantCulture, $"{symbol}{amount}")
            : string.Create(CultureInfo.InvariantCulture, $"{symbol} {amount}");
    }

    /// <summary>
    /// Formats an empty state message for a library tab, explaining whether folders are missing, a filter/search matched nothing, or folders are empty.
    /// </summary>
    /// <param name="entityPlural">The plural display name of the entity (e.g. "games", "apps", "films/TV series", "OS images").</param>
    /// <param name="folderType">The singular display name of the folder type (e.g. "game", "app", "film/TV", "OS image").</param>
    /// <param name="searchText">The active search query string.</param>
    /// <param name="hasConfiguredFolders">Whether at least one source folder is configured for this library category.</param>
    /// <param name="hasCategoryFilter">Whether a non-default category filter is active.</param>
    /// <returns>A formatted message describing the empty or filtered state.</returns>
    public static string FormatEmptyLibraryMessage(
        string entityPlural,
        string folderType,
        string? searchText,
        bool hasConfiguredFolders = true,
        bool hasCategoryFilter = false)
    {
        if (!string.IsNullOrWhiteSpace(searchText))
        {
            return $"No {entityPlural} match \"{searchText}\".";
        }

        if (hasCategoryFilter)
        {
            return $"No {entityPlural} match the selected category filter.";
        }

        return hasConfiguredFolders
            ? $"No {entityPlural} found in your configured {folderType} folders."
            : $"No {folderType} folders configured. Add a {folderType} folder to scan your library.";
    }
}

