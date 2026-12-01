using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace EasyCopier.Features.Library.Scanning;

/// <summary>
/// Builds deterministic SHA-256 thumbnail cache keys incorporating normalized file path, byte length, and modification time.
/// </summary>
public static class ThumbnailCacheKey
{
    /// <summary>
    /// Computes a SHA-256 hex cache key from <paramref name="sourceFilePath"/>, <paramref name="fileSizeBytes"/>, and <paramref name="lastWriteTimeUtc"/>.
    /// </summary>
    public static string ComputeKey(string sourceFilePath, long fileSizeBytes, DateTime lastWriteTimeUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);

        string normalizedPath = Path.GetFullPath(sourceFilePath).ToUpperInvariant();
        string payload = string.Create(
            CultureInfo.InvariantCulture,
            $"{normalizedPath}|{fileSizeBytes}|{lastWriteTimeUtc.ToUniversalTime().Ticks}");
        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hashBytes);
    }

    /// <summary>
    /// Computes the thumbnail cache key using the current metadata on disk for <paramref name="sourceFilePath"/>.
    /// </summary>
    public static string ComputeForFile(string sourceFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);

        FileInfo fileInfo = new(sourceFilePath);
        return ComputeKey(fileInfo.FullName, fileInfo.Length, fileInfo.LastWriteTimeUtc);
    }
}

