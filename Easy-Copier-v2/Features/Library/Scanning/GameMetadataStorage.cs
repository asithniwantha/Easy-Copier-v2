using System.Globalization;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using EasyCopier.Shared.Platform;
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
    /// Gets the default root directory for extracted video thumbnails.
    /// </summary>
    public static string DefaultThumbnailsRootPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "EasyCopier",
        "Thumbnails");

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

    /// <summary>
    /// Deletes orphaned metadata folders and extracted thumbnail files that no longer map to any active entry path.
    /// </summary>
    public static LibraryCacheCleanupResult CleanOrphanedCaches(
        IEnumerable<string> validEntryPaths,
        IEnumerable<string>? validThumbnailFilePaths = null,
        string? metadataRootPath = null,
        string? thumbnailsRootPath = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(validEntryPaths);

        string effectiveMetadataRoot = string.IsNullOrWhiteSpace(metadataRootPath) ? DefaultRootPath : metadataRootPath;
        string effectiveThumbRoot = string.IsNullOrWhiteSpace(thumbnailsRootPath) ? DefaultThumbnailsRootPath : thumbnailsRootPath;

        HashSet<string> validFolderHashes = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> validThumbnailNames = new(StringComparer.OrdinalIgnoreCase);

        foreach (string rawPath in validEntryPaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            try
            {
                _ = validFolderHashes.Add(GetFolderHash(rawPath));

                if (File.Exists(rawPath))
                {
                    _ = validThumbnailNames.Add($"{ThumbnailCacheKey.ComputeForFile(rawPath)}.jpg");
                }
                else if (Directory.Exists(rawPath))
                {
                    EnumerationOptions enumOpts = new()
                    {
                        RecurseSubdirectories = true,
                        MaxRecursionDepth = 2,
                        IgnoreInaccessible = true
                    };
                    foreach (string file in Directory.EnumerateFiles(rawPath, "*.*", enumOpts))
                    {
                        _ = validThumbnailNames.Add($"{ThumbnailCacheKey.ComputeForFile(file)}.jpg");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
            {
                logger?.LogDebug(ex, "Skipped cache GC key computation for {Path}", rawPath);
            }
        }

        if (validThumbnailFilePaths is not null)
        {
            foreach (string thumbPath in validThumbnailFilePaths)
            {
                if (!string.IsNullOrWhiteSpace(thumbPath))
                {
                    string fileName = Path.GetFileName(thumbPath);
                    if (!string.IsNullOrEmpty(fileName))
                    {
                        _ = validThumbnailNames.Add(fileName);
                    }
                }
            }
        }

        int deletedFolders = 0;
        int deletedThumbs = 0;
        long reclaimedBytes = 0;

        if (Directory.Exists(effectiveMetadataRoot))
        {
            foreach (string dir in Directory.EnumerateDirectories(effectiveMetadataRoot, "*", SearchOption.TopDirectoryOnly))
            {
                string folderName = Path.GetFileName(dir);
                if (!IsSha256HexName(folderName) || validFolderHashes.Contains(folderName))
                {
                    continue;
                }

                try
                {
                    long dirBytes = MeasureDirectoryBytesSafe(dir);
                    Directory.Delete(dir, recursive: true);
                    deletedFolders++;
                    reclaimedBytes += dirBytes;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                {
                    logger?.LogDebug(ex, "Failed removing orphaned metadata folder {Folder}", dir);
                }
            }
        }

        if (Directory.Exists(effectiveThumbRoot))
        {
            foreach (string thumbFile in Directory.EnumerateFiles(effectiveThumbRoot, "*.jpg", SearchOption.TopDirectoryOnly))
            {
                string fileName = Path.GetFileName(thumbFile);
                if (validThumbnailNames.Contains(fileName))
                {
                    continue;
                }

                try
                {
                    long len = new FileInfo(thumbFile).Length;
                    File.Delete(thumbFile);
                    deletedThumbs++;
                    reclaimedBytes += len;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                {
                    logger?.LogDebug(ex, "Failed removing orphaned thumbnail file {File}", thumbFile);
                }
            }
        }

        return new LibraryCacheCleanupResult(deletedFolders, deletedThumbs, reclaimedBytes);
    }

    private static bool IsSha256HexName(string name)
    {
        if (name.Length != 64)
        {
            return false;
        }

        foreach (char ch in name)
        {
            if (!char.IsAsciiHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static long MeasureDirectoryBytesSafe(string directory)
    {
        long total = 0;
        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            try
            {
                total += new FileInfo(file).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                // Ignore transient locked files during measurement.
            }
        }

        return total;
    }
}
