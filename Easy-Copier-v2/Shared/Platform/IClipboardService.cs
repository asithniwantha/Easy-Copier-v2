namespace EasyCopier.Shared.Platform;

/// <summary>
/// Defines an abstraction for system clipboard operations, decoupling ViewModels from platform-specific clipboard APIs.
/// </summary>
public interface IClipboardService
{
    /// <summary>
    /// Copies the specified text string to the system clipboard.
    /// </summary>
    /// <param name="text">The text content to place on the clipboard.</param>
    void SetText(string text);

    /// <summary>
    /// Attempts to copy <paramref name="text"/> to the system clipboard, returning <c>false</c> when empty or unavailable.
    /// </summary>
    bool TrySetText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        SetText(text);
        return true;
    }
}

