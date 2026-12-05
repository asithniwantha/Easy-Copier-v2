using EasyCopier.Shared.Configuration;

namespace EasyCopier.Features.TransferQueue.Models;

/// <summary>
/// Persisted per-drive defaults (destination subfolder, conflict handling policy, and verification override).
/// </summary>
public sealed record DriveProfile(
    string ProfileKey,
    string DisplayName,
    string DefaultDestinationSubfolder,
    CopyAction DefaultConflictAction,
    CopyVerificationMode? VerificationModeOverride);

