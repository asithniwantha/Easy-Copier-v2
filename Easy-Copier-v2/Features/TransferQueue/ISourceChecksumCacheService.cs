namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Persists XXHash64 source file digests keyed by normalized path, length, and UTC modification timestamp
/// so repeated transfers can verify destination drives without re-reading unchanged source files.
/// </summary>
public interface ISourceChecksumCacheService
{
    /// <summary>
    /// Looks up a cached XXHash64 digest if the file length and last write timestamp match <paramref name="fileLength"/> and <paramref name="lastWriteTimeUtc"/>.
    /// </summary>
    Task<ulong?> TryGetHashAsync(
        string sourceFilePath,
        long fileLength,
        DateTime lastWriteTimeUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores or replaces the XXHash64 digest for <paramref name="sourceFilePath"/>.
    /// </summary>
    Task SetHashAsync(
        string sourceFilePath,
        long fileLength,
        DateTime lastWriteTimeUtc,
        ulong hash,
        CancellationToken cancellationToken = default);
}

