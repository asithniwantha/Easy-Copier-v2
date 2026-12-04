using System.Globalization;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// SQLite-backed store for per-drive transfer defaults using <see cref="ISqliteConnectionFactory"/>.
/// </summary>
public sealed class DriveProfileService : IDriveProfileService, IDisposable
{
    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly ILogger<DriveProfileService> _logger;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    /// <summary>
    /// Initializes a new instance of the <see cref="DriveProfileService"/> class.
    /// </summary>
    public DriveProfileService(
        ISqliteConnectionFactory connectionFactory,
        ILogger<DriveProfileService> logger)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _initialized))
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS DriveProfiles (
                    ProfileKey TEXT PRIMARY KEY,
                    DisplayName TEXT NOT NULL,
                    DefaultDestinationSubfolder TEXT NOT NULL DEFAULT '',
                    DefaultConflictAction TEXT NOT NULL DEFAULT 'Default',
                    VerificationModeOverride TEXT NULL,
                    UpdatedAtUtc TEXT NOT NULL
                );
                """;
            _ = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _initialized, true);
        }
        finally
        {
            _ = _initLock.Release();
        }
    }

    /// <inheritdoc />
    public string ComputeProfileKey(RemovableDrive drive)
    {
        ArgumentNullException.ThrowIfNull(drive);

        string label = drive.DriveLabel?.Trim() ?? string.Empty;
        string identity;
        if (!string.IsNullOrEmpty(label) && !string.Equals(label, "Removable Drive", StringComparison.OrdinalIgnoreCase))
        {
            identity = label;
        }
        else if (!string.IsNullOrWhiteSpace(drive.Brand) && !string.Equals(drive.Brand, "Unknown", StringComparison.OrdinalIgnoreCase))
        {
            identity = drive.Brand.Trim();
        }
        else
        {
            identity = (drive.DriveLetter ?? string.Empty).Trim().TrimEnd('\\');
        }

        string fs = string.IsNullOrWhiteSpace(drive.FileSystem) ? "UNKNOWN" : drive.FileSystem.Trim().ToUpperInvariant();
        return string.Create(CultureInfo.InvariantCulture, $"{identity.ToUpperInvariant()}|{drive.TotalBytes}|{fs}");
    }

    /// <inheritdoc />
    public string ResolveDestinationPath(RemovableDrive drive, DriveProfile? profile)
    {
        ArgumentNullException.ThrowIfNull(drive);

        string root = $"{(drive.DriveLetter ?? string.Empty).Trim().TrimEnd('\\')}\\";
        string rawSubfolder = profile?.DefaultDestinationSubfolder?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(rawSubfolder) || Path.IsPathRooted(rawSubfolder))
        {
            return root;
        }

        string[] segments = rawSubfolder.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
        {
            return root;
        }

        string normalizedSubfolder = Path.Combine(segments);
        string combined = Path.GetFullPath(Path.Combine(root, normalizedSubfolder));
        string normalizedRoot = Path.GetFullPath(root);
        return combined.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase)
            ? combined
            : root;
    }

    /// <inheritdoc />
    public async Task<DriveProfile?> GetProfileAsync(RemovableDrive drive, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(drive);

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        string key = ComputeProfileKey(drive);

        await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT ProfileKey, DisplayName, DefaultDestinationSubfolder, DefaultConflictAction, VerificationModeOverride
            FROM DriveProfiles
            WHERE ProfileKey = $key
            LIMIT 1;
            """;
        _ = cmd.Parameters.AddWithValue("$key", key);

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadProfile(reader)
            : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DriveProfile>> GetAllProfilesAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        List<DriveProfile> profiles = [];
        await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT ProfileKey, DisplayName, DefaultDestinationSubfolder, DefaultConflictAction, VerificationModeOverride
            FROM DriveProfiles
            ORDER BY DisplayName ASC;
            """;

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            profiles.Add(ReadProfile(reader));
        }

        return profiles;
    }

    /// <inheritdoc />
    public async Task SaveProfileAsync(DriveProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(profile.ProfileKey);

        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO DriveProfiles (
                ProfileKey, DisplayName, DefaultDestinationSubfolder, DefaultConflictAction, VerificationModeOverride, UpdatedAtUtc)
            VALUES (
                $key, $name, $subfolder, $conflictAction, $verifyOverride, $updatedAt)
            ON CONFLICT(ProfileKey) DO UPDATE SET
                DisplayName = excluded.DisplayName,
                DefaultDestinationSubfolder = excluded.DefaultDestinationSubfolder,
                DefaultConflictAction = excluded.DefaultConflictAction,
                VerificationModeOverride = excluded.VerificationModeOverride,
                UpdatedAtUtc = excluded.UpdatedAtUtc;
            """;
        _ = cmd.Parameters.AddWithValue("$key", profile.ProfileKey);
        _ = cmd.Parameters.AddWithValue("$name", profile.DisplayName);
        _ = cmd.Parameters.AddWithValue("$subfolder", profile.DefaultDestinationSubfolder ?? string.Empty);
        _ = cmd.Parameters.AddWithValue("$conflictAction", profile.DefaultConflictAction.ToString());
        _ = cmd.Parameters.AddWithValue("$verifyOverride", profile.VerificationModeOverride is { } mode ? mode.ToString() : DBNull.Value);
        _ = cmd.Parameters.AddWithValue("$updatedAt", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));

        _ = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Saved drive profile {Key} ({Name})", profile.ProfileKey, profile.DisplayName);
    }

    /// <inheritdoc />
    public async Task DeleteProfileAsync(string profileKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(profileKey))
        {
            return;
        }

        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using SqliteConnection connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM DriveProfiles WHERE ProfileKey = $key;";
        _ = cmd.Parameters.AddWithValue("$key", profileKey);
        _ = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static DriveProfile ReadProfile(SqliteDataReader reader)
    {
        string key = reader.GetString(0);
        string displayName = reader.GetString(1);
        string subfolder = reader.GetString(2);
        string conflictRaw = reader.GetString(3);
        CopyAction conflictAction = Enum.TryParse(conflictRaw, ignoreCase: true, out CopyAction parsedAction)
            ? parsedAction
            : CopyAction.Default;
        CopyVerificationMode? verifyOverride = !reader.IsDBNull(4) && Enum.TryParse(reader.GetString(4), ignoreCase: true, out CopyVerificationMode parsedMode)
            ? parsedMode
            : null;

        return new DriveProfile(key, displayName, subfolder, conflictAction, verifyOverride);
    }

    /// <inheritdoc />
    public void Dispose() => _initLock.Dispose();
}

