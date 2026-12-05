namespace EasyCopier.Features.Settings;

/// <summary>
/// Describes the outcome of an update download so callers can show the real result instead of assuming success.
/// </summary>
/// <param name="Succeeded">Whether the update package was downloaded and verified.</param>
/// <param name="ErrorMessage">A user-facing explanation when <paramref name="Succeeded"/> is false.</param>
public sealed record UpdateDownloadResult(bool Succeeded, string? ErrorMessage = null)
{
    /// <summary>Gets a successful result.</summary>
    public static UpdateDownloadResult Success { get; } = new(true);

    /// <summary>Creates a failed result with a user-facing message.</summary>
    public static UpdateDownloadResult Failure(string message) => new(false, message);
}

/// <summary>
/// Defines operations for checking, downloading, and applying application updates via Velopack.
/// </summary>
public interface IUpdateService
{
    /// <summary>Gets the release notes URI for the latest or current application release.</summary>
    Uri ReleaseNotesUri { get; }

    /// <summary>
    /// Asynchronously checks if a newer version of the application is available from the release feed.
    /// </summary>
    Task<bool> CheckForUpdatesAsync();

    /// <summary>
    /// Asynchronously downloads the latest available application update package.
    /// </summary>
    /// <param name="progress">Optional percentage (0-100) progress reporter.</param>
    /// <param name="cancellationToken">Token that cancels the download.</param>
    Task<UpdateDownloadResult> DownloadUpdateAsync(IProgress<int>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Restarts the application and applies the downloaded update package.
    /// </summary>
    void RestartAndApplyUpdate();
}
