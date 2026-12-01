using System.Diagnostics;

namespace EasyCopier.Shared.Platform;

/// <summary>
/// Constructs <see cref="ProcessStartInfo"/> instances for opening folders, files, and URLs safely via Windows Shell.
/// </summary>
public static class ExplorerLaunchHelper
{
    /// <summary>
    /// Builds a <see cref="ProcessStartInfo"/> to open a directory, highlight a file in File Explorer,
    /// or open an HTTP/HTTPS URL in the default browser.
    /// </summary>
    /// <param name="path">Target folder path, file path, or URL.</param>
    /// <param name="fileExists">Optional file-existence predicate for unit testing.</param>
    /// <returns>Configured <see cref="ProcessStartInfo"/>, or <see langword="null"/> if <paramref name="path"/> is blank.</returns>
    public static ProcessStartInfo? BuildOpenInExplorerStartInfo(string? path, Func<string, bool>? fileExists = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string trimmed = path.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
            && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return new ProcessStartInfo
            {
                FileName = trimmed,
                UseShellExecute = true
            };
        }

        Func<string, bool> isExistingFile = fileExists ?? File.Exists;
        if (isExistingFile(trimmed))
        {
            return new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{trimmed}\"",
                UseShellExecute = true
            };
        }

        // Shell-executing a directory path avoids hand-quoting arguments for explorer.exe
        // (including trailing backslashes on drive roots such as "E:\").
        return new ProcessStartInfo
        {
            FileName = trimmed,
            UseShellExecute = true
        };
    }
}

