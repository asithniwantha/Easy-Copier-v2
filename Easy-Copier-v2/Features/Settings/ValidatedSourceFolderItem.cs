namespace EasyCopier.Features.Settings;

/// <summary>
/// Represents a configured source folder path paired with its inline accessibility validation status.
/// </summary>
public sealed record ValidatedSourceFolderItem(
    string FolderPath,
    bool IsValid,
    string ValidationMessage)
{
    /// <summary>Gets a value indicating whether the folder failed validation.</summary>
    public bool IsInvalid => !IsValid;

    /// <summary>Gets the Segoe Fluent icon glyph representing the folder's status.</summary>
    public string StatusIconGlyph => IsValid ? "\uE8F4" : "\uE7BA";

    /// <summary>Gets the accessible description for screen readers.</summary>
    public string AccessibleDescription => IsValid
        ? FolderPath
        : $"{FolderPath} ({ValidationMessage})";

    /// <summary>
    /// Creates a <see cref="ValidatedSourceFolderItem"/> from a path and existence check result.
    /// </summary>
    public static ValidatedSourceFolderItem Create(string folderPath, bool isValid)
    {
        ArgumentNullException.ThrowIfNull(folderPath);

        if (isValid)
        {
            return new ValidatedSourceFolderItem(folderPath, true, string.Empty);
        }

        string trimmed = folderPath.Trim();
        bool isNetworkShare = trimmed.StartsWith(@"\\", StringComparison.Ordinal);
        string message = isNetworkShare
            ? "Unreachable network share — check network connection or credentials"
            : "Folder missing or inaccessible";

        return new ValidatedSourceFolderItem(folderPath, false, message);
    }
}
