namespace EasyCopier.Shared.Platform;

/// <summary>
/// Resolves localized UI and code-behind strings from <c>Resources.resw</c> with safe fallbacks.
/// </summary>
public interface ILocalizationService
{
    /// <summary>Gets a localized string for <paramref name="resourceKey"/> or returns <paramref name="fallback"/>.</summary>
    string GetString(string resourceKey, string? fallback = null);

    /// <summary>Formats a localized format string resolved for <paramref name="resourceKey"/>.</summary>
    string Format(string resourceKey, string fallbackFormat, params object[] args);
}

