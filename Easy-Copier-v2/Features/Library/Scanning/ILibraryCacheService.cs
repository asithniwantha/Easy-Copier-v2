using EasyCopier.Features.Library.Models;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;

namespace EasyCopier.Features.Library.Scanning;

/// <summary>
/// Defines operations for managing persistent JSON library caching and checking cache validity against directory fingerprints.
/// </summary>
public interface ILibraryCacheService
{
    /// <summary>
    /// Asynchronously loads the cached library snapshot from local disk storage if available and schema compatible.
    /// </summary>
    Task<LibraryCacheSnapshot?> LoadCacheAsync();

    /// <summary>
    /// Asynchronously saves the library cache snapshot to local disk storage using atomic write patterns.
    /// </summary>
    Task SaveCacheAsync(LibraryCacheSnapshot snapshot);

    /// <summary>
    /// Asynchronously deletes the local library cache file from disk.
    /// </summary>
    Task InvalidateCacheAsync();

    /// <summary>
    /// Performs a fast startup validation using configured source paths and top-level directory fingerprints.
    /// </summary>
    Task<CacheValidationOutcome> ValidateCacheAsync(
        LibraryCacheSnapshot cache,
        AppSettings currentSettings,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lazily performs deep recursive validation across cached directories to detect nested modifications.
    /// </summary>
    Task<CacheValidationOutcome> ValidateCacheDeepAsync(
        LibraryCacheSnapshot cache,
        AppSettings currentSettings,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Computes a lightweight size and modification fingerprint for a given file or folder path.
    /// </summary>
    Task<ItemFingerprint> ComputeItemFingerprintAsync(
        string folderPath,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Computes item fingerprints and creates/saves a library cache snapshot from scanned items and active settings,
    /// reusing valid cached fingerprints from <paramref name="existingFingerprints"/> for unchanged items when available.
    /// </summary>
    Task<string?> CreateAndSaveSnapshotAsync(
        IEnumerable<GameEntry> allEntries,
        AppSettings settings,
        IReadOnlyDictionary<string, ItemFingerprint>? existingFingerprints = null,
        IReadOnlyCollection<string>? dirtyPaths = null);
}

