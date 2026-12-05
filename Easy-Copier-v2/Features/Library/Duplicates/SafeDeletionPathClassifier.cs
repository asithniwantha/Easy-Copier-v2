namespace EasyCopier.Features.Library.Duplicates;

/// <summary>
/// Inspects file and directory paths to identify targets located on volumes or network shares
/// that bypass the Windows Recycle Bin.
/// </summary>
public static class SafeDeletionPathClassifier
{
    /// <summary>
    /// Returns the subset of <paramref name="targetPaths"/> located on drives or network shares
    /// without a Windows Recycle Bin (such as removable drives, network drives, or UNC paths).
    /// </summary>
    public static IReadOnlyList<string> GetPathsWithoutRecycleBin(
        IEnumerable<string> targetPaths,
        Func<string, DriveType>? driveTypeResolver = null)
    {
        ArgumentNullException.ThrowIfNull(targetPaths);

        Func<string, DriveType> resolver = driveTypeResolver ?? ResolveDriveType;
        List<string> permanentPaths = [];

        foreach (string path in targetPaths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            if (!SupportsRecycleBin(path, resolver))
            {
                permanentPaths.Add(path);
            }
        }

        return permanentPaths;
    }

    /// <summary>
    /// Determines whether <paramref name="targetPath"/> resides on a fixed local volume that supports the Windows Recycle Bin.
    /// </summary>
    public static bool SupportsRecycleBin(string targetPath, Func<string, DriveType>? driveTypeResolver = null)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return false;
        }

        string normalized = targetPath.Trim();

        if (normalized.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (normalized.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[4..];
        }

        if (normalized.StartsWith(@"\\", StringComparison.Ordinal)
            || normalized.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        string? root = Path.GetPathRoot(normalized);
        if (string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        string normalizedRoot = root.Length == 2 && root[1] == ':'
            ? $"{root}\\"
            : root;

        Func<string, DriveType> resolver = driveTypeResolver ?? ResolveDriveType;
        return resolver(normalizedRoot) == DriveType.Fixed;
    }

    private static DriveType ResolveDriveType(string rootPath)
    {
        try
        {
            return new DriveInfo(rootPath).DriveType;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return DriveType.Unknown;
        }
    }
}

