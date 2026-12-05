using EasyCopier.Features.TransferQueue.Models;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Persists and resolves per-drive default preferences (destination subfolder, conflict policy, and verification override).
/// </summary>
public interface IDriveProfileService
{
    /// <summary>Ensures the SQLite backing table exists.</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>Computes a stable key identifying the target volume across drive-letter reassignments.</summary>
    string ComputeProfileKey(RemovableDrive drive);

    /// <summary>Safely resolves the effective destination path for <paramref name="drive"/> and <paramref name="profile"/>.</summary>
    string ResolveDestinationPath(RemovableDrive drive, DriveProfile? profile);

    /// <summary>Retrieves the saved profile matching <paramref name="drive"/>, if one exists.</summary>
    Task<DriveProfile?> GetProfileAsync(RemovableDrive drive, CancellationToken cancellationToken = default);

    /// <summary>Lists all saved per-drive profiles ordered by display name.</summary>
    Task<IReadOnlyList<DriveProfile>> GetAllProfilesAsync(CancellationToken cancellationToken = default);

    /// <summary>Creates or updates a per-drive profile.</summary>
    Task SaveProfileAsync(DriveProfile profile, CancellationToken cancellationToken = default);

    /// <summary>Deletes the per-drive profile matching <paramref name="profileKey"/>.</summary>
    Task DeleteProfileAsync(string profileKey, CancellationToken cancellationToken = default);
}

