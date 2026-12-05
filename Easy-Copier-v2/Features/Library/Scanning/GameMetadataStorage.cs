using System.Security;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.Library.Scanning;

/// <summary>
/// Resolves centralized metadata storage paths under <c>%AppData%\EasyCopier\metadata\&lt;hash&gt;</c>
/// and performs one-time migration from legacy metadata files inside game source folders.
/// </summary>
public static class GameMetadataStorage
{
    public const string CoverFileName = "cover.jpg";
    public const string RequirementsFileName = "system_requirements.txt";
    public const string CategoriesFileName = "categories.txt";

    /// <summary>
    /// Gets the default root directory for centralized game metadata storage.
    /// </summary>
    public static string DefaultRootPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "EasyCopier",
        "metadata");

    /// <summary>
    /// Computes the deterministic SHA-256 hex folder hash for <paramref name="gameFolderPath"/>.
    /// </summary>
    public static string GetFolderHash(string gameFolderPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameFolderPath);

        string normalized = Path.GetFullPath(gameFolderPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToUpperInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash);
    }

    /// <summary>Gets the centralized metadata folder for <paramref name="gameFolderPath"/>.</summary>
    public static string GetMetadataDirectory(string gameFolderPath, string? metadataRootPath = null)
    {
        string root = string.IsNullOrWhiteSpace(metadataRootPath) ? DefaultRootPath : metadataRootPath;
        return Path.Combine(root, GetFolderHash(gameFolderPath));
    }

    /// <summary>Gets the centralized <c>cover.jpg</c> path for <paramref name="gameFolderPath"/>.</summary>
    public static string GetCoverPath(string gameFolderPath, string? metadataRootPath = null)
        => Path.Combine(GetMetadataDirectory(gameFolderPath, metadataRootPath), CoverFileName);

    /// <summary>Gets the centralized <c>system_requirements.txt</c> path for <paramref name="gameFolderPath"/>.</summary>
    public static string GetRequirementsPath(string gameFolderPath, string? metadataRootPath = null)
        => Path.Combine(GetMetadataDirectory(gameFolderPath, metadataRootPath), RequirementsFileName);

    /// <summary>Gets the centralized <c>categories.txt</c> path for <paramref name="gameFolderPath"/>.</summary>
    public static string GetCategoriesPath(string gameFolderPath, string? metadataRootPath = null)
        => Path.Combine(GetMetadataDirectory(gameFolderPath, metadataRootPath), CategoriesFileName);

    /// <summary>
    /// Resolves <paramref name="centralPath"/> if already cached; otherwise performs a best-effort one-time
    /// migration from <paramref name="legacyPath"/> out of the source folder into centralized storage.
    /// Falls back to copying or returning <paramref name="legacyPath"/> when the source directory is read-only.
    /// </summary>
    public static string? ResolveOrMigrateFile(string legacyPath, string centralPath, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(legacyPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(centralPath);

        if (File.Exists(centralPath))
        {
            return centralPath;
        }

        if (!File.Exists(legacyPath))
        {
            return null;
        }

        try
        {
            string? dir = Path.GetDirectoryName(centralPath);
            if (!string.IsNullOrEmpty(dir))
            {
                _ = Directory.CreateDirectory(dir);
            }

            File.Move(legacyPath, centralPath, overwrite: false);
            return centralPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or SecurityException)
        {
            if (File.Exists(centralPath))
            {
                return centralPath;
            }

            try
            {
                File.Copy(legacyPath, centralPath, overwrite: false);
                return centralPath;
            }
            catch (Exception copyEx) when (copyEx is IOException or UnauthorizedAccessException or NotSupportedException or SecurityException)
            {
                if (File.Exists(centralPath))
                {
                    return centralPath;
                }

                logger?.LogDebug(copyEx, "Could not migrate legacy metadata file {Legacy}; falling back to source path.", legacyPath);
                return legacyPath;
            }
        }
    }
}
