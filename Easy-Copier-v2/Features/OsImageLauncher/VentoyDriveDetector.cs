namespace EasyCopier.Features.OsImageLauncher;

/// <summary>
/// Represents a detected Ventoy multi-boot USB drive and its target ISO directory.
/// </summary>
public sealed record VentoyDriveInfo(string RootPath, string VolumeLabel, string TargetIsoDirectory)
{
    /// <summary>Gets a friendly UI label showing the Ventoy drive letter, label, and ISO folder.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(VolumeLabel)
        ? $"{RootPath} (Ventoy)"
        : $"{RootPath} [{VolumeLabel}]";
}

/// <summary>
/// Detects mounted Ventoy multi-boot USB drives.
/// </summary>
public interface IVentoyDriveDetector
{
    /// <summary>Returns all currently connected Ventoy-formatted drives.</summary>
    IReadOnlyList<VentoyDriveInfo> DetectVentoyDrives();
}

/// <summary>
/// Scans removable and fixed USB volumes for Ventoy markers (<c>ventoy/ventoy.json</c>, <c>ventoy\</c>, or volume label).
/// </summary>
public sealed class VentoyDriveDetector : IVentoyDriveDetector
{
    /// <inheritdoc />
    public IReadOnlyList<VentoyDriveInfo> DetectVentoyDrives()
    {
        List<VentoyDriveInfo> result = [];
        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType is not (DriveType.Removable or DriveType.Fixed))
            {
                continue;
            }

            if (!drive.IsReady)
            {
                continue;
            }

            string root = drive.RootDirectory.FullName;
            string label = drive.VolumeLabel;
            if (TryInspectDriveRoot(root, label, out VentoyDriveInfo? info) && info is not null)
            {
                result.Add(info);
            }
        }

        return result;
    }

    /// <summary>
    /// Inspects explicit root paths (with optional labels) to detect Ventoy drives in a testable, hardware-free way.
    /// </summary>
    public static IReadOnlyList<VentoyDriveInfo> DetectFromRoots(IEnumerable<(string RootPath, string VolumeLabel)> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        List<VentoyDriveInfo> result = [];
        foreach ((string rootPath, string volumeLabel) in candidates)
        {
            if (string.IsNullOrWhiteSpace(rootPath))
            {
                continue;
            }

            if (TryInspectDriveRoot(rootPath, volumeLabel, out VentoyDriveInfo? info) && info is not null)
            {
                result.Add(info);
            }
        }

        return result;
    }

    private static bool TryInspectDriveRoot(string rootPath, string volumeLabel, out VentoyDriveInfo? info)
    {
        info = null;
        string normalizedRoot = Path.GetFullPath(rootPath);
        if (!Directory.Exists(normalizedRoot))
        {
            return false;
        }

        string ventoyDir = Path.Combine(normalizedRoot, "ventoy");
        string ventoyJson = Path.Combine(ventoyDir, "ventoy.json");
        bool hasVentoyDir = Directory.Exists(ventoyDir) || File.Exists(ventoyJson);
        bool hasVentoyLabel = string.Equals(volumeLabel?.Trim(), "Ventoy", StringComparison.OrdinalIgnoreCase);

        if (!hasVentoyDir && !hasVentoyLabel)
        {
            return false;
        }

        string isoSubDir = Path.Combine(normalizedRoot, "ISO");
        string isosSubDir = Path.Combine(normalizedRoot, "ISOS");
        string targetDir = Directory.Exists(isoSubDir)
            ? isoSubDir
            : Directory.Exists(isosSubDir)
                ? isosSubDir
                : normalizedRoot;

        info = new VentoyDriveInfo(normalizedRoot, volumeLabel?.Trim() ?? string.Empty, targetDir);
        return true;
    }
}

