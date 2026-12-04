using System.Security;
using System.Text.RegularExpressions;
using EasyCopier.Features.Shell.Contracts;

namespace EasyCopier.Features.OsImageLauncher;

/// <summary>
/// Provides utilities for discovering and resolving Rufus executable paths and version information.
/// </summary>
public static partial class RufusResolutionHelper
{
    [GeneratedRegex(@"rufus[^\d]*(?<version>\d+(?:\.\d+)+)", RegexOptions.IgnoreCase)]
    private static partial Regex RufusVersionRegex();

    /// <summary>
    /// Attempts to parse a <see cref="Version"/> object from a Rufus filename (e.g., <c>rufus-4.7.exe</c>).
    /// </summary>
    public static Version? TryParseVersionFromFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        Match match = RufusVersionRegex().Match(fileName);
        if (match.Success)
        {
            string versionStr = match.Groups["version"].Value;
            if (Version.TryParse(versionStr, out Version? parsedVersion))
            {
                return parsedVersion;
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves the highest-version <c>rufus*.exe</c> binary from <paramref name="currentRufusPath"/>,
    /// or discovers Rufus automatically via <c>PATH</c>, WinGet Links/Packages, and standard install locations.
    /// </summary>
    public static string ResolveLatestRufusPath(string? currentRufusPath)
        => ResolveLatestRufusPath(currentRufusPath, GetDefaultSearchDirectories());

    /// <summary>
    /// Resolves the highest-version <c>rufus*.exe</c> binary from <paramref name="currentRufusPath"/>
    /// or the provided <paramref name="searchDirectories"/>.
    /// </summary>
    public static string ResolveLatestRufusPath(string? currentRufusPath, IEnumerable<string>? searchDirectories)
    {
        string expandedPath = string.IsNullOrWhiteSpace(currentRufusPath)
            ? string.Empty
            : Environment.ExpandEnvironmentVariables(currentRufusPath.Trim());

        if (!string.IsNullOrEmpty(expandedPath))
        {
            string? directory = Path.GetDirectoryName(expandedPath);
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
            {
                string? bestInDir = FindBestRufusInDirectories((string[])[directory]);
                if (!string.IsNullOrEmpty(bestInDir))
                {
                    return bestInDir;
                }
            }

            if (File.Exists(expandedPath))
            {
                return expandedPath;
            }
        }

        if (searchDirectories is not null)
        {
            string? discovered = FindBestRufusInDirectories(searchDirectories);
            if (!string.IsNullOrEmpty(discovered))
            {
                return discovered;
            }
        }

        return expandedPath;
    }

    private static List<string> GetDefaultSearchDirectories()
    {
        List<string> dirs = [];

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                dirs.Add(entry);
            }
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            dirs.Add(Path.Combine(localAppData, "Microsoft", "WinGet", "Links"));
            string wingetPackages = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(wingetPackages))
            {
                try
                {
                    foreach (string pkgDir in Directory.EnumerateDirectories(wingetPackages, "Rufus.Rufus*", SearchOption.TopDirectoryOnly))
                    {
                        dirs.Add(pkgDir);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
                {
                    // Ignore inaccessible WinGet package directories.
                }
            }

            dirs.Add(Path.Combine(localAppData, "Programs", "Rufus"));
        }

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            dirs.Add(Path.Combine(programFiles, "Rufus"));
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            dirs.Add(Path.Combine(userProfile, "Downloads", "Programs"));
        }

        return dirs;
    }

    private static string? FindBestRufusInDirectories(IEnumerable<string> directories)
    {
        List<(FileInfo File, Version? Version)> candidates = [];
        HashSet<string> visitedDirs = new(StringComparer.OrdinalIgnoreCase);

        foreach (string rawDir in directories)
        {
            if (string.IsNullOrWhiteSpace(rawDir) || !visitedDirs.Add(rawDir) || !Directory.Exists(rawDir))
            {
                continue;
            }

            try
            {
                DirectoryInfo dirInfo = new(rawDir);
                foreach (FileInfo file in dirInfo.GetFiles("rufus*.exe", SearchOption.TopDirectoryOnly))
                {
                    Version? parsedVersion = TryParseVersionFromFileName(file.Name);
                    if (parsedVersion is not null || string.Equals(file.Name, "rufus.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        candidates.Add((file, parsedVersion));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException or RegexMatchTimeoutException)
            {
                // Skip inaccessible directories cleanly.
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        return candidates
            .OrderByDescending(c => c.Version is not null)
            .ThenByDescending(c => c.Version)
            .ThenByDescending(c => c.File.LastWriteTimeUtc)
            .First()
            .File.FullName;
    }
}

/// <summary>
/// Registers versioned Rufus path resolution via <see cref="IRufusExecutableResolver"/> without coupling Settings to OsImageLauncher.
/// </summary>
public sealed class RufusExecutableResolverAdapter : IRufusExecutableResolver
{
    /// <inheritdoc />
    public string ResolveLatestRufusPath(string? currentRufusPath) =>
        RufusResolutionHelper.ResolveLatestRufusPath(currentRufusPath);
}

