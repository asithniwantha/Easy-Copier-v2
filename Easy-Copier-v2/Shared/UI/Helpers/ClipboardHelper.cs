using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;

namespace EasyCopier.Shared.UI.Helpers;

/// <summary>
/// Provides safe clipboard write helpers for UI commands.
/// </summary>
public static class ClipboardHelper
{
    /// <summary>
    /// Copies <paramref name="text"/> into the Windows system clipboard, returning <c>true</c> on success.
    /// </summary>
    public static bool CopyText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        try
        {
            DataPackage package = new();
            package.SetText(text);
            Clipboard.SetContent(package);
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

