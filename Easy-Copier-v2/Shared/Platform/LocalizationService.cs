using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Windows.ApplicationModel.Resources;

namespace EasyCopier.Shared.Platform;

/// <summary>
/// WinUI 3 <see cref="ResourceLoader"/>-backed localization service with safe fallback for headless tests.
/// </summary>
public sealed class LocalizationService : ILocalizationService
{
    private readonly Lazy<ResourceLoader?> _loader = new(TryCreateLoader);

    /// <inheritdoc />
    public string GetString(string resourceKey, string? fallback = null)
    {
        if (string.IsNullOrWhiteSpace(resourceKey))
        {
            return fallback ?? string.Empty;
        }

        ResourceLoader? loader = _loader.Value;
        if (loader is not null)
        {
            try
            {
                string value = loader.GetString(resourceKey);
                if (string.IsNullOrEmpty(value) && resourceKey.Contains('.', StringComparison.Ordinal))
                {
                    value = loader.GetString(resourceKey.Replace('.', '/'));
                }

                if (!string.IsNullOrEmpty(value))
                {
                    return value;
                }
            }
            catch (COMException)
            {
                // Fall back to default English string if PRI lookup fails.
            }
            catch (ArgumentException)
            {
                // Fall back on invalid resource key characters.
            }
        }

        return fallback ?? resourceKey;
    }

    /// <inheritdoc />
    public string Format(string resourceKey, string fallbackFormat, params object[] args)
    {
        string format = GetString(resourceKey, fallbackFormat);
        return args is { Length: > 0 }
            ? string.Format(CultureInfo.CurrentCulture, format, args)
            : format;
    }

    private static ResourceLoader? TryCreateLoader()
    {
        try
        {
            return new ResourceLoader();
        }
        catch (COMException)
        {
            return null;
        }
        catch (TypeInitializationException)
        {
            return null;
        }
        catch (DllNotFoundException)
        {
            return null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}

